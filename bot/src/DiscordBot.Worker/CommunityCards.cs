using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Microsoft.Extensions.Logging;

namespace DiscordBot.Worker;

internal sealed record CardFile(string Name, byte[] Png, string Description)
{
    internal FileAttachment Open() => new(new MemoryStream(Png, false), Name, Description);
}

internal sealed record Standing(Person Person, Member Data, long? Rank, bool Mine = false)
{
    internal string Name => string.IsNullOrWhiteSpace(Person.Name) ? "알 수 없는 멤버" : Person.Name;
    internal string Place => Rank?.ToString("00", CultureInfo.InvariantCulture) ?? "—";
}

internal readonly record struct Progress(decimal Earned, decimal Needed)
{
    internal static Progress From(Member _member)
    {
        int level = _member.Level;
        decimal start = level == 1 ? 0 : Member.GetRequired(level - 1);
        return new(_member.Total - start, Member.GetRequired(level) - start);
    }

    internal float Ratio => Math.Min(MathF.BitDecrement(1f), (float)(Earned / Needed));
    internal string Percent => Earned > 0 && Earned / Needed < 0.0005m ? "<0.1%" :
        Earned / Needed >= 0.9995m ? ">99.9%" : FormattableString.Invariant($"{Earned / Needed * 100:F1}%");
}

// The caller holds the single render slot, so at most one job is in flight.
internal sealed class CardRenderer : IDisposable
{
    private readonly BlockingCollection<Action> M_Jobs = new(1);
    private readonly Thread M_Worker;

    internal CardRenderer()
    {
        M_Worker = new Thread(() =>
        {
            foreach (var job in M_Jobs.GetConsumingEnumerable()) { job(); }
        })
        { IsBackground = true, Name = "Discord card renderer" };
        M_Worker.Start();
    }

    internal Task<CardFile> DrawAsync(Func<CardFile> _draw)
    {
        var result = new TaskCompletionSource<CardFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        M_Jobs.Add(() =>
        {
            try
            {
                if (OperatingSystem.IsLinux() && Thread.CurrentThread.Priority != ThreadPriority.BelowNormal)
                { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; }
                result.SetResult(_draw());
            }
            catch (OperationCanceledException error) { result.SetCanceled(error.CancellationToken); }
            catch (Exception error) { result.SetException(error); }
        });
        return result.Task;
    }

    public void Dispose()
    {
        M_Jobs.CompleteAdding();
        M_Worker.Join();
        M_Jobs.Dispose();
    }
}

// Only the Discord member adapter supplies image addresses. TestServer stays pseudonymous.
internal sealed partial class CommunityCards : IDisposable
{
    private const int C_Limit = 256 * 1024;
    private readonly HttpClient M_Client;
    private readonly TimeProvider M_Time;
    private readonly SemaphoreSlim M_Slot = new(1, 1);
    private Dictionary<string, (DateTimeOffset Until, byte[] Bytes)> M_Cache = [];
    private readonly ITimer M_Expiry;
    private readonly ILogger<CommunityCards>? M_Logger;
    private readonly Lazy<CardRenderer> M_Renderer = new(() => new CardRenderer());
    private readonly Lazy<CardArt> M_Art = new(() => new CardArt());

    internal CommunityCards(TimeProvider _time, HttpMessageHandler? _transport = null, ILogger<CommunityCards>? _logger = null)
    {
        M_Time = _time;
        M_Logger = _logger;
        // Drop the entire batch, including keys, even when commands stop arriving.
        M_Expiry = _time.CreateTimer(_ => Interlocked.Exchange(ref M_Cache, []), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        M_Client = new(_transport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 3,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        })
        { MaxResponseContentBufferSize = C_Limit, Timeout = TimeSpan.FromMilliseconds(800) };
    }

    [GeneratedRegex(@"\Ahttps://cdn\.discordapp\.com/(?:(?:guilds/[0-9]{1,20}/users/[0-9]{1,20}/avatars|avatars/[0-9]{1,20})/(?:a_)?[a-f0-9]{32}\.png\?size=256|embed/avatars/[0-5]\.png)\z", RegexOptions.CultureInvariant)]
    internal static partial Regex Allowed();

    private async Task<byte[]?> DownloadAsync(string _url, CancellationToken _token)
    {
        try
        {
            using var result = await M_Client.GetAsync(_url, _token);
            if (result.StatusCode == System.Net.HttpStatusCode.OK && result.Content.Headers.ContentType?.MediaType == "image/png")
            {
                var bytes = await result.Content.ReadAsByteArrayAsync(_token);
                if (bytes.Length is > 0 and <= C_Limit)
                {
                    return bytes;
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            // Missing avatars use local artwork. Do not log member URLs.
        }
        return null;
    }

    private async Task<Dictionary<string, byte[]>> ImagesAsync(IEnumerable<Person> _people, CancellationToken _token)
    {
        var now = M_Time.GetUtcNow();
        var cache = Volatile.Read(ref M_Cache);
        foreach (string key in cache.Where(_x => _x.Value.Until <= now).Select(_x => _x.Key).ToArray())
        {
            cache.Remove(key);
        }
        var images = new Dictionary<string, byte[]>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(_token);
        budget.CancelAfter(1200);
        var urls = _people.Select(_p => _p.Avatar).OfType<string>().Where(_url => Allowed().IsMatch(_url)).Distinct().Take(11);
        foreach (var batch in urls.Chunk(3))
        {
            var items = await Task.WhenAll(batch.Select(async _key =>
                (Key: _key, Bytes: cache.TryGetValue(_key, out var hit) ? hit.Bytes : await DownloadAsync(_key, budget.Token))));
            foreach (var item in items)
            {
                if (item.Bytes == null) { continue; }
                images[item.Key] = item.Bytes;
                if (cache.ContainsKey(item.Key)) { continue; }
                if (cache.Count >= 32)
                {
                    cache.Remove(cache.MinBy(_x => _x.Value.Until).Key);
                }
                if (cache.Count == 0)
                {
                    M_Expiry.Change(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
                }
                cache[item.Key] = (now.AddMinutes(5), item.Bytes);
            }
        }
        return images;
    }

    // 표시용 추정치다. 메시지 내용이나 지급 방식을 바꾸지 않는다.
    private const decimal C_XpPerCharacter = 2.3m;
    internal static long EstimatedCharacters(long _xp) => (long)Math.Round(_xp / C_XpPerCharacter);

    internal Task<CardFile?> ProfileAsync(string _server, Standing _row, CancellationToken _token) =>
        RenderAsync("profile", [_row.Person], _canvas => _canvas.Profile(_server, _row), _token);

    internal Task<CardFile?> RankingAsync(string _server, Standing[] _rows, CancellationToken _token) =>
        RenderAsync("ranking", _rows.Select(_x => _x.Person), _canvas => _canvas.Ranking(_server, _rows), _token);

    internal Task<CardFile?> BirthdayAsync(Person[] _users, CancellationToken _token) =>
        RenderAsync("birthday", _users.Take(6), _canvas => _canvas.Birthday(_users), _token);

    private async Task<CardFile?> RenderAsync(string _name, IEnumerable<Person> _people, Func<CardCanvas, string> _draw, CancellationToken _token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
        deadline.CancelAfter(_name == "birthday" ? 1800 : 3500);
        var token = deadline.Token;
        try
        {
            await M_Slot.WaitAsync(token);
            try
            {
                var images = await ImagesAsync(_people, token);
                // One render at a time. Keep CPU-bound Skia work off the voice timer's thread pool.
                return await M_Renderer.Value.DrawAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var canvas = new CardCanvas(M_Art.Value, images, token);
                    string alt = _draw(canvas);
                    token.ThrowIfCancellationRequested();
                    var png = canvas.Encode();
                    token.ThrowIfCancellationRequested();
                    return new CardFile(_name + ".png", png, CardCanvas.Shorten(alt, 990));
                });
            }
            finally { M_Slot.Release(); }
        }
        catch (Exception error) when (!_token.IsCancellationRequested)
        {
            // No member, CDN address, exception text or stack in the log.
            M_Logger?.LogWarning("Community {Card} fallback ({ErrorType})", _name, error.GetType().Name);
            return null;
        }
    }

    public void Dispose()
    {
        if (M_Renderer.IsValueCreated) { M_Renderer.Value.Dispose(); }
        if (M_Art.IsValueCreated) { M_Art.Value.Dispose(); }
        M_Expiry.Dispose();
        Interlocked.Exchange(ref M_Cache, []);
        M_Client.Dispose();
        M_Slot.Dispose();
    }
}
