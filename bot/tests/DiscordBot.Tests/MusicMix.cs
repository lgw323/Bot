namespace DiscordBot.Tests;

// 4차 PCM 검증기. 재생 시도마다 별도 인스턴스를 사용한다.
internal sealed class MusicMix
{
    public const int C_Frame = 1920;
    private const int C_Step = 480;
    private short[] M_Voice = [];
    private int M_Offset, M_Hold, M_Attack;
    private double M_Gain = 1, M_SpeechGain;
    public double Volume { get; set; } = .6;
    public bool Busy => M_Voice.Length > 0;

    public bool Offer(short[] _pcm)
    {
        if (Busy || _pcm.Length is 0 or > 1048576 || _pcm.Length % 2 != 0)
        {
            return false;
        }

        M_Voice = _pcm;
        M_SpeechGain = Math.Min(2, 22000d / Peak(_pcm));
        M_Offset = 0;
        M_Attack = 0;
        return true;
    }

    private static int Peak(ReadOnlySpan<short> _pcm)
    {
        int max = 1;
        foreach (short sample in _pcm)
        {
            max = Math.Max(max, Math.Abs((int)sample));
        }

        return max;
    }

    public void Mix(Span<short> _frame)
    {
        double volume = Math.Clamp(Volume, 0, 2);
        for (int i = 0; i < _frame.Length; i += C_Step)
        {
            var music = _frame.Slice(i, Math.Min(C_Step, _frame.Length - i));
            ReadOnlySpan<short> voice = default;
            if (Busy && M_Gain > .25)
            {
                M_Gain = Math.Max(.25, Math.Round(M_Gain - .015, 6));
                M_Attack++;
                if (M_Attack == 50)
                {
                    M_Gain = .25;
                }
            }
            else if (Busy)
            {
                voice = M_Voice.AsSpan(M_Offset, Math.Min(music.Length, M_Voice.Length - M_Offset));
                M_Offset += voice.Length;
                if (M_Offset == M_Voice.Length) { M_Voice = []; M_Hold = 20; }
            }
            else if (M_Hold > 0)
            {
                M_Hold--;
            }
            else
            {
                M_Gain = Math.Min(1, M_Gain + .75 / 80);
            }

            double gain = volume * M_Gain;
            if (!voice.IsEmpty && volume > 0)
            {
                gain = Math.Min(gain, (32760 - Math.Ceiling(Peak(voice) * M_SpeechGain)) / Peak(music));
            }

            for (int j = 0; j < music.Length; j++)
            {
                double value = Math.Floor(music[j] * gain);
                if (j < voice.Length && volume > 0)
                {
                    value += Math.Floor(voice[j] * M_SpeechGain);
                }

                music[j] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            }
        }
    }
}
