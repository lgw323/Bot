using System.Net;
using System.Text.Json;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;

namespace DiscordBot.Worker;

internal sealed class CodexMonitor(CodexRoute _route, TimeProvider _clock, HttpClient _http, ICodexChannel _channel)
{
    internal DateTimeOffset NotBefore { get; private set; }
    private string PathName => Path.Combine(_route.Root.FullName, "codex-alerts.json");
    private static readonly JsonSerializerOptions S_Json = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        MaxDepth = 12
    };

    private CodexState Load()
    {
        var file = new FileInfo(PathName);
        string destination = $"{_route.Guild}/{_route.Channel}/{_route.Owner}";
        if (file.LinkTarget != null) { throw new InvalidDataException(); }
        if (!file.Exists) { return new() { Version = 1, Destination = destination }; }
        if (file.Length > 4194304 || !OperatingSystem.IsWindows() && file.UnixFileMode != C_Private)
        {
            throw new InvalidDataException();
        }
        var state = JsonSerializer.Deserialize<CodexState>(File.ReadAllBytes(file.FullName), S_Json);
        if (state is not { Version: 1 } || state.Destination != destination || state.Cases.Count > 512 ||
            state.Cases.Any(_case => _case == null || _case.Keys.Count is < 1 or > 16 ||
                !_case.Keys.Contains(_case.Current.Id) || !Enum.IsDefined(_case.Current.Kind) ||
                _case.History.Count > 16 || _case.NextHours is not (0 or 1 or 6) ||
                _case.Pending is { } job && (!Enum.IsDefined(job.Action) || job.Receipt.Length != 16 ||
                    job.Action == CodexAction.Edit && _case.Message == null)))
        {
            throw new InvalidDataException();
        }
        return state;
    }

    private const UnixFileMode C_Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private void Save(CodexState _state)
    {
        string temp = PathName + ".part";
        if (new FileInfo(temp).LinkTarget != null) { throw new InvalidDataException(); }
        File.Delete(temp); // Interrupted write. The exclusive state lock is held.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = C_Private; }
        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, _state, S_Json);
            if (stream.Length > 4194304) { throw new InvalidDataException(); }
            stream.Flush(true);
        }
        File.Move(temp, PathName, true);
    }

    internal async Task TickAsync(CancellationToken _token)
    {
        if (!_route.Allows(_route.Guild, _route.Channel, _route.Owner, false, true))
        {
            throw new UnauthorizedAccessException();
        }
        var root = new DirectoryInfo(_route.Root.FullName);
        if (OperatingSystem.IsWindows()) { root.Create(); }
        else
        {
            var mode = C_Private | UnixFileMode.UserExecute;
            Directory.CreateDirectory(root.FullName, mode);
            if (root.UnixFileMode != mode) { throw new UnauthorizedAccessException(); }
        }
        string lockPath = PathName + ".lock";
        if (root.LinkTarget != null || new FileInfo(lockPath).LinkTarget != null) { throw new InvalidDataException(); }
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var state = Load();
        var now = _clock.GetUtcNow();
        NotBefore = state.NextPoll;
        if (now < NotBefore) { return; }
        state.Started ??= now;
        bool feed = state.FeedNext;
        NotBefore = state.NextPoll = now.AddSeconds(62);
        state.FeedNext = !feed;
        Save(state);
        using var request = new HttpRequestMessage(HttpMethod.Get, CodexSource.C_Site + (feed ? "api/feed" : "api/forecast"));
        request.Headers.UserAgent.ParseAdd(CodexSource.C_Agent);
        using var response = await _http.SendAsync(request, _token);
        now = _clock.GetUtcNow();
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            var after = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.FromMinutes(5));
            if (after > state.NextPoll) { NotBefore = state.NextPoll = after; }
            Save(state);
        }
        response.EnsureSuccessStatusCode();
        var snapshot = CodexSource.Read(response, await response.Content.ReadAsByteArrayAsync(_token), feed, now);
        // A POST may have reached Discord even if its response never reached this process.
        foreach (var entry in state.Cases.Where(_case => _case.Pending?.Attempted == true))
        {
            await _channel.ValidateAsync(_token);
            entry.Finish(now, await _channel.FindAsync(entry.Pending!.Receipt, _token));
            Save(state);
            if (entry.Message == null) { throw new InvalidDataException("delivery uncertain"); }
        }
        state.Apply(snapshot, now);
        Save(state);
        foreach (var entry in state.Cases.Where(_case => _case.Pending != null &&
            !(_case.Current.Kind == CodexKind.Watch && _case.MissingSince != null) &&
            !(feed && _case.Current.Kind is CodexKind.Watch or CodexKind.Closed or CodexKind.Pending))
            .OrderByDescending(_case => _case.Current.Reset).ThenByDescending(_case => _case.Current.Latest).Take(8))
        {
            var job = entry.Pending!;
            if (job.Action != CodexAction.Edit && entry.Current.Latest < now.AddHours(-24) &&
                !(entry.Current.Deadline > now))
            {
                entry.Pending = null;
                Save(state);
                continue;
            }
            await _channel.ValidateAsync(_token);
            bool edit = job.Action == CodexAction.Edit;
            if (!edit && await _channel.FindAsync(job.Receipt, _token) is { } found)
            {
                entry.Finish(now, found);
                Save(state);
                continue;
            }
            now = _clock.GetUtcNow();
            if (entry.Current.Kind == CodexKind.Watch && entry.Current.Deadline <= now) { continue; }
            var message = CodexMessage.Build(entry, job, _route.Owner, now);
            if (!edit)
            {
                entry.Pending = job with { Attempted = true };
                Save(state);
            }
            try
            {
                entry.Message = await _channel.PublishAsync(message, edit ? entry.Message!.Value : null, _token);
            }
            catch (Discord.Net.HttpException error) when ((int)error.HttpCode is >= 400 and < 500)
            {
                entry.Pending = edit && error.HttpCode == HttpStatusCode.NotFound ? null : job;
                Save(state);
                throw;
            }
            entry.Finish(now, entry.Message);
            Save(state);
        }
    }
}

internal sealed class CodexWorker(CodexRoute _route, TimeProvider _clock, DiscordSocketClient _client, Diagnostics _log, Gateway? _gateway = null)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken _stoppingToken)
    {
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            })
            {
                Timeout = TimeSpan.FromSeconds(12),
                MaxResponseContentBufferSize = 524288
            };
            var monitor = new CodexMonitor(_route, _clock, http, new CodexDiscord(_client, _route, _gateway));
            var health = new Health(_log, Operation.Codex);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(65), _clock);
            do
            {
                if (_gateway?.Live == true && _clock.GetUtcNow() >= monitor.NotBefore)
                {
                    await health.CheckAsync(monitor.TickAsync, _stoppingToken);
                }
            } while (await timer.WaitForNextTickAsync(_stoppingToken));
        }
        catch (Exception) when (_stoppingToken.IsCancellationRequested) { }
        catch (Exception error) { _log.Report(error, Operation.Codex, Guid.NewGuid()); }
    }
}
