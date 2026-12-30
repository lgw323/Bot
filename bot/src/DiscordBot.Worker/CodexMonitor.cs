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
        if (!file.Exists)
        {
            if (File.Exists(PathName + ".part")) { throw new InvalidDataException(); }
            return new() { Version = 1, Destination = destination };
        }
        if (file.Length > 4194304 || !OperatingSystem.IsWindows() && file.UnixFileMode != C_Private)
        {
            throw new InvalidDataException();
        }
        var state = JsonSerializer.Deserialize<CodexState>(File.ReadAllBytes(file.FullName), S_Json);
        if (state is not { Version: 1 } || state.Destination != destination || !state.Activity.Valid || state.Panel is { Valid: false } || state.Cases.Count > 512 ||
            state.Repost is { } repost && (repost.Plan.Length != 64 || repost.Receipt.Length != 16 ||
                repost.Remaining.Length > 100 || repost.Remaining.Any(_t => _t.Id == 0 || _t.Receipt.Length != 16)) ||
            state.Cases.Any(_case => _case == null || _case.Keys.Count is < 1 or > 16 ||
                !_case.Keys.Contains(_case.Current.Id) || !Enum.IsDefined(_case.Current.Kind) ||
                _case.LegacyMessage != null && _case.ComponentMessage != null ||
                _case.ComponentEdit != null && (_case.ComponentMessage == null || _case.Delivery != null || _case.ComponentEdit.Action != CodexAction.Edit) ||
                _case.Older.Any(_t => _t.Id == 0 || _t.Receipt.Length != 16) ||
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
        StorageError = true;
        string temp = PathName + ".part";
        if (new FileInfo(temp).LinkTarget != null) { throw new InvalidDataException(); }
        File.Delete(temp); // Interrupted write. The exclusive state lock is held.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = C_Private; }
        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, _state, S_Json);
            if (stream.Length > 4194304)
            {
                // 기존 발송 영수증과 예약이 통계보다 우선한다.
                _state.Activity.Posts.Clear();
                _state.Activity.Changes.Clear();
                _state.Activity.Partial = _clock.GetUtcNow();
                stream.SetLength(0);
                JsonSerializer.Serialize(stream, _state, S_Json);
                if (stream.Length > 4194304) { throw new InvalidDataException(); }
            }
            stream.Flush(true);
        }
        File.Move(temp, PathName, true);
        StorageError = false;
    }

    private FileStream Acquire()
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
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal CodexState Snapshot()
    {
        using var gate = Acquire();
        return Load();
    }

    internal void SavePanel(CodexPanelId? _expected, CodexPanelId? _next)
    {
        using var gate = Acquire();
        var state = Load();
        if (state.Panel != _expected || _next is { Valid: false } || _next == null && _expected?.Message != null) { throw new InvalidDataException(); }
        state.Panel = _next;
        Save(state);
    }

    internal MonitorSamples Samples { get; } = new();
    internal bool StorageError { get; private set; }
    private CodexFault M_Stage;
    private bool M_Editing;

    internal async Task TickAsync(CancellationToken _token)
    {
        StorageError = true;
        using var gate = Acquire();
        var state = Load();
        StorageError = false;
        var now = _clock.GetUtcNow();
        NotBefore = state.NextPoll;
        if (now < NotBefore) { return; }
        state.Activity.Begin(state.FeedNext, now);
        M_Stage = CodexFault.Http;
        M_Editing = false;
        CodexSnapshot snapshot;
        try { snapshot = await PollAsync(state, now, _token); }
        catch (Exception error) when (!_token.IsCancellationRequested && !StorageError)
        {
            // 판정 도중 예외가 난 객체의 일부 변경은 기록하지 않는다.
            var saved = Load();
            now = _clock.GetUtcNow();
            var fault = M_Stage == CodexFault.Http && error is OperationCanceledException or TimeoutException
                ? CodexFault.Timeout : M_Stage;
            if (saved.Activity.InFlightFeed.HasValue) { Samples.Record(now, false); }
            saved.Activity.Fail(fault, now);
            if (M_Stage == CodexFault.Delivery)
            {
                saved.Activity.DeliveryFailure = now;
                saved.Activity.DeliveryBlocked = true;
                saved.Activity.EditFailed = M_Editing;
            }
            Save(saved);
            throw;
        }
        // A maintenance/readback fault must not block normal notification delivery or reconciliation.
        if (!snapshot.Feed && _channel is ICodexArchive archive)
        {
            await ReviewAsync(state, snapshot, archive, _token);
        }
    }

    private async Task<CodexSnapshot> PollAsync(CodexState _state, DateTimeOffset _now, CancellationToken _token)
    {
        var state = _state;
        var now = _now;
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
            M_Stage = CodexFault.Limited;
            var retry = response.Headers.RetryAfter;
            var after = retry?.Date ?? now.Add(retry?.Delta ?? TimeSpan.FromMinutes(5));
            if (after > state.NextPoll) { NotBefore = state.NextPoll = after; }
            Save(state);
        }
        response.EnsureSuccessStatusCode();
        M_Stage = CodexFault.Format;
        var snapshot = CodexSource.Read(response, await response.Content.ReadAsByteArrayAsync(_token), feed, now);
        M_Stage = CodexFault.Delivery;
        // A POST may have reached Discord even if its response never reached this process.
        foreach (var entry in state.Cases.Where(_case => _case.Pending?.Attempted == true))
        {
            await _channel.ValidateAsync(_token);
            entry.Finish(now, await _channel.FindAsync(entry.Pending!.Receipt, _token));
            Save(state);
            if (entry.Message == null) { throw new InvalidDataException("delivery uncertain"); }
            state.Activity.DeliveryBlocked = false;
        }
        M_Stage = CodexFault.Judgment;
        state.Apply(snapshot, now);
        state.Activity.Complete(snapshot, now);
        Samples.Record(now, true);
        M_Stage = CodexFault.Delivery;
        Save(state);
        foreach (var entry in state.Cases.Where(_case => _case.Pending != null &&
            !(_case.Current.Kind == CodexKind.Watch && _case.MissingSince != null) &&
            !(feed && _case.Current.Kind is CodexKind.Watch or CodexKind.Closed or CodexKind.Pending))
            .OrderByDescending(_case => _case.Current.Reset).ThenByDescending(_case => _case.Current.Latest).Take(8))
        {
            var job = entry.Pending!;
            if (entry.Current.Ends <= now || job.Action != CodexAction.Edit && entry.Current.Latest < now.AddHours(-24) &&
                !(entry.Current.Deadline > now))
            {
                entry.Pending = null;
                Save(state);
                continue;
            }
            bool edit = M_Editing = job.Action == CodexAction.Edit;
            await _channel.ValidateAsync(_token);
            if (!edit && await _channel.FindAsync(job.Receipt, _token) is { } found)
            {
                state.Activity.DeliveryBlocked = false;
                entry.Finish(now, found);
                Save(state);
                continue;
            }
            now = _clock.GetUtcNow();
            if (entry.Current.Kind == CodexKind.Watch && entry.Current.Deadline <= now) { continue; }
            string? jump = state.Panel?.Message is { } panel ? $"https://discord.com/channels/{_route.Guild}/{_route.Channel}/{panel}" : null;
            var message = CodexMessage.Build(entry, job, _route.Owner, now, jump);
            if (!edit)
            {
                entry.Pending = job with { Attempted = true };
                Save(state);
            }
            try
            {
                entry.Message = await _channel.PublishAsync(message, edit ? entry.Message!.Value : null, _token);
            }
            catch (FileNotFoundException) when (edit)
            {
                entry.Pending = null;
                Save(state);
                throw;
            }
            catch (Discord.Net.HttpException error) when ((int)error.HttpCode is >= 400 and < 500)
            {
                entry.Pending = edit && error.HttpCode == HttpStatusCode.NotFound ? null : job;
                Save(state);
                throw;
            }
            state.Activity.DeliveryBlocked = false;
            entry.Finish(now, entry.Message);
            Save(state);
        }
        return snapshot;
    }

    // Only a private operator request enables Discord maintenance. Never infer consent from restored state.
    private async Task ReviewAsync(CodexState _state, CodexSnapshot _snapshot, ICodexArchive _archive, CancellationToken _token)
    {
        var request = new FileInfo(Path.Combine(_route.Root.FullName, "ui-v2.request"));
        if (!request.Exists) { return; }
        if (request.LinkTarget != null || request.Length is < 1 or > 96 ||
            !OperatingSystem.IsWindows() && request.UnixFileMode != C_Private) { throw new InvalidDataException(); }
        string command = (await File.ReadAllTextAsync(request.FullName, _token)).Trim();
        bool auto = command == "auto-v2";
        if (!auto && command != "review-v2" && !System.Text.RegularExpressions.Regex.IsMatch(command, @"\Aapply-v2 [0-9a-f]{64}\z"))
        {
            throw new InvalidDataException();
        }
        var now = _clock.GetUtcNow();
        var audit = _state.Cleanup;
        if (auto && (!CodexRetention.Ready(_state, now) || _snapshot.Incomplete ||
            audit.Deleting == null && audit.Full > now.AddDays(-1) && audit.Checked == CodexRetention.Revision(_state, now))) { return; }
        if (command.StartsWith("apply-v2 ", StringComparison.Ordinal) && _state.Repost is { Message: not null, Remaining.Length: 0 }) { return; }
        CodexReview result;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
        if (auto) { limit.CancelAfter(TimeSpan.FromSeconds(20)); }
        try
        {
            result = await CodexMaintenance.RunAsync(_state, _snapshot, now, _archive, command,
                () => Save(_state), limit.Token);
        }
        catch (Exception) when (auto && !_token.IsCancellationRequested && !StorageError)
        {
            audit.Attempt = audit.Failure = now;
            audit.Checked = null;
            audit.Failed++;
            Save(_state);
            throw;
        }
        var report = new FileInfo(Path.Combine(_route.Root.FullName, "ui-v2.result"));
        if (report.LinkTarget != null) { throw new InvalidDataException(); }
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = C_Private; }
        using var stream = new FileStream(report.FullName, options);
        JsonSerializer.Serialize(stream, new { At = _clock.GetUtcNow(), Result = result });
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
            var discord = new CodexDiscord(_client, _route, _gateway);
            var monitor = new CodexMonitor(_route, _clock, http, discord);
            var health = new Health(_log, Operation.Codex);
            using var publisher = new CodexPublisher(monitor, discord, _clock, _log);
            var panelHealth = new Health(_log, Operation.Codex);
            Task editing = Task.CompletedTask;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(65), _clock);
            try
            {
                do
                {
                    if (_gateway?.Live != true) { continue; }
                    if (_clock.GetUtcNow() >= monitor.NotBefore)
                    {
                        await health.CheckAsync(monitor.TickAsync, _stoppingToken);
                    }
                    if (editing.IsCompleted)
                    {
                        await editing;
                        editing = panelHealth.CheckAsync(_ct => publisher.RefreshAsync(_gateway.Connection, _ct), _stoppingToken);
                    }
                } while (await timer.WaitForNextTickAsync(_stoppingToken));
            }
            finally
            {
                await editing;
            }
        }
        catch (Exception) when (_stoppingToken.IsCancellationRequested) { }
        catch (Exception error) { _log.Report(error, Operation.Codex, Guid.NewGuid()); }
    }
}
