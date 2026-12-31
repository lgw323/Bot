using SkiaSharp;

namespace DiscordBot.Tests;

// Windows editing source. Set BOT_CONSOLE_ART to ChannelArt to regenerate the embedded PNGs.
public sealed class ConsoleArtTests
{
    [Fact]
    public void EquipmentBanners()
    {
        using var art = new CardArt();
        using var bitmap = new SKBitmap(920, 270, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var c = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = true };
        var output = Environment.GetEnvironmentVariable("BOT_CONSOLE_ART");
        var alerts = Environment.GetEnvironmentVariable("BOT_ALERT_ART");
        void PathFill(string _path, string _color)
        {
            using var path = SKPath.ParseSvgPathData(_path);
            paint.Color = SKColor.Parse(_color);
            c.DrawPath(path, paint);
        }
        void Text(string _text, int _x, int _y, int _size, string _color, bool _bold = true)
        {
            using var font = new SKFont(_bold ? art.Bold : art.Text, _size);
            paint.Color = SKColor.Parse(_color);
            Assert.True(font.MeasureText(_text) < 470);
            c.DrawText(_text, _x, _y, SKTextAlign.Left, font, paint);
        }
        void Draw(string _key, string _label, string _state, string _caption, string _accent = "ff9148")
        {
            const string C_Dark = "15171a", C_Top = "464a50", C_Edge = "787e87", C_Side = "2b2f34", C_Black = "0e1114";
            c.Clear(SKColor.Parse(C_Dark));
            paint.Color = SKColor.Parse(_accent).WithAlpha(42);
            for (int y = 6; y < 270; y += 22)
            {
                for (int x = 456; x < 920; x += 22) { c.DrawCircle(x, y, 1.7f, paint); }
            }
            PathFill("M474 222L629 144L496 77V75L634 144L474 225ZM812 149L919 96V99L812 152ZM744 224L806 255L920 198V201L806 258L744 227Z", "915533");
            for (int i = 0; i < 3; i++)
            {
                PathFill($"M{38 + i * 14} 58l9 -22h7l-9 22Z", _accent);
            }
            Text(_label, 94, 58, 27, _accent);
            Text(_state, 36, 145, 61, "f5f5f5");
            Text(_caption, 38, 206, 31, "c3c7ce", false);
            // Isometric enclosure, recessed base and strip lighting.
            PathFill("M572 120L701 55L856 132V198L726 263L572 186Z", C_Edge);
            PathFill("M574 123L726 199V260L574 184Z", C_Side);
            PathFill("M727 199L854 135V196L727 260Z", C_Top);
            PathFill("M574 139L726 215L854 151V156L726 220L574 144Z", _accent);
            for (int i = 0; i < 8; i++) { PathFill($"M{744 + i * 13} {220 - i * 6}l6 -3v19l-6 3Z", C_Dark); }
            PathFill("M583 156l125 62v22l-125 -62Z", C_Black);
            for (int i = 0; i < 3; i++)
            {
                paint.Color = SKColor.Parse(i == 0 ? "f6f6f6" : _accent);
                c.DrawCircle(595 + 13 * i, 173 + i * 6.5f, 3.8f, paint);
            }
            if (_key.StartsWith("alert-", StringComparison.Ordinal) || _label is "INCIDENT" or "OPERATION")
            {
                // A raised instrument on the same vented console as the other operations panels.
                PathFill("M577 120L701 58L852 133L726 196Z", C_Top);
                PathFill("M592 120L701 65L837 133L726 188Z", C_Black);
                void Oval(float _x, float _y, float _r, string _color)
                {
                    paint.Color = SKColor.Parse(_color);
                    c.DrawOval(_x, _y, _r, _r * 0.52f, paint);
                }
                Oval(714, 126, 111, C_Edge);
                Oval(714, 123, 110, C_Side);
                Oval(714, 115, 110, _accent);
                Oval(714, 112, 110, C_Side);
                Oval(714, 104, 110, C_Edge);
                Oval(714, 104, 106, C_Top);
                Oval(714, 104, 96, C_Black);
                if (_key is "alert-bank" or "alert-arriving" or "alert-grant")
                {
                    for (int i = 0; i < 3; ++i)
                    {
                        c.Save();
                        c.Translate(0, -i * 28);
                        PathFill("M639 98l70 -35l81 40v23l-70 35l-81 -40Z", C_Edge);
                        PathFill("M641 101l78 39v18l-78 -39Z", C_Side);
                        PathFill("M721 140l67 -34v19l-67 33Z", C_Top);
                        PathFill("M644 98l65 -32l75 37l-64 33Z", C_Top);
                        PathFill("M650 110l39 20v5l-39 -20ZM733 140l44 -22v5l-44 22Z", _accent);
                        if (i == 2)
                        {
                            PathFill("M668 98l41 -21l51 26l-40 21Z", C_Black);
                            PathFill(_key == "alert-grant" ? "M691 100l7 -4l13 6l22 -11l8 4l-30 15Z" :
                                "M692 96l12 -6l15 7l8 -4l3 13l-27 -2l6 -3Z", _accent);
                        }
                        c.Restore();
                    }
                }
                else if (_key is "alert-boost" or "alert-benefit")
                {
                    for (int i = 0; i < 3; i++)
                    {
                        int x = 668 + i * 46, y = i == 1 ? 29 : 53;
                        paint.Color = SKColor.Parse(C_Side);
                        c.DrawRect(x - 21, y, 42, 114 - y, paint);
                        Oval(x, 113, 21, C_Side);
                        for (int j = 0; j < 3; j++)
                        {
                            Oval(x, y + 17 + j * 12, 21, _accent);
                            Oval(x, y + 13 + j * 12, 21, C_Side);
                        }
                        Oval(x, y, 21, C_Edge);
                        Oval(x, y, 17, C_Black);
                        Oval(x, y, 11, _accent);
                    }
                    PathFill("M711 73L732 73L717 96H732L694 139L705 108H693Z", "fff1bc");
                }
                else
                {
                    for (int i = 0; i < 36; i++)
                    {
                        float angle = MathF.PI * i / 18;
                        paint.Color = SKColor.Parse(i % 3 == 0 ? _accent : C_Edge);
                        c.DrawCircle(714 + 88 * MathF.Cos(angle), 104 + 45 * MathF.Sin(angle), i % 3 == 0 ? 2.8f : 1.3f, paint);
                    }
                    if (_key is "alert-watch" or "alert-seen" or "alert-pending")
                    {
                        foreach (int r in new[] { 72, 48, 25 })
                        {
                            Oval(714, 104, r, C_Top);
                            Oval(714, 104, r - 2, C_Black);
                        }
                        PathFill("M714 104L719 63L750 67L779 81Z", _accent == "ff9148" ? "703b22" : "225644");
                        PathFill("M714 104L780 79L782 82Z", _accent);
                        foreach (var (x, y) in new[] { (714, 104), (746, 87), (674, 116) })
                        {
                            Oval(x, y, 10, _accent);
                            Oval(x, y, 7, C_Dark);
                            paint.Color = SKColor.Parse(_accent);
                            c.DrawCircle(x, y, 4, paint);
                        }
                    }
                    else
                    {
                        PathFill(_key switch
                        {
                            "incident-ok" or "operation-ok" or "alert-done" or "alert-statement" => "M662 103L676 96L700 108L751 82L766 90L700 124Z",
                            "incident-open" => "M674 90L688 83L714 97L740 83L754 90L728 104L754 118L740 125L714 111L688 125L674 118L700 104Z",
                            "incident-action" => "M704 75H724L720 109H708ZM706 116H722V126H706Z",
                            "incident-wait" or "operation-unchanged" or "alert-closed" => "M671 99H757V109H671Z",
                            "incident-retry" or "alert-change" => "M662 91H733V82L762 96L733 110V101H662ZM766 112H695V104L666 117L695 131V122H766Z",
                            _ => "M709 69H719V102L756 121L748 126L709 107Z"
                        }, _accent);
                        if (_key is "alert-six" or "alert-one")
                        {
                            paint.Color = SKColor.Parse("fff4e6");
                            c.DrawCircle(714, 104, 7, paint);
                            PathFill("M696 31H732V43H696ZM705 43H723V54H705Z", _accent);
                        }
                    }
                }
            }
            else if (_label == "BACKUP")
            {
                PathFill("M574 123V80L701 16L854 92V135L726 199Z", C_Edge);
                PathFill("M578 81L701 19L850 93L726 155Z", C_Top);
                PathFill("M574 83L726 159V199L574 123Z", C_Side);
                PathFill("M727 159L854 95V135L727 199Z", "383c42");
                PathFill("M607 80L701 33L820 93L726 140Z", C_Dark);
                for (int i = 0; i < 3; i++)
                {
                    int x = 614 + i * 39, y = 80 + i * 19;
                    PathFill($"M{x} {y}v-13l86 -43l31 16v12l-86 43Z", C_Edge);
                    PathFill($"M{x} {y - 11}l31 15v11l-31 -15Z", C_Side);
                    PathFill($"M{x + 6} {y - 13}l78 -39l21 11l-78 39Z", C_Top);
                    PathFill($"M{x + 9} {y - 12}l31 -16l15 8l-31 16Z", _accent);
                }
                PathFill("M584 99l126 63v19l-126 -63Z", C_Black);
                PathFill("M595 110l102 51v6l-102 -51Z", _accent);
            }
            else if (_label == "UPDATE")
            {
                PathFill("M577 120L701 58L852 133L726 196Z", C_Top);
                PathFill("M595 120L701 67L834 133L726 187Z", C_Black);
                PathFill("M610 93L706 45L817 100V129L721 177L610 122Z", C_Edge);
                PathFill("M610 96L721 151V177L610 122Z", C_Side);
                PathFill("M722 151L817 103V129L722 177Z", C_Top);
                PathFill("M610 80L706 32L817 87L721 135Z", _accent);
                PathFill("M610 65L706 17L817 72V96L721 144L610 89Z", C_Edge);
                PathFill("M615 65L706 20L812 72L721 117Z", C_Top);
                PathFill("M610 67L721 122V144L610 89Z", C_Side);
                PathFill("M722 122L817 74V96L722 144Z", "383c42");
                PathFill("M663 68L729 54L702 87L695 77L669 90L651 81L678 68Z", _accent);
                for (int i = 0; i < 9; i++) { PathFill($"M{619 + 11 * i} {106 + i * 5}l5 2v12l-5 -2Z", _accent); }
            }
            else
            {
                PathFill("M577 120L701 58L852 133L726 196Z", C_Top);
                PathFill("M646 89L671 14L803 80L778 154Z", C_Edge);
                PathFill("M778 154L803 80L816 87V134Z", C_Side);
                PathFill("M653 86L675 23L795 83L774 145Z", C_Black);
                PathFill("M677 48l14 16l-21 3l2 -6l10 -1l-7 -7Z M695 70l24 12l-2 6l-24 -12Z M734 87l32 16l-2 6l-32 -16Z", _accent);
                for (int i = 0; i < 4; i++)
                {
                    int x = 610 + 21 * i, y = 123 + i * 10;
                    PathFill($"M{x} {y}l34 -17l4 2l-34 17Z", C_Black);
                    PathFill($"M{x + (i % 2 * 14)} {y - (i % 2 * 7)}l12 -6l12 6l-12 6Z", i == 1 ? _accent : "c3c7ce");
                }
                paint.Color = SKColor.Parse(C_Black);
                c.DrawOval(727, 163, 23, 12, paint);
                paint.Color = SKColor.Parse(_accent);
                c.DrawOval(727, 156, 19, 10, paint);
                paint.Color = SKColor.Parse(C_Side);
                c.DrawOval(727, 155, 14, 7, paint);
            }
            using var image = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var target = _label is "INCIDENT" or "OPERATION" ? Environment.GetEnvironmentVariable("BOT_INCIDENT_ART") :
                _key.StartsWith("alert-", StringComparison.Ordinal) ? alerts : output;
            if (target != null) { File.WriteAllBytes(Path.Combine(target, _key + ".png"), image.ToArray()); }
            else
            {
                var banner = Picture.Banner(_key);
                Assert.Same(banner, Picture.Banner(_key));
                using var embedded = SKBitmap.Decode(banner.Bytes);
                Assert.Equal((920, 270), (embedded.Width, embedded.Height));
            }
        }
        Draw("alert-watch", "CODEX RESET", "리셋 사전 예고", "예고 기한 · 조기 초기화 가능");
        Draw("alert-six", "CODEX RESET", "6시간 전 알림", "리셋 기한 · 사용량 확인");
        Draw("alert-one", "CODEX RESET", "1시간 전 알림", "리셋 임박 · 마지막 알림", "ff6359");
        Draw("alert-change", "CODEX RESET", "예고 기한 변경", "기존 기한 · 새 기한");
        Draw("alert-closed", "CODEX RESET", "리셋 예고 종료", "남은 예약 취소", "a3abb6");
        Draw("alert-pending", "CODEX RESET", "리셋 진행 소식", "외부 확인 대기");
        Draw("alert-seen", "CODEX RESET", "외부 계정 관측", "개인 적용 여부 확인 필요", "63e1b2");
        Draw("alert-statement", "CODEX RESET", "리셋 완료 발언", "외부 관측 미확인", "63e1b2");
        Draw("alert-done", "CODEX RESET", "리셋 확인", "개인 적용 여부 확인 필요", "63e1b2");
        Draw("alert-bank", "BANKED RESET", "저장형 예고", "보관 가능한 리셋", "ffc65c");
        Draw("alert-arriving", "BANKED RESET", "순차 지급 중", "저장형 리셋 · 적용 대기", "ffc65c");
        Draw("alert-grant", "BANKED RESET", "사용 가능 소식", "저장형 리셋 · 계정별 확인", "ffc65c");
        Draw("alert-boost", "CODEX", "사용량 확대", "한도 · 적용 대상", "ff9148");
        Draw("alert-benefit", "CODEX", "추가 혜택", "지급 내용 · 적용 대상", "ffc65c");
        Draw("incident-open", "INCIDENT", "장애 발생", "기능 영향 · 처리 상태", "ef6059");
        Draw("incident-retry", "INCIDENT", "복구 진행", "자동 처리 · 정상화 확인 전", "619cff");
        Draw("incident-action", "INCIDENT", "확인 필요", "영향 범위 · 권장 조치", "ff9852");
        Draw("incident-ok", "INCIDENT", "복구 확인", "정상화 시각 · 검증 결과", "68e2b9");
        Draw("incident-wait", "INCIDENT", "사건 기록", "최근 관측 · 처리 이력", "a3abb6");
        Draw("operation-ok", "OPERATION", "작업 완료", "완료 시각 · 검증 결과", "68e2b9");
        Draw("operation-unchanged", "OPERATION", "변경 없음", "배포본 · 후보 비교", "a3abb6");
        Draw("vault", "BACKUP", "복원 검증 완료", "원격 게시 · 복원 지점");
        Draw("vault-check", "BACKUP", "백업 확인", "예약 · 실행 및 검증", "ffc16a");
        Draw("vault-fault", "BACKUP", "백업 실패", "실패 단계 · 재시도", "ff7764");
        Draw("module", "UPDATE", "운영 릴리스", "현재판 · 복귀판 대조");
        Draw("module-check", "UPDATE", "배포 확인", "보호 조건 · 전환 기록", "ffc16a");
        Draw("console", "REQUEST", "정상 대기", "접수된 요청 없음");
        Draw("console-busy", "REQUEST", "요청 접수", "조건 검사 · 처리 상태");
        Draw("console-check", "REQUEST", "요청 확인", "요청함 · 보호 조건", "ffc16a");
        Draw("console-fault", "REQUEST", "처리 실패", "요청함 · 최근 결과", "ff7764");
    }
}
