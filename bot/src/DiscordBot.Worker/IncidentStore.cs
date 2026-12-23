using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

// A single Host owns this directory. Reserve a send before calling Discord, never blindly replay it.
internal sealed class IncidentStore(DirectoryInfo _root, ulong _app, ulong _channel, TimeProvider _clock)
{
    internal sealed record Row(Incident Item, ulong? Message = null, bool Pending = true, bool Searching = false, DateTimeOffset? Retry = null, Incident? Initial = null)
    {
        // Keep a short timeline in RAM. The persisted first timestamp, current evidence and receipt stay v1.
        [JsonIgnore] internal Incident[] Trail { get; init; } = [];
    }
    private sealed record Journal(int Version, ulong App, ulong Channel, Row[] Rows);
    private readonly Lock M_Gate = new();
    private Dictionary<Guid, Row>? M_Items;
    private const int C_Capacity = 128;
    private const int C_Bytes = 512 * 1024;
    private string PathName => Path.Combine(_root.FullName, "admin-incidents.json");

    private static bool IsValid(Incident _item)
    {
        static bool Safe(string? _word) => _word is { Length: > 0 and <= 128 } &&
            _word.All(_c => char.IsAsciiLetterOrDigit(_c) || _c == '_');
        static bool Valid(Location? _location) => _location == null ||
            _location is { Line: > 0, File.Length: <= 128 } && Regex.IsMatch(_location.File, @"\Abot/[A-Za-z0-9_]+\.cs\z")
            && (_location.Method == null || Safe(_location.Method)) && Safe(_location.Class);
        return _item is { Attempt: >= 0, Limit: >= 0, Causes.Count: <= 3 } && _item.CorrelationId != Guid.Empty &&
            (_item.Audio == null || Safe(_item.Audio.First) && Safe(_item.Audio.Last)) &&
            Enum.IsDefined(_item.Event) && Enum.IsDefined(_item.State) && Safe(_item.Code) && Valid(_item.Handler) &&
            _item.Causes.All(_c => _c != null && Safe(_c.Type) && Valid(_c.Origin));
    }

    private Dictionary<Guid, Row> Read()
    {
        if (M_Items != null) { return M_Items; }
        var file = new FileInfo(PathName);
        if (_root.LinkTarget != null || file.LinkTarget != null) { throw new InvalidDataException(); }
        if (!file.Exists) { return M_Items = []; }
        using var stream = file.OpenRead();
        if (stream.Length > C_Bytes || !OperatingSystem.IsWindows() &&
            (File.GetUnixFileMode(file.FullName) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
        {
            throw new InvalidDataException();
        }
        var journal = JsonSerializer.Deserialize<Journal>(stream, new JsonSerializerOptions
        {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 12
        });
        if (journal is not { Version: 1, Rows.Length: <= C_Capacity } || journal.App != _app || journal.Channel != _channel)
        {
            throw new InvalidDataException();
        }
        Dictionary<Guid, Row> rows = [];
        foreach (var row in journal.Rows)
        {
            if (row == null || !IsValid(row.Item) || row.Message is 0 or > long.MaxValue ||
                row.Initial != null && (!IsValid(row.Initial) || row.Initial.CorrelationId != row.Item.CorrelationId ||
                    row.Initial.Event != row.Item.Event || row.Message.HasValue) ||
                row.Searching && (!row.Pending || row.Message.HasValue) || !row.Pending && !row.Message.HasValue ||
                !rows.TryAdd(row.Item.CorrelationId, row))
            {
                throw new InvalidDataException();
            }
        }
        return M_Items = rows;
    }

    private void Save(Row? _entry = null)
    {
        var rows = Read();
        var cutoff = _clock.GetUtcNow().AddDays(-7);
        if (_entry == null && !rows.Values.Any(_v => _v.Item.KoreanTime <= cutoff)) { return; }
        var next = rows.Values.Where(_v => _v.Item.KoreanTime > cutoff && _v.Item.CorrelationId != _entry?.Item.CorrelationId)
            .OrderByDescending(_v => _v.Item.KoreanTime).Take(C_Capacity - (_entry == null ? 0 : 1)).ToList();
        if (_entry != null) { next.Add(_entry); }
        _root.Create();
        string part = PathName + ".part";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        // Under the exclusive Host lease, a .part file can only be an interrupted write.
        File.Delete(part);
        try
        {
            using (var stream = new FileStream(part, options))
            {
                JsonSerializer.Serialize(stream, new Journal(1, _app, _channel, next.ToArray()));
                if (stream.Length > C_Bytes) { throw new InvalidDataException(); }
                stream.Flush(true);
            }
            File.Move(part, PathName, true);
            M_Items = next.ToDictionary(_v => _v.Item.CorrelationId);
        }
        finally { File.Delete(part); }
    }

    internal void Record(Incident _item)
    {
        lock (M_Gate)
        {
            if (!IsValid(_item)) { throw new InvalidDataException(); }
            if (Read().TryGetValue(_item.CorrelationId, out var old))
            {
                var previous = old.Item;
                bool backup = previous.Event == Operation.Admin && previous.Code.StartsWith("backup_", StringComparison.Ordinal);
                if (previous.CycleId != _item.CycleId || previous.Event != _item.Event ||
                    previous.KoreanTime > _item.KoreanTime || previous.State is Recovery.Recovered or Recovery.Cancelled ||
                    !backup && (previous.Attempt > _item.Attempt || previous.State == Recovery.Failed ||
                        previous.State == _item.State && previous.Attempt == _item.Attempt && previous.Code == _item.Code))
                {
                    return;
                }
                var trail = old.Trail;
                if (trail.Length == 0 && old.Initial != null) { trail = [old.Initial]; }
                if (trail.Length == 10) { trail = [trail[0], .. trail[^7..]]; }
                Save(old with
                {
                    Trail = [.. trail, previous],
                    Initial = !old.Message.HasValue && !old.Searching ? old.Initial ?? previous : old.Initial,
                    Item = _item with { Started = previous.Started ?? previous.KoreanTime },
                    Pending = true
                });
            }
            else { Save(new(_item)); }
        }
    }

    internal Row[] Snapshot()
    {
        lock (M_Gate)
        {
            Save();
            return Read().Values.OrderByDescending(_v => _v.Item.KoreanTime).ToArray();
        }
    }

    internal Incident? Detail(Guid _id, ulong _message)
    {
        lock (M_Gate)
        {
            return Read().TryGetValue(_id, out var row) && row.Message == _message &&
                row.Item.KoreanTime.AddMinutes(10) > _clock.GetUtcNow() ? row.Item : null;
        }
    }

    // Discord I/O is outside the lock. A concurrent recovery is still pending after the first send.
    internal async Task DeliverAsync(Row _row, Func<Row, Task<ulong?>> _deliver)
    {
        var id = _row.Item.CorrelationId;
        lock (M_Gate)
        {
            if (!_row.Pending || _row.Retry > _clock.GetUtcNow() || Read().GetValueOrDefault(id) != _row) { return; }
            Save(_row with { Searching = !_row.Message.HasValue, Retry = _clock.GetUtcNow().AddSeconds(30) });
        }
        ulong? message;
        // If a failure and its recovery both arrived offline, show the failure once and then update it.
        var sent = _row.Searching ? _row.Item : _row.Initial ?? _row.Item;
        try { message = await _deliver(_row with { Item = sent }); }
        catch (Exception error) when (!_row.Searching && !_row.Message.HasValue &&
            (error is Discord.Net.RateLimitedException or UnauthorizedAccessException ||
            error is Discord.Net.HttpException http && (int)http.HttpCode is 400 or 403 or 429))
        {
            lock (M_Gate)
            {
                if (Read().TryGetValue(id, out var current)) { Save(current with { Searching = false }); }
            }
            throw;
        }
        if (message is not > 0) { return; }
        Row? followup = null;
        lock (M_Gate)
        {
            if (Read().TryGetValue(id, out var current))
            {
                var updated = current with { Initial = null, Pending = current.Item != sent, Searching = false, Message = message, Retry = null };
                Save(updated);
                if (_row.Initial != null && updated.Pending) { followup = updated; }
            }
        }
        if (followup != null) { await DeliverAsync(followup, _deliver); }
    }
}
