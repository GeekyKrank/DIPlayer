using System.Diagnostics;
using System.Globalization;
using System.Text;
using DIPlayer.Core;
using NAudio.Wave;

namespace DIPlayer.Audio;

public sealed class HlsPlayer : IDisposable
{
    record Segment(Uri Uri, double Start, double Duration);

    /// <summary>
    /// One decode → DSP → output chain. On a track change the old chain may be detached and kept
    /// alive briefly so it can fade out while the next track starts on a new chain.
    /// </summary>
    sealed class Pipeline(List<Segment> segments, double duration, double origin, LoudnessMeter? loudness)
    {
        public readonly List<Segment> Segments = segments;
        public readonly double Duration = duration;
        public readonly double Origin = origin;
        public readonly CancellationTokenSource Lifetime = new();
        public LoudnessMeter? Loudness = loudness;
        public Task? Worker;
        public volatile WaveOutEvent? Output;
        public volatile BufferedWaveProvider? Pcm;
        public volatile PlaybackMeter? Meter;
        public volatile EqualizerSampleProvider? Equalizer;
        public volatile LoudnessNormalizer? Normalizer;
        public volatile FadeSampleProvider? Fader;
        public double DecodedSeconds;
        /// <summary>No longer the audible "current" track: never raises Ended or Error.</summary>
        public volatile bool Detached;
        /// <summary>Detached at its crossfade point: plays at full level until the next track sounds.</summary>
        public volatile bool Held;
        /// <summary>Audio finished (naturally or by failure).</summary>
        public volatile bool Drained;
        int ended, retired;
        public bool EndRaised => Volatile.Read(ref ended) != 0;
        public bool TryMarkEnded() => Interlocked.Exchange(ref ended, 1) == 0;
        public bool TryRetire() => Interlocked.Exchange(ref retired, 1) == 0;
        public double Position
        {
            get
            {
                var pcm = Pcm;
                return Math.Clamp(Origin + Interlocked.CompareExchange(ref DecodedSeconds, 0, 0) - (pcm?.BufferedDuration.TotalSeconds ?? 0), 0, Math.Max(0, Duration));
            }
        }
    }

    const double MaxCrossfadeSeconds = 12, CrossfadeLeadSeconds = 1, SkipFadeSeconds = .3;
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    readonly SemaphoreSlim change = new(1,1);
    volatile Pipeline? active;
    readonly List<Pipeline> outgoing = [];
    readonly object equalizerGate = new();
    bool equalizerEnabled;
    bool equalizerHeadroom;
    double[] equalizerGains = new double[EqualizerSampleProvider.BandCount];
    List<Segment> segments = [];
    volatile bool disposed;
    volatile bool paused, faulted, normalize = true;
    double normalizerMemoryDb;
    float volume = .6f;
    public event Action<string>? Error;
    /// <summary>
    /// Raised once per track: at the natural end, or — when a crossfade applies — shortly before it,
    /// so the next track can be opened while this one is still audible.
    /// </summary>
    public event Action? Ended;
    /// <summary>Crossfade length in seconds for automatic track changes (0 = off). Evaluated on background threads.</summary>
    public Func<double>? CrossfadeSeconds { get; set; }
    /// <summary>Loudness normalization towards about -14 LUFS with a soft limiter.</summary>
    public bool Normalize
    {
        get => normalize;
        set { normalize = value; foreach (var p in Pipelines()) if (p.Normalizer is { } n) n.Enabled = value; }
    }
    public bool Playing => active?.Output?.PlaybackState == PlaybackState.Playing;
    public bool Paused => paused;
    public bool Faulted => faulted;
    public double Duration { get; private set; }
    public double Position => active is { } p ? Math.Clamp(p.Position, 0, Math.Max(0, Duration)) : 0;
    public double BufferedSeconds => active?.Pcm?.BufferedDuration.TotalSeconds ?? 0;
    public float VisualEnergy => Playing && !Paused ? active?.Meter?.Energy ?? 0 : 0;
    public float Volume
    {
        get => volume;
        set
        {
            volume = Math.Clamp(value, 0, 1);
            if (active?.Output is { } output) output.Volume = volume;
            foreach (var p in SnapshotOutgoing())
                try { if (p.Output is { } fading) fading.Volume = volume; } catch (Exception) { }
        }
    }
    public void SetEqualizer(bool enabled, double[] gains, bool headroom = false)
    {
        var normalized = EqualizerSampleProvider.NormalizeGains(gains);
        lock (equalizerGate)
        {
            equalizerEnabled = enabled;
            equalizerHeadroom = headroom;
            equalizerGains = normalized;
            foreach (var p in Pipelines()) p.Equalizer?.SetEqualizer(enabled, normalized, headroom);
        }
    }
    Pipeline[] SnapshotOutgoing() { lock (outgoing) return [.. outgoing]; }
    List<Pipeline> Pipelines()
    {
        var list = new List<Pipeline>(SnapshotOutgoing());
        if (active is { } p) list.Add(p);
        return list;
    }
    public async Task Open(string url, CancellationToken ct, double position=0)
    {
        var uri = new Uri(url);
        var data = await Download(uri, 1024*1024, ct);
        string manifest = Encoding.UTF8.GetString(data);
        if (!manifest.StartsWith("#EXTM3U")) throw new CatalogException("The server did not return an HLS manifest.");
        if(manifest.Contains("#EXT-X-KEY") || manifest.Contains("#EXT-X-BYTERANGE")) throw new CatalogException("Encrypted and byte-range HLS streams are not supported yet.");
        var list = new List<Segment>(); double start=0, duration=0;
        foreach(string line in manifest.Split('\n').Select(s=>s.Trim()))
        {
            if(line.StartsWith("#EXTINF:")) duration=double.Parse(line[8..].TrimEnd(','),CultureInfo.InvariantCulture);
            else if(line.Length>0 && line[0]!='#')
            {
                if (duration<=0) throw new CatalogException("Expected a finite MP3 HLS playlist, not a master or live stream.");
                var item = new Uri(uri,line); SoundCloudCatalog.ValidateCdn(item);
                list.Add(new Segment(item,start,duration)); start+=duration; duration=0;
            }
        }
        if(list.Count==0 || !manifest.Contains("#EXT-X-ENDLIST")) throw new CatalogException("Empty and live streams are not supported yet.");
        ct.ThrowIfCancellationRequested();
        await change.WaitAsync(ct);
        try { await StopCore(); ct.ThrowIfCancellationRequested(); segments=list; Duration=start; await StartCore(Math.Clamp(position,0,Math.Max(0,start-.1)),false,null); }
        finally { change.Release(); }
    }
    async Task<byte[]> Download(Uri uri,int max,CancellationToken ct)
    {
        SoundCloudCatalog.ValidateCdn(uri);
        using var res = await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!res.IsSuccessStatusCode) throw new CatalogException($"Audio server: HTTP {(int)res.StatusCode}. Try reopening the track.",(int)res.StatusCode);
        return await SoundCloudCatalog.ReadLimited(res.Content,max,ct);
    }
    public void Toggle()
    {
        paused=!paused;
        if(paused) KillOutgoing();
        var output=active?.Output;
        if(output==null)return;
        if(paused)output.Pause();else output.Play();
    }
    public void Pause() { paused=true;KillOutgoing();active?.Output?.Pause(); }
    public async Task Seek(double seconds, CancellationToken ct=default)
    {
        await change.WaitAsync(ct);
        try
        {
            if(segments.Count==0)return;
            bool wasPaused=paused;
            // Same track: keep its loudness estimate so a seek does not restart measurement.
            var loudness=active?.Loudness;
            await StopCore();
            await StartCore(Math.Clamp(seconds,0,Math.Max(0,Duration-.1)),wasPaused,loudness);
        }
        finally { change.Release(); }
    }
    async Task StopCore()
    {
        var p=active;
        if(p==null)return;
        active=null;
        RememberGain(p);
        await Retire(p);
    }
    void RememberGain(Pipeline p)
    {
        if(normalize && p.Normalizer is { } n && double.IsFinite(n.GainDb)) normalizerMemoryDb=n.GainDb;
    }
    /// <summary>Stop a chain for good: cancel its pump, stop and dispose its device.</summary>
    async Task Retire(Pipeline p)
    {
        if(!p.TryRetire())return;
        try { p.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        try { p.Output?.Stop(); } catch (Exception) { }
        if(p.Worker is { } worker) { try { await worker; } catch (Exception) { } }
        try { p.Output?.Dispose(); } catch (Exception) { }
        p.Output=null;
        lock(outgoing) outgoing.Remove(p);
    }
    void KillOutgoing() { foreach(var p in SnapshotOutgoing()) _=Retire(p); }
    Task StartCore(double seconds,bool startPaused,LoudnessMeter? loudness)
    {
        if(disposed)throw new ObjectDisposedException(nameof(HlsPlayer));
        paused=startPaused;faulted=false;
        var p=new Pipeline(segments,Duration,seconds,loudness);
        active=p;
        var ct=p.Lifetime.Token;
        p.Worker=Task.Run(()=>Pump(p,seconds,ct),ct);
        _=WatchTail(p);
        return Task.CompletedTask;
    }
    double ConfiguredCrossfade()
    {
        double value=CrossfadeSeconds?.Invoke() ?? 0;
        return double.IsFinite(value) ? Math.Clamp(value,0,MaxCrossfadeSeconds) : 0;
    }
    /// <summary>Effective crossfade for a track; short tracks get a shorter one, very short tracks none.</summary>
    double CrossfadeFor(double duration)
    {
        double seconds=Math.Min(ConfiguredCrossfade(),duration/4);
        return seconds>=1 ? seconds : 0;
    }
    /// <summary>Raises Ended early when the playing track reaches its crossfade point.</summary>
    async Task WatchTail(Pipeline p)
    {
        var ct=p.Lifetime.Token;
        try
        {
            while(!ct.IsCancellationRequested && !p.EndRaised && !p.Detached)
            {
                await Task.Delay(100,ct);
                if(paused || p.Drained || p.Output?.PlaybackState!=PlaybackState.Playing)continue;
                double crossfade=CrossfadeFor(p.Duration);
                if(crossfade<=0 || p.Position<p.Duration-crossfade-CrossfadeLeadSeconds)continue;
                bool raise;
                lock(p) raise=!p.Detached && p.TryMarkEnded();
                if(raise) Ended?.Invoke();
            }
        }
        catch(OperationCanceledException){}
    }
    /// <summary>
    /// Keep an audible chain alive to fade it out instead of cutting it. Manual changes get a quick
    /// fade; a chain already past its crossfade point keeps playing until the next track sounds.
    /// </summary>
    bool TryDetach(Pipeline p)
    {
        if(disposed || paused || p.Drained || p.Fader is not { } fader || p.Output?.PlaybackState!=PlaybackState.Playing)return false;
        if(ConfiguredCrossfade()<=0)return false;
        lock(p)
        {
            p.Detached=true;
            p.Held=p.EndRaised;
        }
        if(!p.Held) fader.FadeOut(SkipFadeSeconds);
        lock(outgoing) outgoing.Add(p);
        _=RetireWhenDone(p);
        return true;
    }
    async Task RetireWhenDone(Pipeline p)
    {
        try
        {
            var watch=Stopwatch.StartNew();
            double limit=p.Held ? Math.Max(0,p.Duration-p.Position)+30 : SkipFadeSeconds+3;
            while(!disposed && !p.Drained && p.Fader?.Finished!=true && !p.Lifetime.IsCancellationRequested && watch.Elapsed.TotalSeconds<limit)
                await Task.Delay(100);
        }
        catch(Exception){}
        await Retire(p);
    }
    /// <summary>Start fading out held chains; returns the fade-in length for the new chain.</summary>
    double BeginCrossfade()
    {
        double fadeIn=0;
        foreach(var o in SnapshotOutgoing())
        {
            if(!o.Held || o.Fader is not { } fader)continue;
            o.Held=false;
            double length=Math.Clamp(o.Duration-o.Position,.05,MaxCrossfadeSeconds+CrossfadeLeadSeconds);
            fader.FadeOut(length);
            fadeIn=Math.Max(fadeIn,length);
        }
        return fadeIn;
    }
    void Fail(Pipeline p,string message)
    {
        p.Drained=true;
        if(!p.Detached) { faulted=true; Error?.Invoke(message); }
        try { p.Output?.Stop(); } catch (Exception) { }
    }
    async Task Pump(Pipeline p,double seconds,CancellationToken ct)
    {
        IMp3FrameDecompressor? decoder=null;
        Task<byte[]>? prefetch=null;
        try
        {
            var segs=p.Segments;
            int index=segs.FindLastIndex(s=>s.Start<=seconds); if(index<0)index=0;
            double skip=seconds-segs[index].Start;
            byte[] decoded=new byte[65536];
            BufferedWaveProvider? pcm=null;
            LoudnessMeter? analysis=null;
            for(int i=index;i<segs.Count;i++)
            {
                ct.ThrowIfCancellationRequested();
                // One compressed segment, capped at 2 MiB. No whole-track buffer or audio disk cache.
                // The next segment downloads while this one decodes, so a slow request does not
                // drain the 4-second PCM buffer and cause audible gaps between segments.
                byte[] bytes=prefetch!=null?await prefetch:await Download(segs[i].Uri,2*1024*1024,ct);
                prefetch=i+1<segs.Count?Download(segs[i+1].Uri,2*1024*1024,ct):null;
                using var input=new MemoryStream(bytes,false);
                Mp3Frame? frame;
                while((frame=Mp3Frame.LoadFromStream(input))!=null)
                {
                    ct.ThrowIfCancellationRequested();
                    if(decoder==null || pcm==null)
                    {
                        var format=new Mp3WaveFormat(frame.SampleRate,frame.ChannelMode==ChannelMode.Mono?1:2,frame.FrameLength,frame.BitRate);
                        decoder=new AcmMp3FrameDecompressor(format);
                        pcm=new BufferedWaveProvider(decoder.OutputFormat){BufferDuration=TimeSpan.FromSeconds(4),ReadFully=true,DiscardOnBufferOverflow=false};
                        p.Pcm=pcm;
                        var output=new WaveOutEvent { DesiredLatency=150,NumberOfBuffers=2,Volume=volume };
                        p.Output=output;
                        var processing = new EqualizerSampleProvider(pcm.ToSampleProvider());
                        lock (equalizerGate)
                        {
                            processing.SetEqualizer(equalizerEnabled, equalizerGains, equalizerHeadroom);
                            p.Equalizer = processing;
                        }
                        var pcmFormat=pcm.WaveFormat;
                        // Measure loudness on the decode thread, up to the 4 s buffer ahead of what is heard.
                        bool decoderFeeds=pcmFormat.Encoding==WaveFormatEncoding.Pcm && pcmFormat.BitsPerSample==16;
                        if(!decoderFeeds || p.Loudness is not { } known || known.SampleRate!=pcmFormat.SampleRate || known.Channels!=pcmFormat.Channels)
                            p.Loudness=new LoudnessMeter(pcmFormat.SampleRate,pcmFormat.Channels);
                        analysis=decoderFeeds ? p.Loudness : null;
                        var normalizer=new LoudnessNormalizer(processing,p.Loudness,!decoderFeeds,normalizerMemoryDb,normalize);
                        p.Normalizer=normalizer;
                        double fadeIn=0;
                        if(paused) KillOutgoing(); else fadeIn=BeginCrossfade();
                        var fader=new FadeSampleProvider(normalizer,fadeIn);
                        p.Fader=fader;
                        var meter=new PlaybackMeter(fader);
                        p.Meter=meter;
                        output.Init(meter.ToWaveProvider());
                        output.Volume=volume;
                        output.PlaybackStopped+=(_,e)=>
                        {
                            if(e.Exception==null || ct.IsCancellationRequested)return;
                            p.Drained=true;
                            if(p.Detached)return;
                            faulted=true;Error?.Invoke("Audio device disconnected. Connect a device and press Retry.");
                            try { p.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
                        };
                        if(!paused)output.Play();
                    }
                    int count=decoder.DecompressFrame(frame,decoded,0);
                    int discard=(int)Math.Min(count,Math.Floor(skip*pcm.WaveFormat.AverageBytesPerSecond/pcm.WaveFormat.BlockAlign)*pcm.WaveFormat.BlockAlign);
                    skip-=discard/(double)pcm.WaveFormat.AverageBytesPerSecond;
                    if(skip<.0001)skip=0;
                    count-=discard;
                    if(count==0)continue;
                    while(pcm.BufferedBytes+count>pcm.BufferLength)await Task.Delay(40,ct);
                    pcm.AddSamples(decoded,discard,count);
                    analysis?.AddPcm16(decoded,discard,count);
                    Interlocked.Exchange(ref p.DecodedSeconds,p.DecodedSeconds+count/(double)pcm.WaveFormat.AverageBytesPerSecond);
                }
            }
            while(pcm?.BufferedBytes>0 || paused)await Task.Delay(100,ct);
            // The device still holds up to DesiredLatency of audio; let it drain so the
            // final notes of a track are not cut off.
            await Task.Delay(250,ct);
            if(!ct.IsCancellationRequested)
            {
                p.Drained=true;
                p.Output?.Stop();
                bool raise;
                lock(p) raise=!p.Detached && p.TryMarkEnded();
                if(raise) Ended?.Invoke();
            }
        }
        catch(OperationCanceledException){if(!ct.IsCancellationRequested)Fail(p,"The audio server timed out. Check your network and press Retry.");}
        catch(HttpRequestException){Fail(p,"Cannot reach the audio server. Check your network and retry.");}
        catch(Exception e){ if(!ct.IsCancellationRequested) Fail(p,e is CatalogException ? e.Message : "Could not decode the stream or open the audio device."); }
        finally
        {
            decoder?.Dispose();
            // Observe an abandoned prefetch so a cancelled request never surfaces as an unobserved fault.
            if(prefetch!=null)_=prefetch.ContinueWith(t=>_=t.Exception,CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
    }
    public async Task Stop()
    {
        await change.WaitAsync();
        try
        {
            var p=active;
            active=null;
            if(p!=null)
            {
                RememberGain(p);
                if(!TryDetach(p)) await Retire(p);
            }
            segments=[];Duration=0;
        }
        finally{change.Release();}
    }
    public void Dispose()
    {
        disposed=true;
        foreach(var p in Pipelines())
        {
            try { p.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
            try { p.Output?.Stop(); } catch (Exception) { }
        }
        http.Dispose();
    }
}
