using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundDeck.Audio;

/// <summary>A sound decoded into memory so it starts instantly.</summary>
public sealed class Clip(float[] samples)
{
    public const int MaxMinutes = 5;
    public float[] Samples { get; } = samples;
    public volatile float Volume = 1f;
    public TimeSpan Length => TimeSpan.FromSeconds(Samples.Length / (double)(Fmt.Rate * Fmt.Channels));

    public static Clip Load(string path)
    {
        using var reader = new AudioFileReader(path);
        if (reader.TotalTime.TotalMinutes > MaxMinutes)
            throw new InvalidOperationException($"Sounds can be up to {MaxMinutes} minutes long.");

        ISampleProvider src = reader;
        if (src.WaveFormat.Channels == 1) src = new MonoToStereoSampleProvider(src);
        else if (src.WaveFormat.Channels > 2)
            src = new MultiplexingSampleProvider([src], 2);
        if (src.WaveFormat.SampleRate != Fmt.Rate) src = new WdlResamplingSampleProvider(src, Fmt.Rate);

        var data = new List<float>((int)(reader.TotalTime.TotalSeconds * Fmt.Rate * 2) + 4096);
        var buf = new float[Fmt.Ms(500)];
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0) data.AddRange(buf.AsSpan(0, n));
        if (data.Count == 0) throw new InvalidOperationException("The file has no audio in it.");
        return new Clip(data.ToArray());
    }
}

/// <summary>Plays any number of clips at once. One player per output, as each output has its own clock.</summary>
public sealed class ClipPlayer : ISampleProvider
{
    private sealed class Voice(Clip clip) { public readonly Clip Clip = clip; public int Pos; }
    private readonly List<Voice> _voices = [];

    public WaveFormat WaveFormat => Fmt.Wave;
    public int Playing { get { lock (_voices) return _voices.Count; } }

    public void Play(Clip clip) { lock (_voices) _voices.Add(new Voice(clip)); }
    public void StopAll() { lock (_voices) _voices.Clear(); }

    public int Read(float[] buffer, int offset, int count)
    {
        var output = buffer.AsSpan(offset, count);
        output.Clear();
        lock (_voices)
        {
            foreach (var v in _voices)
            {
                int n = Math.Min(count, v.Clip.Samples.Length - v.Pos);
                float g = v.Clip.Volume;
                for (int i = 0; i < n; i++) output[i] += v.Clip.Samples[v.Pos + i] * g;
                v.Pos += n;
            }
            _voices.RemoveAll(v => v.Pos >= v.Clip.Samples.Length);
        }
        return count;
    }
}
