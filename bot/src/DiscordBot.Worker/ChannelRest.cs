using Discord.Net.Rest;
using System.Text.Json.Nodes;
using Headers = System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>>>;

namespace DiscordBot.Worker;

// Discord.Net 3.20.2 only accepts uploads in MessageProperties.Attachments.
// Convert our trailing placeholders to existing snowflakes inside the SDK request queue.
internal sealed class ChannelRest(IRestClient _inner) : IRestClient
{
    internal const string C_Keep = "retain-panel-";
    public void Dispose() => _inner.Dispose();
    public void SetHeader(string _key, string _value) => _inner.SetHeader(_key, _value);
    public void SetCancelToken(CancellationToken _token) => _inner.SetCancelToken(_token);
    public Task<RestResponse> SendAsync(string _method, string _endpoint, CancellationToken _token,
        bool _head, string _reason, Headers _headers) =>
        _inner.SendAsync(_method, _endpoint, _token, _head, _reason, _headers);
    public Task<RestResponse> SendAsync(string _method, string _endpoint, string _json, CancellationToken _token,
        bool _head, string _reason, Headers _headers) =>
        _inner.SendAsync(_method, _endpoint, _json, _token, _head, _reason, _headers);

    public Task<RestResponse> SendAsync(string _method, string _endpoint, IReadOnlyDictionary<string, object> _parts,
        CancellationToken _token, bool _head, string _reason, Headers _headers)
    {
        if (_method == "PATCH" && _endpoint.StartsWith("channels/", StringComparison.Ordinal) &&
            _parts.TryGetValue("payload_json", out var raw) && raw is string json && json.Contains(C_Keep, StringComparison.Ordinal))
        {
            var body = JsonNode.Parse(json)!.AsObject();
            var files = body["attachments"]!.AsArray();
            var parts = new Dictionary<string, object>(_parts);
            for (int i = files.Count - 1; i >= 0; i--)
            {
                string name = files[i]!["filename"]!.GetValue<string>();
                if (!name.StartsWith(C_Keep, StringComparison.Ordinal)) { break; }
                var retained = name[C_Keep.Length..].Split('_', 2);
                if (retained.Length != 2 || !ulong.TryParse(retained[0], out ulong id) || id == 0 || !parts.Remove($"files[{i}]"))
                { throw new InvalidDataException("panel attachment"); }
                files[i] = new JsonObject { ["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture), ["filename"] = retained[1] };
            }
            if (parts.Count == 1) { return _inner.SendAsync(_method, _endpoint, body.ToJsonString(), _token, _head, _reason, _headers); }
            parts["payload_json"] = body.ToJsonString();
            _parts = parts;
        }
        return _inner.SendAsync(_method, _endpoint, _parts, _token, _head, _reason, _headers);
    }
}
