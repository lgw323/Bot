using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

// 기존 Python 패널의 세대와 게시 영수증을 유지한다. 시험 앱은 별도 경로를 사용한다.
internal sealed class PanelStore(DirectoryInfo _root, ulong _channel)
{
    private string FileName => Path.Combine(_root.FullName, "operations-panel.json");
    internal sealed record Entry(string Nonce, ulong? Message, DateTimeOffset Created, ulong? Previous = null, DateTimeOffset? PublishedAt = null);

    internal static string? Generation(string? _footer)
    {
        var match = Regex.Match(_footer ?? "", @" · 패널: ([a-f0-9]{24})\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    private FileStream Acquire()
    {
        _root.Create();
        return new(Path.Combine(_root.FullName, ".operations-panel.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal Entry? Read()
    {
        var file = new FileInfo(FileName);
        if (!file.Exists)
        {
            return null;
        }
        if (file.Length > 1024 || file.LinkTarget != null)
        {
            throw new InvalidDataException();
        }
        using var doc = JsonDocument.Parse(File.ReadAllBytes(FileName), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var row = doc.RootElement;
        string nonce = row.GetProperty("nonce").GetString()!;
        ulong? message = row.GetProperty("message").ValueKind == JsonValueKind.Null ? null : row.GetProperty("message").GetUInt64();
        int version = row.GetProperty("version").GetInt32();
        ulong? previous = version == 2 && row.GetProperty("previous").ValueKind != JsonValueKind.Null
            ? row.GetProperty("previous").GetUInt64() : null;
        if (version is not (1 or 2) || row.GetProperty("channel").GetUInt64() != _channel ||
            message is 0 or > long.MaxValue || !Regex.IsMatch(nonce, @"\A[a-f0-9]{24}\z") ||
            row.GetProperty("state").GetString() != (message == null ? "publishing" : "published") ||
            row.EnumerateObject().Count() != (version == 1 ? 5 : 8) ||
            previous is 0 or > long.MaxValue || previous >= message || version == 2 && (
            (row.GetProperty("published_at").ValueKind == JsonValueKind.Null) != (message == null)))
        {
            throw new InvalidDataException("panel");
        }
        return new(nonce, message, version == 2 ? row.GetProperty("created_at").GetDateTimeOffset() : DateTimeOffset.UnixEpoch,
            previous, version == 2 && message.HasValue ? row.GetProperty("published_at").GetDateTimeOffset() : null);
    }

    internal Entry Claim(string? _adopt = null, ulong? _message = null)
    {
        using var gate = Acquire();
        if (Read() != null || (_adopt == null) != (_message == null) || _message is 0 or > long.MaxValue ||
            _adopt != null && !Regex.IsMatch(_adopt, @"\A[a-f0-9]{24}\z"))
        {
            throw new InvalidOperationException("panel claim");
        }
        return Write(new(_adopt ?? Guid.NewGuid().ToString("N")[..24], _message, DateTimeOffset.UtcNow));
    }

    internal Entry Published(string _nonce, ulong _message)
    {
        using var gate = Acquire();
        var entry = Read();
        if (entry == null || entry.Nonce != _nonce || entry.Message != null || _message <= entry.Previous || _message is 0 or > long.MaxValue)
        {
            throw new InvalidOperationException("panel changed");
        }
        return Write(entry with { Message = _message, PublishedAt = DateTimeOffset.UtcNow });
    }

    internal Entry ReplaceDeleted(Entry _expected)
    {
        using var gate = Acquire();
        if (_expected.Message == null || Read() != _expected) { throw new InvalidOperationException("panel changed"); }
        return Write(new(Guid.NewGuid().ToString("N")[..24], null, DateTimeOffset.UtcNow, _expected.Previous));
    }

    internal bool ClaimRequest(ulong _id, DateTimeOffset _now)
    {
        using var gate = Acquire();
        string path = Path.Combine(_root.FullName, "admin-requests.json");
        if (new FileInfo(path) is { Exists: true, Length: > 131072 }) { throw new InvalidDataException(); }
        var entries = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<ulong, long>>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException() : [];
        long now = _now.ToUnixTimeSeconds();
        foreach (var id in entries.Where(_e => _e.Value <= now).Select(_e => _e.Key).ToArray()) { entries.Remove(id); }
        if (_id == 0 || entries.Count >= 2048 || !entries.TryAdd(_id, now + 900)) { return false; }
        using (var file = new FileStream(path + ".part", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, entries);
            file.Flush(true);
        }
        File.Move(path + ".part", path, true);
        return true;
    }

    internal Entry Rotate(Entry _expected)
    {
        using var gate = Acquire();
        if (_expected.Message == null || _expected.Previous != null || Read() != _expected)
        {
            throw new InvalidOperationException("rotation changed");
        }
        return Write(new(Guid.NewGuid().ToString("N")[..24], null, DateTimeOffset.UtcNow, _expected.Message));
    }

    internal void Rejected(Entry _claim, Entry? _original)
    {
        using var gate = Acquire();
        if (_claim.Message != null || Read() != _claim) { throw new InvalidOperationException("panel changed"); }
        if (_original != null) { Write(_original); }
        else { File.Delete(FileName); }
    }

    internal Entry Retire(Entry _expected)
    {
        using var gate = Acquire();
        if (_expected.Message == null || _expected.Previous == null || Read() != _expected)
        {
            throw new InvalidOperationException("retirement changed");
        }
        return Write(_expected with { Previous = null });
    }

    private Entry Write(Entry _entry)
    {
        if (_entry.Message != null && _entry.PublishedAt == null)
        {
            _entry = _entry with { PublishedAt = DateTimeOffset.UtcNow };
        }
        string temp = FileName + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new
                {
                    version = 2,
                    channel = _channel,
                    message = _entry.Message,
                    nonce = _entry.Nonce,
                    state = _entry.Message.HasValue ? "published" : "publishing",
                    previous = _entry.Previous,
                    created_at = _entry.Created,
                    published_at = _entry.PublishedAt
                });
                file.Flush(true);
            }
            File.Move(temp, FileName, true);
            return _entry;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
