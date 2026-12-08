using NAudio.Wave;

namespace DIPlayer.Audio;

/// <summary>
/// Equal-power fade envelope (sin in, cos out). Fade-out requests may come from any thread;
/// the envelope itself only advances on the audio thread. After a completed fade-out it outputs silence.
/// </summary>
public sealed class FadeSampleProvider : ISampleProvider
{
    enum Mode { Steady, In, Out, Silent }
    readonly ISampleProvider source;
    readonly int channels, rate;
    long pendingFadeOut = -1;
    Mode mode;
    long position, length;
    double gain = 1, startGain = 1;
    int channel;
    volatile bool finished;

    public WaveFormat WaveFormat => source.WaveFormat;
    /// <summary>True once a requested fade-out has reached silence.</summary>
    public bool Finished => finished;

    public FadeSampleProvider(ISampleProvider source, double fadeInSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        channels = Math.Max(1, source.WaveFormat.Channels);
        rate = Math.Max(1, source.WaveFormat.SampleRate);
        if (double.IsFinite(fadeInSeconds) && fadeInSeconds > 0)
        {
            mode = Mode.In; gain = 0; position = 0;
            length = Math.Max(1, (long)(fadeInSeconds * rate));
        }
    }

    /// <summary>Fade from the current level to silence over <paramref name="seconds"/>.</summary>
    public void FadeOut(double seconds) =>
        Interlocked.Exchange(ref pendingFadeOut, Math.Max(1, (long)((double.IsFinite(seconds) ? Math.Max(0, seconds) : 0) * rate)));

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        long request = Interlocked.Exchange(ref pendingFadeOut, -1);
        if (request > 0 && mode != Mode.Silent)
        {
            startGain = gain; position = 0; length = request; mode = Mode.Out;
        }
        if (mode == Mode.Steady || mode == Mode.Silent)
        {
            if (mode == Mode.Silent) Array.Clear(buffer, offset, Math.Max(0, read));
            channel = (channel + Math.Max(0, read)) % channels;
            return read;
        }
        for (int i = offset; i < offset + read; i++)
        {
            if (channel == 0)
            {
                if (mode == Mode.In)
                {
                    position++;
                    if (position >= length) { gain = 1; mode = Mode.Steady; }
                    else gain = Math.Sin(.5 * Math.PI * position / length);
                }
                else if (mode == Mode.Out)
                {
                    position++;
                    if (position >= length) { gain = 0; mode = Mode.Silent; finished = true; }
                    else gain = startGain * Math.Cos(.5 * Math.PI * position / length);
                }
            }
            float sample = buffer[i];
            buffer[i] = float.IsFinite(sample) ? (float)(sample * gain) : 0;
            channel = (channel + 1) % channels;
        }
        return read;
    }
}
