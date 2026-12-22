namespace DiscordBot.Worker;

// One instance per guild, retained across songs and main Gateway reconnects.
internal sealed class VoiceRecovery(TimeProvider _clock)
{
    private readonly Queue<long> M_Joins = new();
    private bool M_Lost;
    internal void Lost() => M_Lost = true;
    internal int Count
    {
        get
        {
            while (M_Joins.TryPeek(out long time) && _clock.GetElapsedTime(time) >= TimeSpan.FromMinutes(5))
            { M_Joins.Dequeue(); }
            return M_Joins.Count;
        }
    }
    internal bool Admit()
    {
        if (!M_Lost) { return true; }
        if (Count >= 2) { return false; }
        M_Joins.Enqueue(_clock.GetTimestamp());
        M_Lost = false;
        return true;
    }
}

// Keep the existing incident journal contract. Only bounded codes and numeric measurements enter Causes.
internal sealed class VoiceFault(string _code, string _gateway, string _rtp, Exception? _inner = null)
    : Exception(_code, _inner)
{
    internal string Code { get; } = _code;
    internal string Gateway { get; } = _gateway;
    internal string Rtp { get; } = _rtp;
    internal string Decoder { get; set; } = "unknown";
    internal bool Halt => Code is "voice_limit" or "voice_removed" or "voice_permission";
}
