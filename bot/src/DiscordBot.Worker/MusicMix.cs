using System.Runtime.InteropServices;

namespace DiscordBot.Worker;

// Single reader. Speech is queued in playback order and begins only after the attack.
internal sealed class MusicMix
{
    internal const int C_Frame = 3840;
    private const int C_Step = 480;
    private readonly Queue<(short[] Samples, double Gain)> M_Queue = new();
    private int M_Offset;
    private int M_Hold;
    private double M_Gain = 1;
    internal double Gain => M_Gain;
    internal bool HasSpeech => M_Queue.Count != 0;
    internal bool Offer(byte[] _pcm)
    {
        if (_pcm.Length is 0 or > 2097152 || _pcm.Length % 4 != 0 || M_Queue.Count >= 4) { return false; }
        var samples = MemoryMarshal.Cast<byte, short>(_pcm).ToArray();
        M_Queue.Enqueue((samples, Math.Min(2, 22000d / Peak(samples))));
        return true;
    }

    private static int Peak(ReadOnlySpan<short> _samples)
    {
        int peak = 1;
        foreach (short sample in _samples) { peak = Math.Max(peak, Math.Abs((int)sample)); }
        return peak;
    }

    internal void Mix(Span<byte> _frame, double _volume)
    {
        if (_frame.Length != C_Frame || !double.IsFinite(_volume)) { throw new ArgumentException(); }
        double volume = Math.Clamp(_volume, 0, 2);
        var samples = MemoryMarshal.Cast<byte, short>(_frame);
        for (int i = 0; i < samples.Length; i += C_Step)
        {
            var music = samples.Slice(i, C_Step);
            ReadOnlySpan<short> speech = default;
            double voiceGain = 0;
            if (M_Queue.TryPeek(out var next))
            {
                if (M_Gain > .25) { M_Gain = Math.Max(.25, Math.Round(M_Gain - .015, 6)); }
                else
                {
                    speech = next.Samples.AsSpan(M_Offset, Math.Min(C_Step, next.Samples.Length - M_Offset));
                    voiceGain = next.Gain;
                    M_Offset += speech.Length;
                    if (M_Offset == next.Samples.Length) { M_Queue.Dequeue(); M_Offset = 0; M_Hold = 20; }
                }
            }
            else if (M_Hold > 0) { M_Hold--; }
            else { M_Gain = Math.Min(1, M_Gain + .75 / 80); }
            if (volume == 0) { music.Clear(); continue; }
            double gain = volume * M_Gain;
            if (!speech.IsEmpty)
            {
                int peak = 0;
                foreach (var x in speech) { peak = Math.Max(peak, Math.Abs((int)Math.Floor(x * voiceGain))); }
                gain = Math.Min(gain, (32760d - peak) / Peak(music));
            }
            for (int j = 0; j < C_Step; j++)
            {
                int voice = j < speech.Length ? (int)Math.Floor(speech[j] * voiceGain) : 0;
                music[j] = (short)Math.Clamp((int)Math.Floor(music[j] * gain) + voice, short.MinValue, short.MaxValue);
            }
        }
    }
}
