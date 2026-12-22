using Microsoft.Extensions.DependencyInjection;
using System.Net.WebSockets;
using System.Text.Json;

namespace DiscordBot.Worker;

internal sealed partial class TrialRun
{
    private async Task RehearseAsync(IServiceProvider _services, CancellationToken _ct)
    {
        var command = _services.GetRequiredService<Commands>();
        var caller = TestServer.Lookup(1)!;
        foreach (string name in new[] { "내정보", "내정보", "랭킹", "생일등록", "생일목록", "생일삭제" })
        {
            await command.HandleAsync(new(name, (long)M_Site.Guild, "시험", caller, TestServer.Lookup, caller, false, 4, 5), _reply =>
            {
                if (!_reply.Defer) { Mark((_reply.File == null ? "mock.reply." : "mock.image.") + name); }
                return Task.CompletedTask;
            }, _ct);
        }
        if (!M_Counts.ContainsKey("mock.image.랭킹") || M_Counts.GetValueOrDefault("mock.image.내정보") != 2)
        { throw new InvalidDataException(); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(12000);
        var token = limit.Token;
        using var watch = new Watch(M_Site.ControlUri, M_Site.ControlKey!, TimeProvider.System);
        var opening = new Opening(7, 2, "42", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var room = await watch.CreateAsync(opening, token);
        List<MessageRef> bound = [];
        Task RemoveAsync(MessageRef _ref, CancellationToken _cancel)
        {
            if (!bound.Remove(_ref)) { throw new InvalidDataException(); }
            return Task.CompletedTask;
        }
        await watch.InviteAsync(opening, (_, _admin, _) =>
        {
            bound.Add(_admin ? new(1, 3) : new(2, 4));
            return Task.FromResult(bound.Last());
        }, RemoveAsync, token);
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        foreach (var socket in new[] { first, second })
        {
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", TestServer.C_Origin);
            await socket.ConnectAsync(new("ws://127.0.0.1:39751/ws/" + room.Capability + "?relay=2"), token);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "join", username = socket == first ? "one" : "two" }),
                WebSocketMessageType.Text, true, token);
            await socket.ReceiveAsync(new byte[16384], token);
        }
        await second.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "chat", text = "check" }), WebSocketMessageType.Text, true, token);
        byte[] buffer = new byte[16384];
        while (true)
        {
            var frame = await first.ReceiveAsync(buffer, token);
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
            if (doc.RootElement.GetProperty("type").GetString() == "chat" && doc.RootElement.GetProperty("text").GetString() == "check") { break; }
        }
        // Seed only the isolated database. The public add endpoint would call YouTube oEmbed.
        var database = _services.GetRequiredService<Database>();
        const string C_Sample = "https://youtu.be/aaaaaaaaaaa";
        await database.WriteAsync(_db => _db.Execute(
            "INSERT INTO watch_playlists(session_id,video_url,video_title,added_by,order_index) VALUES($0,$1,'sample','one',1),($0,$2,'other','two',2)",
            room.Session, C_Sample, "https://youtu.be/bbbbbbbbbbb"), token);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new(TestServer.C_Origin), MaxResponseContentBufferSize = 16384 };
        string path = "/api/playlist/" + room.Capability;
        async Task<int> CountAsync()
        {
            using var data = JsonDocument.Parse(await http.GetStringAsync(path, token));
            return data.RootElement.GetProperty("playlist").GetArrayLength();
        }
        if (await CountAsync() != 2) { throw new InvalidDataException(); }
        http.DefaultRequestHeaders.Add("Origin", TestServer.C_Origin);
        http.DefaultRequestHeaders.Add("X-Watch-CSRF", "1");
        using var removed = await http.PostAsync(path + "/remove?video_url=" + Uri.EscapeDataString(C_Sample), null, token);
        if (!removed.IsSuccessStatusCode || await CountAsync() != 1) { throw new InvalidDataException(); }
        Mark("mock.queue");
        await watch.CallAsync("close", new { session_id = room.Session }, token);
        foreach (var socket in new[] { first, second })
        {
            while ((await socket.ReceiveAsync(buffer, token)).MessageType != WebSocketMessageType.Close) { token.ThrowIfCancellationRequested(); }
        }
        await watch.CleanupAsync(RemoveAsync, token);
        if (database.Read(_db => _db.GetValue("SELECT count(*) FROM watch_playlists WHERE session_id=$0", room.Session)) is not 0L)
        { throw new InvalidDataException(); }
        if (bound.Count > 0) { throw new InvalidDataException(); }
        Mark("mock.watch");

    }
}
