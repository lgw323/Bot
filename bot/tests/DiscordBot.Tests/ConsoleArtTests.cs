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
            if (_label == "BACKUP")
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
            if (output != null) { File.WriteAllBytes(Path.Combine(output, _key + ".png"), image.ToArray()); }
            else
            {
                var banner = Picture.Banner(_key);
                Assert.Same(banner, Picture.Banner(_key));
                using var embedded = SKBitmap.Decode(banner.Bytes);
                Assert.Equal((920, 270), (embedded.Width, embedded.Height));
            }
        }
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
