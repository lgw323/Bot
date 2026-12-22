namespace DiscordBot.Worker;

// One instance per guild, retained across songs and main Gateway reconnects.
internal sealed class VoiceRecovery(TimeProvider _clock)
{
    private readonly Queue<long> M_Joins = new();
    private bool M_Lost;
    internal int Attempts { get; private set; }
    internal int Successes { get; private set; }
    internal void Connected() { if (M_Retry) { Successes++; M_Retry = false; } }
    private bool M_Retry;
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
        M_Retry = false;
        if (!M_Lost) { return true; }
        if (Count >= 2) { return false; }
        M_Joins.Enqueue(_clock.GetTimestamp());
        Attempts++;
        M_Retry = true;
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
    internal int Close { get; init; }
    internal static string Classify(int _close, bool _loop, string _fallback) => _close switch
    {
        4014 => "voice_removed",
        4021 => "voice_rate_limited",
        4022 => "voice_terminated",
        _ when _loop => "voice_dave_loop",
        4001 or 4002 or 4003 or 4004 or 4005 or 4011 or 4012 or 4016 or 4017 or 4020 => "voice_protocol",
        _ => _fallback
    };

    internal static string Meaning(int _close) => _close switch
    {
        4001 => "알 수 없는 명령",
        4002 => "식별 데이터 해석 실패",
        4003 => "인증 전 요청",
        4004 => "인증 실패",
        4005 => "중복 인증",
        4006 => "세션 무효 · 새 세션 필요",
        4009 => "세션 시간 초과",
        4011 => "서버 없음",
        4012 => "알 수 없는 프로토콜",
        4014 => "개별 연결 해제",
        4015 => "음성 서버 장애",
        4016 => "알 수 없는 암호화 방식",
        4017 => "DAVE 필수",
        4020 => "잘못된 요청",
        4021 => "요청 제한 초과",
        4022 => "통화 종료",
        _ => "의미 미확인"
    };

    internal bool Halt => Code is "voice_limit" or "voice_removed" or "voice_permission" or
        "voice_rate_limited" or "voice_terminated" or "voice_dave_loop" or "voice_protocol" or "voice_cleanup";

    internal string Notice => Code switch
    {
        "voice_rate_limited" => "Discord 요청 제한 · 잠시 후 재생을 눌러 주세요",
        "voice_terminated" => "통화 종료 · 채널 확인 후 재생을 눌러 주세요",
        "voice_removed" => "음성 연결 해제 · 채널 확인 후 재생을 눌러 주세요",
        "voice_dave_loop" => "음성 암호화 협상 반복 · 관리자 확인 후 재생을 눌러 주세요",
        "voice_protocol" or "voice_permission" => "음성 연결 설정 또는 권한 확인 후 재생을 눌러 주세요",
        _ => "음성 연결 복구 중단 · 잠시 후 재생을 눌러 주세요"
    };
}
