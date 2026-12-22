using System.Diagnostics;
using System.Runtime.InteropServices;
using Discord.Audio;
using Discord.Audio.Streams;
using Discord.LibDave;
using Xunit.Abstractions;

namespace DiscordBot.Tests;

internal sealed class Sink : AudioOutStream
{
    internal int Packets { get; private set; }
    internal long Bytes { get; private set; }
    private ushort M_Sequence;
    private uint M_Timestamp;

    public override void WriteHeader(ushort _seq, uint _timestamp, bool _missed)
    {
        if (_missed || Packets > 0 && (_seq != unchecked((ushort)(M_Sequence + 1)) || _timestamp != unchecked(M_Timestamp + 960)))
        {
            throw new InvalidDataException();
        }
        M_Sequence = _seq;
        M_Timestamp = _timestamp;
    }

    public override Task WriteAsync(byte[] _buffer, int _offset, int _count, CancellationToken _token)
    {
        if (_count is <= 0 or >= 3840 || _offset + _count > _buffer.Length)
        {
            throw new InvalidDataException();
        }
        Packets++;
        Bytes += _count;
        return Task.CompletedTask;
    }
}

public sealed class AudioTests(ITestOutputHelper _output)
{
    [Fact]
    public async Task OfflineEncodingAsync()
    {
        using var f = new Fixture();
        InteropTests.Run(f.FileName, "pcm");
        byte[] Load(string _name) => File.ReadAllBytes(Path.Combine(f.Root.FullName, _name + ".pcm"));
        var speech = MemoryMarshal.Cast<byte, short>(Load("speech")).ToArray();
        byte[] song = Load("song");
        byte[] expected = Load("reference");
        var mix = new MusicMix();
        NativeLibrary.SetDllImportResolver(typeof(Dave).Assembly, (_name, _, _) =>
            _name.Contains("dave", StringComparison.OrdinalIgnoreCase)
                ? NativeLibrary.Load(Environment.GetEnvironmentVariable("BOT_DAVE") ?? throw new InvalidOperationException()) : IntPtr.Zero);
        NativeLibrary.SetDllImportResolver(typeof(OpusEncodeStream).Assembly, (_name, _, _) =>
            _name.Contains("opus", StringComparison.OrdinalIgnoreCase)
                ? NativeLibrary.Load(Environment.GetEnvironmentVariable("BOT_OPUS") ?? throw new InvalidOperationException()) : IntPtr.Zero);
        Assert.True(Dave.MaxSupportedProtocolVersion >= 1);
        using var capture = new Sink();
        using var encoder = new OpusEncodeStream(capture, 96000, AudioApplication.Music, 0);
        using var process = Process.GetCurrentProcess();
        bool fast = Environment.GetEnvironmentVariable("BOT_MUSIC_FAST") == "1";
        var engine = new DiscordBot.Worker.MusicMix();
        int frames = fast ? 180000 : Environment.GetEnvironmentVariable("BOT_SOAK") == "1" ? 9000 : 200;
        double[] times = new double[frames];
        byte[] buffer = new byte[3840];
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < frames; i++)
        {
            if (!fast && frames > 200)
            {
                double delay = i * 20 - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (delay > 1)
                {
                    await Task.Delay((int)delay);
                }
            }
            if (i % 100 == 0)
            {
                using var encryptor = Dave.CreateEncryptor();
                using var decryptor = Dave.CreateDecryptor();
            }
            if (i % 1500 == 0)
            {
                process.Refresh();
                _output.WriteLine($"frame {i} rss {process.WorkingSet64} handles {process.HandleCount}");
            }
            long before = Stopwatch.GetTimestamp();
            int offset = i % 100 * 3840;
            Array.Copy(song, offset, buffer, 0, buffer.Length);
            if (i % 100 == 15)
            {
                if (fast) { Assert.True(engine.Offer(MemoryMarshal.AsBytes(speech.AsSpan()).ToArray())); } else { Assert.True(mix.Offer(speech)); }
            }
            if (fast) { engine.Mix(buffer, .6); } else { mix.Mix(MemoryMarshal.Cast<byte, short>(buffer.AsSpan())); }
            if (!buffer.AsSpan().SequenceEqual(expected.AsSpan(offset, buffer.Length)))
            {
                throw new InvalidDataException("PCM");
            }
            await encoder.WriteAsync(buffer, 0, 3840, CancellationToken.None);
            times[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        }
        Assert.Equal(frames, capture.Packets);
        Array.Sort(times);
        process.Refresh();
        _output.WriteLine($"DAVE {Dave.MaxSupportedProtocolVersion} {capture.Packets} packets {capture.Bytes} bytes, rss {process.WorkingSet64} handles {process.HandleCount}");
        _output.WriteLine($"ms p50 {times[frames / 2]:F3} p99 {times[frames * 99 / 100]:F3} max {times[^1]:F3} over20 {times.Count(_t => _t > 20)}");
    }
}
