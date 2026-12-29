using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace DiscordBot.Worker;

internal sealed class BirthdayMentionDenied : UnauthorizedAccessException;

internal enum Operation { Startup, Message, Command, Voice, Birthday, Shutdown, Gateway, Watch, Admin, Audio, Database, Codex }
internal enum Recovery { Failed, Scheduled, Recovered, Uncertain, First, Retrying, Cancelled }
internal sealed record Location(string File, int Line, string? Method, string? Class = null);
internal sealed record Cause(string Type, Location? Origin);
internal sealed record AudioTrace(string First, int FirstClose, Guid FirstWork, string Last, int LastClose, Guid LastWork,
    int Attempts, int Successes, bool Halt, bool Sent = false, bool User = false);
internal sealed record Incident(Operation Event, string Code, Guid CorrelationId, int Attempt, int Limit,
    Recovery State, DateTimeOffset KoreanTime, Location? Handler, List<Cause> Causes, Guid? WorkId = null, Guid? CycleId = null, DateTimeOffset? Started = null, DateTimeOffset? Next = null, AudioTrace? Audio = null);

internal sealed class Diagnostics(ILogger<Diagnostics> _logger, TimeProvider _clock)
{
    private static Location? GetLocation(string? _path, int _line, string? _method)
    {
        string? file = _path?.Replace('\\', '/');
        if (file == null || !System.Text.RegularExpressions.Regex.IsMatch(file, @"\A/bot/[A-Za-z0-9_]{1,96}\.cs\z") || _line < 1)
        {
            return null;
        }
        return new(file[1..], _line, _method);
    }

    private static Location? FindOrigin(StackTrace _trace, string? _file = null)
    {
        foreach (var frame in _trace.GetFrames())
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            // Do not attribute a throw in another source file to the Worker that awaited it.
            if (_file == null && type?.Assembly != typeof(Diagnostics).Assembly && frame.GetFileLineNumber() > 0)
            {
                return null;
            }
            if (type?.Assembly != typeof(Diagnostics).Assembly || _file != null && frame.GetFileName() != _file)
            {
                continue;
            }
            if (method?.Name == "MoveNext" && type.DeclaringType is { } owner)
            {
                method = owner.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                    .FirstOrDefault(_m => _m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType == type);
            }
            string? name = method?.Name;
            if (name?.StartsWith('<') == true)
            {
                name = name.Split('>')[0][1..];
            }
            if (GetLocation(frame.GetFileName(), frame.GetFileLineNumber(), name) is { } location)
            {
                var ownerType = method?.DeclaringType ?? type;
                while (ownerType.Name.StartsWith('<') && ownerType.DeclaringType != null)
                {
                    ownerType = ownerType.DeclaringType;
                }
                return location with { Class = ownerType.Name };
            }
        }
        return null;
    }

    internal event Action<Incident>? Changed;
    internal Incident Report(Exception _error, Operation _event, Guid _correlation,
        Recovery _state = Recovery.Failed, int _attempt = 1, int _limit = 1,
        Guid? _work = null, Guid? _cycle = null, AudioTrace? _audio = null,
        [CallerFilePath] string _file = "", [CallerLineNumber] int _line = 0, [CallerMemberName] string _method = "")
    {
        List<Cause> causes = [];
        for (Exception? current = _error; current != null && causes.Count < 3; current = current.InnerException)
        {
            var type = current.GetType();
            bool gateway = _event == Operation.Gateway && (type == typeof(Discord.WebSocket.GatewayReconnectException) ||
                type == typeof(Discord.Net.WebSocketClosedException) || type == typeof(System.Net.WebSockets.WebSocketException) ||
                type == typeof(System.Net.Sockets.SocketException));
            string kind = gateway || current is HttpRequestException or Discord.Net.HttpException or MediaFailure or ToolFailure || type.Assembly == typeof(Exception).Assembly || type.Assembly == typeof(SqliteException).Assembly ||
                type.Assembly == typeof(InvalidDataException).Assembly ? type.Name : "Exception";
            causes.Add(new(kind, FindOrigin(new StackTrace(current, true))));
        }
        if (_error is VoiceFault voice)
        {
            // The journal has three slots. Keep the inner exception at its own site and the wrapper site with the gateway evidence.
            var outer = new Cause("VoiceFault", causes[0].Origin);
            var nested = causes.Count > 1 ? causes[1] : null;
            causes = [nested ?? outer, new(voice.Gateway + "_" + voice.Decoder, nested == null ? null : outer.Origin), new(voice.Rtp, null)];
        }
        string? signal = _event == Operation.Gateway ? GatewayDiagnosis.Code(_error) : null;
        string code = signal ?? (_error is AggregateException { InnerException: { } inner } ? inner : _error) switch
        {
            Discord.Net.HttpException response => $"http_{(int)response.HttpCode}",
            HttpRequestException { StatusCode: { } status } => $"http_{(int)status}",
            HttpRequestException => "transport",
            VoiceFault voiceError => voiceError.Code,
            MediaFailure media when MediaFailure.Reason(media.Code) != null || media.Code is "other_voice_channel" or "voice_connect" or
                "voice_negotiation" or "voice_lost" or "voice_no_rtp" or "trial_only" or "join_saved_channel_first" => media.Code,
            ToolFailure { MentionsForbidden: true } => "tool_text_403_unconfirmed",
            ToolFailure { Tool: "ffmpeg" } => "ffmpeg_exit",
            ToolFailure { Tool: "extractor" } => "extractor_exit",
            ToolFailure => "tool_exit",
            OperationCanceledException => "cancellation",
            TimeoutException => "deadline_exceeded",
            BirthdayMentionDenied => "birthday_mention_denied",
            UnauthorizedAccessException => "authorization",
            InvalidDataException or SqliteException { SqliteErrorCode: 11 or 26 } => "data_integrity",
            SqliteException { SqliteErrorCode: 5 or 6 } => "database_busy",
            SqliteException { SqliteErrorCode: 3 or 8 } => "database_readonly",
            SqliteException => "database_unavailable",
            ArgumentException => "validation",
            _ => "internal"
        };
        var handler = GetLocation(_file, _line, _method);
        if (handler != null && FindOrigin(new StackTrace(1, true), _file) is { } site && site.Method == _method)
        {
            handler = handler with { Class = site.Class };
        }
        else { handler = null; }
        Incident incident = new(_event, code, _correlation, _attempt, _limit, _state,
            _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9)), handler, causes, _work, _cycle, Audio: _audio);
        return Publish(incident);
    }

    internal Incident Transition(Incident _previous, Recovery _state, int _attempt, TimeSpan? _delay = null)
    {
        return Publish(_previous with
        {
            Started = _previous.Started ?? _previous.KoreanTime,
            State = _state,
            Attempt = _attempt,
            Next = _delay.HasValue ? _clock.GetUtcNow().Add(_delay.Value).ToOffset(TimeSpan.FromHours(9)) : null,
            KoreanTime = _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9))
        });
    }

    private Incident Publish(Incident _incident)
    {
        _logger.LogWarning("Event {Operation} Code {Code} Correlation {CorrelationId} Incident {Incident}",
            _incident.Event, _incident.Code, _incident.CorrelationId, JsonSerializer.Serialize(_incident));
        Changed?.Invoke(_incident);
        return _incident;
    }
}

internal sealed class ToolFailure(bool _mentionsForbidden = false, string? _source = null) : Exception
{
    internal string? Tool { get; } = _source;
    internal bool MentionsForbidden { get; } = _mentionsForbidden;
}
