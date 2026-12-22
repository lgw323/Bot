using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscordBot.Worker;

internal static class MusicState
{
    // Python ensure_ascii=False, sort_keys=True. 숫자는 Python이 기록한 원문을 유지한다.
    private static string GetCanonical(JsonNode? _node)
    {
        return _node switch
        {
            null => "null",
            JsonObject obj => "{" + string.Join(",", obj.OrderBy(_p => _p.Key, StringComparer.Ordinal)
                .Select(_p => GetString(_p.Key) + ":" + GetCanonical(_p.Value))) + "}",
            JsonArray array => "[" + string.Join(",", array.Select(GetCanonical)) + "]",
            _ when _node.GetValueKind() == JsonValueKind.String => GetString(_node.GetValue<string>()),
            _ => _node.ToJsonString()
        };
    }

    private static string GetString(string _text)
    {
        var result = new StringBuilder("\"");
        foreach (char c in _text)
        {
            result.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\f' => "\\f",
                '\b' => "\\b",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString()
            });
        }
        return result.Append('"').ToString();
    }

    internal static string LegacyId(JsonObject _row) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(GetCanonical(_row))));

    internal static string GetDigest(JsonObject _record)
    {
        var state = (JsonObject)_record.DeepClone();
        var meta = state["_v2"]?.AsObject() ?? throw new InvalidDataException();
        state.Remove("_v2");
        meta.Remove("checksum");
        var data = new JsonObject { ["state"] = state, ["metadata"] = meta };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(GetCanonical(data))));
    }

    internal static JsonObject Read(ReadOnlySpan<byte> _data)
    {
        if (_data.Length > 4194304 || JsonNode.Parse(_data) is not JsonObject root || root.Count > 4)
        {
            throw new InvalidDataException();
        }
        foreach (var (key, value) in root)
        {
            if (!long.TryParse(key, System.Globalization.NumberStyles.None, null, out long guild) || guild <= 0 || value is not JsonObject record)
            {
                throw new InvalidDataException();
            }
            if (!record.ContainsKey("_v2"))
            {
                continue;
            }
            if (record["_v2"] is not JsonObject meta || meta["version"]?.GetValue<int>() != 2 ||
                meta["revision"]?.GetValue<long>() is not >= 0 || meta["identity"]?.GetValue<string>().Length is not (> 0 and <= 64) ||
                meta["session_id"]?.GetValue<string>().Length is 0 or > 128 ||
                meta["paused"] is { } flag && flag.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ||
                meta["checksum"]?.GetValue<string>() != GetDigest(record))
            {
                throw new InvalidDataException();
            }
        }
        return root;
    }

    internal static byte[] GetCheckpoint(JsonObject _root, long _guild, long _revision, int _elapsed, bool _paused)
    {
        var copy = (JsonObject)_root.DeepClone();
        var record = copy[_guild.ToString()]?.AsObject() ?? throw new InvalidDataException();
        var meta = record["_v2"]?.AsObject() ?? throw new InvalidDataException();
        if (meta["revision"]?.GetValue<long>() != _revision || _elapsed < 0 || meta["checksum"]?.GetValue<string>() != GetDigest(record))
        {
            throw new InvalidDataException();
        }
        meta["revision"] = checked(_revision + 1);
        meta["identity"] = Guid.NewGuid().ToString("N");
        meta["paused"] = _paused;
        record["elapsed_seconds"] = _elapsed;
        meta["checksum"] = GetDigest(record);
        byte[] data = Encoding.UTF8.GetBytes(GetCanonical(copy));
        Read(data);
        return data;
    }
}
