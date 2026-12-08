using NAudio.Wave;

namespace DIPlayer.Audio;

/// <summary>
/// Progressive integrated-loudness estimate in the spirit of ITU-R BS.1770: K-weighting,
/// 400 ms blocks (100 ms hop), absolute (-70 LUFS) and relative (-10 LU) gates.
/// One thread writes at a time; any thread may read the published values.
/// </summary>
public sealed class LoudnessMeter
{
    const double Floor = -70, Ceiling = 10, BinWidth = .25;
    const int BinCount = (int)((Ceiling - Floor) / BinWidth);
    sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        double z1, z2;
        public double Process(double x)
        {
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }
        public void Flush()
        {
            if (Math.Abs(z1) < 1e-20) z1 = 0;
            if (Math.Abs(z2) < 1e-20) z2 = 0;
            if (!double.IsFinite(z1) || !double.IsFinite(z2)) z1 = z2 = 0;
        }
    }
    readonly Biquad[] shelf, highPass;
    readonly int subBlockFrames;
    readonly double channelWeight;
    readonly double[] subBlockEnergy = new double[4];
    readonly int[] binCounts = new int[BinCount];
    readonly double[] binEnergy = new double[BinCount];
    double accumulator, integrated = double.NaN, measuredSeconds;
    int channel, framesInSubBlock;
    long subBlocks;

    public int SampleRate { get; }
    public int Channels { get; }
    /// <summary>Gated integrated loudness so far, or NaN before the first audible 400 ms block.</summary>
    public double IntegratedLufs => Volatile.Read(ref integrated);
    public double MeasuredSeconds => Volatile.Read(ref measuredSeconds);

    public LoudnessMeter(int sampleRate, int channels)
    {
        SampleRate = Math.Max(8000, sampleRate);
        Channels = Math.Max(1, channels);
        // Mono streams are heard on both speakers; count them as dual mono.
        channelWeight = Channels == 1 ? 2 : 1;
        subBlockFrames = Math.Max(1, SampleRate / 10);
        shelf = new Biquad[Channels];
        highPass = new Biquad[Channels];
        // K-weighting coefficients for any sample rate (same derivation as libebur128).
        double f0 = 1681.974450955533, gain = 3.999843853973347, q = .7071752369554196;
        double k = Math.Tan(Math.PI * Math.Min(f0, SampleRate * .45) / SampleRate);
        double vh = Math.Pow(10, gain / 20), vb = Math.Pow(vh, .4996667741545416);
        double a0 = 1 + k / q + k * k;
        double sb0 = (vh + vb * k / q + k * k) / a0, sb1 = 2 * (k * k - vh) / a0, sb2 = (vh - vb * k / q + k * k) / a0;
        double sa1 = 2 * (k * k - 1) / a0, sa2 = (1 - k / q + k * k) / a0;
        f0 = 38.13547087602444; q = .5003270373238773;
        k = Math.Tan(Math.PI * f0 / SampleRate);
        a0 = 1 + k / q + k * k;
        double ha1 = 2 * (k * k - 1) / a0, ha2 = (1 - k / q + k * k) / a0;
        for (int c = 0; c < Channels; c++)
        {
            shelf[c] = new Biquad(sb0, sb1, sb2, sa1, sa2);
            highPass[c] = new Biquad(1, -2, 1, ha1, ha2);
        }
    }

    public void Add(float[] buffer, int offset, int count)
    {
        for (int i = offset; i < offset + count; i++) AddSample(buffer[i]);
    }

    /// <summary>Analyse interleaved 16-bit little-endian PCM.</summary>
    public void AddPcm16(byte[] data, int offset, int count)
    {
        int end = offset + (count & ~1);
        for (int i = offset; i < end; i += 2) AddSample((short)(data[i] | data[i + 1] << 8) / 32768.0);
    }

    void AddSample(double sample)
    {
        if (!double.IsFinite(sample)) sample = 0;
        double y = highPass[channel].Process(shelf[channel].Process(sample));
        accumulator += y * y;
        if (++channel < Channels) return;
        channel = 0;
        if (++framesInSubBlock >= subBlockFrames) CloseSubBlock();
    }

    void CloseSubBlock()
    {
        subBlockEnergy[(int)(subBlocks % 4)] = accumulator * channelWeight / framesInSubBlock;
        accumulator = 0; framesInSubBlock = 0; subBlocks++;
        Volatile.Write(ref measuredSeconds, subBlocks * subBlockFrames / (double)SampleRate);
        for (int c = 0; c < Channels; c++) { shelf[c].Flush(); highPass[c].Flush(); }
        if (subBlocks < 4) return;
        double energy = (subBlockEnergy[0] + subBlockEnergy[1] + subBlockEnergy[2] + subBlockEnergy[3]) / 4;
        if (!(energy > 0) || !double.IsFinite(energy)) return;
        double loudness = -.691 + 10 * Math.Log10(energy);
        if (loudness < Floor) return;
        int bin = Math.Clamp((int)((loudness - Floor) / BinWidth), 0, BinCount - 1);
        binCounts[bin]++; binEnergy[bin] += energy;
        Publish();
    }

    void Publish()
    {
        long count = 0; double sum = 0;
        for (int i = 0; i < BinCount; i++) { count += binCounts[i]; sum += binEnergy[i]; }
        if (count == 0) return;
        double relativeGate = -.691 + 10 * Math.Log10(sum / count) - 10;
        int first = Math.Clamp((int)Math.Floor((relativeGate - Floor) / BinWidth), 0, BinCount - 1);
        count = 0; sum = 0;
        for (int i = first; i < BinCount; i++) { count += binCounts[i]; sum += binEnergy[i]; }
        if (count == 0 || !(sum > 0)) return;
        Volatile.Write(ref integrated, -.691 + 10 * Math.Log10(sum / count));
    }
}

/// <summary>
/// Smooth gain towards a -14 LUFS target (clamped to -12..+6 dB) from a progressive loudness
/// estimate, followed by a soft-knee peak limiter so boosted audio never clips.
/// Disabled and settled, it is a bit-for-bit bypass.
/// </summary>
public sealed class LoudnessNormalizer : ISampleProvider
{
    public const double TargetLufs = -14, MinGainDb = -12, MaxGainDb = 6;
    const double KneeStart = .8, Ceiling = .98, SettleSeconds = 3, FastSeconds = .5, SlowSeconds = 6, ReleaseSeconds = .25;
    const int ChunkFrames = 256;
    readonly ISampleProvider source;
    readonly LoudnessMeter meter;
    readonly bool feedMeter;
    readonly int channels, rate;
    readonly double release;
    volatile bool enabled;
    bool wasEnabled;
    double gainDb, publishedGainDb, envelope;
    long settleFrames;

    public WaveFormat WaveFormat => source.WaveFormat;
    public bool Enabled { get => enabled; set => enabled = value; }
    /// <summary>Current applied gain, readable from any thread.</summary>
    public double GainDb => Volatile.Read(ref publishedGainDb);
    public LoudnessMeter Meter => meter;

    /// <param name="meter">Shared meter fed elsewhere (for example ahead of playback by the decoder); null to measure here.</param>
    /// <param name="feedMeter">True when this provider must feed the meter with its (pre-gain) input.</param>
    public LoudnessNormalizer(ISampleProvider source, LoudnessMeter? meter = null, bool feedMeter = true, double initialGainDb = 0, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        channels = Math.Max(1, source.WaveFormat.Channels);
        rate = Math.Max(8000, source.WaveFormat.SampleRate);
        this.meter = meter ?? new LoudnessMeter(rate, channels);
        this.feedMeter = meter == null || feedMeter;
        release = Math.Exp(-1 / (rate * ReleaseSeconds));
        this.enabled = wasEnabled = enabled;
        gainDb = enabled && double.IsFinite(initialGainDb) ? Math.Clamp(initialGainDb, MinGainDb, MaxGainDb) : 0;
        publishedGainDb = gainDb;
        settleFrames = (long)(rate * SettleSeconds);
    }

    static double Linear(double db) => Math.Pow(10, db / 20);

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        if (read <= 0) return read;
        if (feedMeter) meter.Add(buffer, offset, read);
        bool on = enabled;
        if (on && !wasEnabled) settleFrames = (long)(rate * SettleSeconds);
        wasEnabled = on;
        if (!on && gainDb == 0)
        {
            envelope = 0;
            return read;
        }
        double target = 0;
        if (on)
        {
            double lufs = meter.IntegratedLufs;
            // Hold the current gain until something audible has been measured.
            target = double.IsFinite(lufs) ? Math.Clamp(TargetLufs - lufs, MinGainDb, MaxGainDb) : gainDb;
        }
        int frames = read / channels, index = offset;
        for (int done = 0; done < frames;)
        {
            int chunk = Math.Min(ChunkFrames, frames - done);
            double tau = !on ? .25 : settleFrames > 0 ? FastSeconds : SlowSeconds;
            double from = Linear(gainDb);
            gainDb += (target - gainDb) * (1 - Math.Exp(-chunk / (rate * tau)));
            if (Math.Abs(target - gainDb) < .005) gainDb = target;
            double to = Linear(gainDb);
            settleFrames = Math.Max(0, settleFrames - chunk);
            for (int f = 0; f < chunk; f++, index += channels)
            {
                double gain = from + (to - from) * (f + 1) / chunk, peak = 0;
                for (int c = 0; c < channels; c++)
                {
                    float sample = buffer[index + c];
                    double value = float.IsFinite(sample) ? sample * gain : 0;
                    buffer[index + c] = (float)value;
                    peak = Math.Max(peak, Math.Abs(value));
                }
                envelope = Math.Max(peak, envelope * release);
                if (envelope <= KneeStart) continue;
                // Soft knee: the output level approaches Ceiling asymptotically and never exceeds it.
                double room = Ceiling - KneeStart;
                double limited = (KneeStart + room * Math.Tanh((envelope - KneeStart) / room)) / envelope;
                for (int c = 0; c < channels; c++) buffer[index + c] = (float)(buffer[index + c] * limited);
            }
            done += chunk;
        }
        // A trailing partial frame (never produced by NAudio's PCM converters) just gets the gain, hard-limited.
        double last = Linear(gainDb);
        for (; index < offset + read; index++)
            buffer[index] = float.IsFinite(buffer[index]) ? (float)Math.Clamp(buffer[index] * last, -Ceiling, Ceiling) : 0;
        Volatile.Write(ref publishedGainDb, gainDb);
        return read;
    }
}
