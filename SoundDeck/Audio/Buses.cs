using NAudio.Wave;

namespace SoundDeck.Audio;

/// <summary>Every internal stream uses one format: 48 kHz stereo float.</summary>
public static class Fmt
{
    public const int Rate = 48000;
    public const int Channels = 2;
    public static readonly WaveFormat Wave = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels);
    public static int Ms(int ms) => Rate * Channels * ms / 1000;
}

/// <summary>
/// Joins a capture device to a playback device. The two run on separate clocks, so this holds a
/// small cushion, re-fills it after running dry, and skips ahead when the delay grows too long.
/// </summary>
public sealed class RingInput : ISampleProvider
{
    private readonly float[] _buf = new float[Fmt.Ms(1000)];
    private readonly object _lock = new();
    private readonly int _target = Fmt.Ms(10);
    private readonly int _slack = Fmt.Ms(30);
    private int _read, _count;
    private bool _primed;

    /// <summary>Times the sound had a gap or a skip in it.</summary>
    public int Glitches { get; private set; }

    public WaveFormat WaveFormat => Fmt.Wave;

    public void Write(ReadOnlySpan<float> data)
    {
        lock (_lock)
        {
            if (data.Length > _buf.Length) data = data[^_buf.Length..];
            int over = _count + data.Length - _buf.Length;
            if (over > 0) Skip(over);
            int w = (_read + _count) % _buf.Length;
            int first = Math.Min(data.Length, _buf.Length - w);
            data[..first].CopyTo(_buf.AsSpan(w));
            data[first..].CopyTo(_buf);
            _count += data.Length;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var dest = buffer.AsSpan(offset, count);
        lock (_lock)
        {
            int cushion = Math.Max(_target, count);
            if (!_primed && _count < cushion) { dest.Clear(); return count; }
            _primed = true;
            if (_count > cushion + _slack) { Skip(_count - cushion); Glitches++; }

            int n = Math.Min(count, _count);
            int first = Math.Min(n, _buf.Length - _read);
            _buf.AsSpan(_read, first).CopyTo(dest);
            _buf.AsSpan(0, n - first).CopyTo(dest[first..]);
            Skip(n);
            if (n < count) { dest[n..].Clear(); _primed = false; Glitches++; }
        }
        return count;
    }

    private void Skip(int n)
    {
        n = Math.Min(n, _count);
        _read = (_read + n) % _buf.Length;
        _count -= n;
    }
}

public sealed class MixSource(ISampleProvider provider, Func<float> gain)
{
    internal readonly ISampleProvider Provider = provider;
    internal readonly Func<float> Gain = gain;
    internal float LastGain = gain();
}

/// <summary>Sums its sources and limits the result. Never ends, so the output device keeps running.</summary>
public sealed class MixBus : ISampleProvider
{
    private const float Ceiling = 0.97f;
    private static readonly float Release = 1f - MathF.Exp(-1f / (0.1f * Fmt.Rate));
    private readonly object _lock = new();
    private MixSource[] _sources = [];
    private float[] _temp = [];
    private float _limit = 1f;
    private float _peak;

    public WaveFormat WaveFormat => Fmt.Wave;

    public void Add(MixSource s) { lock (_lock) _sources = [.. _sources, s]; }
    public void Remove(MixSource s) { lock (_lock) _sources = _sources.Where(x => x != s).ToArray(); }

    /// <summary>Highest level since the last call.</summary>
    public float TakePeak() => Interlocked.Exchange(ref _peak, 0f);

    public int Read(float[] buffer, int offset, int count)
    {
        MixSource[] sources;
        lock (_lock) sources = _sources;
        if (_temp.Length < count) _temp = new float[count];
        var output = buffer.AsSpan(offset, count);
        output.Clear();

        foreach (var s in sources)
        {
            int n = s.Provider.Read(_temp, 0, count);
            // Glide to the new volume across the buffer; a sudden jump is heard as a click.
            float from = s.LastGain, to = s.Gain(), step = (to - from) / count;
            for (int i = 0; i < n; i++) output[i] += _temp[i] * (from + step * i);
            s.LastGain = to;
        }

        float peak = 0;
        for (int i = 0; i + 1 < count; i += 2)
        {
            float a = Math.Max(Math.Abs(output[i]), Math.Abs(output[i + 1]));
            float wanted = a > Ceiling ? Ceiling / a : 1f;
            _limit = wanted < _limit ? wanted : _limit + (wanted - _limit) * Release;
            output[i] *= _limit;
            output[i + 1] *= _limit;
            peak = Math.Max(peak, a * _limit);
        }
        if (peak > _peak) _peak = peak;
        return count;
    }
}
