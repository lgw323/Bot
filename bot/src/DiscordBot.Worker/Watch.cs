using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal readonly record struct MessageRef(long Channel, long Message);
internal sealed record Room(string Session, string Capability, double Expires, bool Published)
{
    internal long Deadline => (long)Expires - 21600 + 35;
}
internal sealed record Opening(long Guild, long User, string Operation, long Issued);

internal sealed class Watch : IDisposable
{
    private readonly HttpClient M_Client;
    private readonly SemaphoreSlim M_Cleanup = new(1, 1);
    private int M_Offset;
    private readonly SemaphoreSlim M_Slots = new(8, 8);
    private readonly byte[] M_Key;
    private readonly TimeProvider M_Clock;
    private static readonly JsonSerializerOptions S_Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal Watch(Uri _control, string _key, TimeProvider _clock, HttpMessageHandler? _handler = null)
    {
        if (_control.Scheme != "http" || _control.Host != "127.0.0.1" || _control.Port < 1024 ||
            _control.PathAndQuery != "/" || _control.UserInfo != "" || _control.Fragment != "" || _key.Length < 32)
        {
            throw new ArgumentException("loopback");
        }
        M_Key = Encoding.UTF8.GetBytes(_key);
        M_Clock = _clock;
        M_Client = new(_handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = _control,
            MaxResponseContentBufferSize = 65536,
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    private static void Check(bool _condition)
    {
        if (!_condition)
        {
            throw new InvalidDataException("watch contract");
        }
    }

    internal Action<Guid>? Cleaned { get; init; }
    internal static Guid IncidentId(string _action, string _key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(_action + ":" + _key)).AsSpan(0, 16));

    internal async Task<JsonElement> CallAsync(string _action, object _data, CancellationToken _token)
    {
        Check(_action is "create" or "close" or "abort" or "status" or "ack" or "cleanup" or "bind");
        if (!await M_Slots.WaitAsync(0, _token))
        {
            throw new InvalidOperationException("capacity");
        }
        try
        {
            string correlation = Guid.NewGuid().ToString("N");
            string nonce = Guid.NewGuid().ToString("N");
            string stamp = M_Clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            string path = "/internal/watch/" + _action;
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { correlation, data = _data }, S_Json);
            Check(body.Length <= 8192);
            byte[] prefix = Encoding.UTF8.GetBytes($"POST\n{path}\n{stamp}\n{nonce}\n");
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Watch-Time", stamp);
            request.Headers.Add("X-Watch-Nonce", nonce);
            request.Headers.Add("X-Watch-Signature", Convert.ToHexStringLower(HMACSHA256.HashData(M_Key, prefix.Concat(body).ToArray())));
            using var response = await M_Client.SendAsync(request, _token);
            response.EnsureSuccessStatusCode();
            Check(response.StatusCode == HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(_token),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
            var value = doc.RootElement;
            Check(value.EnumerateObject().Count() == 2 && value.GetProperty("correlation").GetString() == correlation);
            var data = value.GetProperty("data");
            int size = data.EnumerateObject().Count();
            Check(_action switch
            {
                "create" => size == 4 && ValidId(data.GetProperty("session_id")) &&
                    Regex.IsMatch(data.GetProperty("capability").GetString()!, @"\A[A-Za-z0-9_-]{43}\z") &&
                    data.GetProperty("expires").GetDouble() is > 0 and < 253402300800 &&
                    data.GetProperty("published").ValueKind is JsonValueKind.True or JsonValueKind.False,
                "status" => (size == 1 || size == 2 && data.TryGetProperty("diagnostics", out _)) &&
                    data.GetProperty("ready").ValueKind is JsonValueKind.True or JsonValueKind.False,
                "cleanup" => size == 1 && data.GetProperty("items").GetArrayLength() <= 100 &&
                    data.GetProperty("items").EnumerateArray().All(_row => _row.EnumerateObject().Count() == 5 &&
                        ValidId(_row.GetProperty("session_id")) && Pair(_row, "") && Pair(_row, "admin_")),
                _ => size == 0
            });
            return data.Clone();
        }
        catch (OperationCanceledException error) when (!_token.IsCancellationRequested)
        {
            throw new TimeoutException("control", error);
        }
        finally
        {
            M_Slots.Release();
        }
    }

    private static bool ValidId(JsonElement _id) => Regex.IsMatch(_id.GetString()!, @"\A[a-f0-9]{64}\z");
    private static bool Pair(JsonElement _row, string _prefix)
    {
        var channel = _row.GetProperty(_prefix + "channel");
        var message = _row.GetProperty(_prefix + "message");
        return channel.ValueKind == JsonValueKind.Null ? message.ValueKind == JsonValueKind.Null :
            channel.GetInt64() > 0 && message.GetInt64() > 0;
    }

    internal async Task<Room> CreateAsync(Opening _request, CancellationToken _token)
    {
        var row = await CallAsync("create", _request, _token);
        return new(row.GetProperty("session_id").GetString()!, row.GetProperty("capability").GetString()!,
            row.GetProperty("expires").GetDouble(), row.GetProperty("published").GetBoolean());
    }

    internal async Task InviteAsync(Opening _request, Func<Room, bool, CancellationToken, Task<MessageRef>> _publish,
        Func<MessageRef, CancellationToken, Task> _delete, CancellationToken _token)
    {
        List<MessageRef> sent = [];
        try
        {
            var room = await CreateAsync(_request, _token);
            if (room.Published)
            {
                return;
            }
            foreach (bool admin in new[] { true, false })
            {
                var reference = await _publish(room, admin, _token);
                sent.Add(reference);
                await CallAsync("bind", new { session_id = room.Session, reference.Channel, reference.Message, admin }, _token);
            }
        }
        catch (Exception failure)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            List<Exception> errors = [failure];
            for (int i = 0; i < 3 && !deadline.IsCancellationRequested; i++)
            {
                try
                {
                    await CallAsync("abort", _request, deadline.Token);
                    break;
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }
            foreach (var item in sent)
            {
                try
                {
                    await _delete(item, deadline.Token);
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }
            if (errors.Count > 1)
            {
                throw new AggregateException(errors);
            }
            throw;
        }
    }

    // Only the relay changes room state. Recheck policy at each dispatch so a
    // concurrent reactivation cannot close another guild's newly admitted room.
    internal async Task CloseInactiveAsync(Database _db, Func<long, bool> _inactive, CancellationToken _token)
    {
        var rooms = _db.Read(_s => _s.GetRows(
            "SELECT i.guild_id,i.session_id FROM v2_watch_intents i JOIN watch_sessions w ON w.session_id=i.session_id " +
            "AND i.guild_id=w.guild_id WHERE i.closed=0 ORDER BY i.created LIMIT 8",
            _r => (Guild: _r.GetInt64(0), Session: _r.GetString(1))));
        List<Exception> errors = [];
        foreach (var room in rooms)
        {
            if (!_inactive(room.Guild)) { continue; }
            try
            {
                Check(Regex.IsMatch(room.Session, @"\A[a-f0-9]{64}\z"));
                await CallAsync("close", new { session_id = room.Session }, _token);
            }
            catch (Exception error) when (!_token.IsCancellationRequested) { errors.Add(error); }
        }
        if (errors.Count != 0) { throw new AggregateException(errors); }
    }

    internal async Task CleanupAsync(Func<MessageRef, CancellationToken, Task> _delete, CancellationToken _token,
        bool _confirm = false)
    {
        await M_Cleanup.WaitAsync(_token);
        try
        {
            await CleanBatchAsync(_delete, _token);
            if (_confirm && (await CallAsync("cleanup", new { }, _token)).GetProperty("items").GetArrayLength() != 0)
            {
                throw new IOException("cleanup pending");
            }
        }
        finally { M_Cleanup.Release(); }
    }

    private async Task CleanBatchAsync(Func<MessageRef, CancellationToken, Task> _delete, CancellationToken _token)
    {
        var data = await CallAsync("cleanup", new { }, _token);
        var rows = data.GetProperty("items");
        int count = rows.GetArrayLength();
        int start = M_Offset < count ? M_Offset : 0;
        // Persistent permission errors must not starve every subsequent room.
        M_Offset = start + 8 < count ? start + 8 : 0;
        List<Exception> errors = [];
        foreach (var row in rows.EnumerateArray().Skip(start).Take(8))
        {
            try
            {
                int before = errors.Count;
                foreach (string prefix in new[] { "", "admin_" })
                {
                    if (row.GetProperty(prefix + "channel") is { ValueKind: JsonValueKind.Number } channel)
                    {
                        try
                        {
                            await _delete(new(channel.GetInt64(), row.GetProperty(prefix + "message").GetInt64()), _token);
                        }
                        catch (Exception error) when (!_token.IsCancellationRequested)
                        {
                            errors.Add(error);
                        }
                    }
                }
                if (errors.Count != before) { continue; }
                var session = row.GetProperty("session_id").GetString()!;
                await CallAsync("ack", new { session_id = session }, _token);
                Cleaned?.Invoke(IncidentId("close", session));
            }
            catch (Exception error) when (!_token.IsCancellationRequested)
            {
                errors.Add(error);
            }
        }
        if (errors.Count != 0)
        {
            throw new AggregateException(errors);
        }
    }

    public void Dispose()
    {
        M_Client.Dispose();
        M_Slots.Dispose();
        M_Cleanup.Dispose();
        CryptographicOperations.ZeroMemory(M_Key);
    }
}
