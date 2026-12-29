using System.Net.Sockets;
using System.Net.WebSockets;
using Discord.Net;
using Discord.WebSocket;

namespace DiscordBot.Worker;

internal static class GatewayDiagnosis
{
    internal static string? Code(Exception _error)
    {
        // Discord.Net은 실제 종료 코드나 소켓 오류를 WebSocketException으로 감싼다.
        string? fallback = null;
        for (Exception? current = _error; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case GatewayReconnectException reconnect:
                    // 고정 SDK 3.20.2에서 두 경로의 구별값은 이 두 상수뿐이다. 원문은 전송하지 않는다.
                    return reconnect.Message switch
                    {
                        "Server requested a reconnect" => "gateway_reconnect_requested",
                        "Server missed last heartbeat" => "gateway_heartbeat_missed",
                        _ => "gateway_reconnect"
                    };
                case WebSocketClosedException { CloseCode: >= 1000 and <= 4999 } closed:
                    return $"gateway_close_{closed.CloseCode}";
                case SocketException socket when Enum.IsDefined(socket.SocketErrorCode):
                    return $"gateway_socket_{socket.SocketErrorCode}";
                case WebSocketException ws when Enum.IsDefined(ws.WebSocketErrorCode):
                    fallback = $"gateway_ws_{ws.WebSocketErrorCode}";
                    break;
            }
        }
        return fallback;
    }

    internal static string? Reason(string _code)
    {
        if (!_code.StartsWith("gateway_", StringComparison.Ordinal)) { return null; }
        return _code.Split('_') switch
        {
            ["gateway", "reconnect", "requested"] => "Discord 서버의 재접속 요청 (OP 7)",
            ["gateway", "heartbeat", "missed"] => "하트비트 응답 누락 · 수신 지연 원인 미확인",
            ["gateway", "reconnect"] => "Discord.Net 재접속 · 재접속 사유 미확인",
            ["gateway", "close", var value] when value.Length == 4 && value.All(char.IsAsciiDigit) && value[0] is >= '1' and <= '4' =>
                $"WebSocket 종료 코드 {value} · " + CloseReason(value),
            ["gateway", "socket", var name] when Enum.GetNames<SocketError>().Contains(name) =>
                name == "ConnectionReset" ? "소켓 연결 초기화 (TCP Reset)" : $"소켓 오류 {name}",
            ["gateway", "ws", var name] when Enum.GetNames<WebSocketError>().Contains(name) =>
                name == "ConnectionClosedPrematurely" ? "WebSocket 종료 절차 없이 연결 끊김" : $"WebSocket 오류 {name}",
            _ => null
        };
    }

    private static string CloseReason(string _value) => _value switch
    {
        "1000" => "정상 종료",
        "1001" => "상대측 연결 종료",
        "4001" => "잘못된 작업 코드",
        "4002" => "메시지 해석 실패",
        "4003" => "인증되지 않은 세션",
        "4004" => "인증 실패",
        "4005" => "인증 중복",
        "4007" => "세션 재개 순번 오류",
        "4008" => "요청 속도 제한",
        "4009" => "세션 시간 초과",
        "4010" => "샤드 번호 오류",
        "4011" => "샤딩 필요",
        "4012" => "API 버전 오류",
        "4013" => "잘못된 인텐트",
        "4014" => "허용되지 않은 인텐트",
        _ => "세부 사유 미확인"
    };
}
