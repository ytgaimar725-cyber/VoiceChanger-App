using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoidBoard;

public record AudioDeviceDto(string Id, string Name, bool IsDefault);

public class PlayOptions
{
    public string PadId { get; set; } = "";
    public string FilePath { get; set; } = "";
    public float Volume { get; set; } = 1.0f;
    public float Pitch { get; set; } = 1.0f;
    public double StartSec { get; set; } = 0;
    public double EndSec { get; set; } = 0;
    public string Mode { get; set; } = "overlap"; // overlap | restart | loop
    public string PrimaryDeviceId { get; set; } = "";
    public string SecondaryDeviceId { get; set; } = "";
    public float PrimaryVolume { get; set; } = 1.0f;
    public float SecondaryVolume { get; set; } = 1.0f;
}

public class AudioEngine : IDisposable
{
    private readonly object _lock = new();
    private readonly List<ActivePlay> _activePlays = new();

    // Studio Recorder state
    private WasapiCapture _micCap;
    private WasapiLoopbackCapture _sysCap;
    private WaveFileWriter _micWriter;
    private WaveFileWriter _sysWriter;
    private ManualResetEventSlim _micDone;
    private ManualResetEventSlim _sysDone;
    private string _tempMicPath;
    private string _tempSysPath;
    private string _recordMode;
    public bool IsRecording { get; private set; }

    // Mic passthrough state
    private WasapiCapture _passCap;
    private WasapiOut _passOut;
    private BufferedWaveProvider _passBuffer;
    public bool IsPassthroughActive { get; private set; }

    // Live Fish Voice (Mic -> VAD / PTT) state
    private readonly object _liveLock = new();
    private WasapiCapture _liveCap;
    private MemoryStream _livePcm;
    private readonly Queue<byte[]> _preRoll = new();
    private string _liveMode = "ptt"; // ptt | vad
    private float _liveThreshold = 0.04f;
    private int _liveSilenceMs = 650;
    private int _liveSampleRate = 48000;
    private bool _pttHeld;
    private bool _liveCapturing;
    private DateTime _liveSpeechStartUtc;
    private DateTime _liveLastVoiceUtc;
    private Action<byte[]> _onUtteranceReady;

    public bool IsLiveVoiceActive { get; private set; }
    public bool IsLiveCapturing => _liveCapturing;
    public float CurrentMicLevel { get; private set; }

    private class OutputLeg
    {
        public WasapiOut Out;
        public AudioFileReader Reader;
    }

    private class ActivePlay
    {
        public string PadId;
        public PlayOptions Options;
        public List<OutputLeg> Legs = new();
        public DateTime StartedAt = DateTime.UtcNow;
        public double DurationSec = 1;
        public bool ManualStop;
        public TaskCompletionSource<bool> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public List<AudioDeviceDto> GetOutputDevices()
    {
        var list = new List<AudioDeviceDto>();
        try
        {
            using var en = new MMDeviceEnumerator();
            string defId = "";
            try { defId = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                list.Add(new AudioDeviceDto(d.ID, d.FriendlyName, d.ID == defId));
        }
        catch { }
        return list;
    }

    public List<AudioDeviceDto> GetInputDevices()
    {
        var list = new List<AudioDeviceDto>();
        try
        {
            using var en = new MMDeviceEnumerator();
            string defId = "";
            try { defId = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID; } catch { }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                list.Add(new AudioDeviceDto(d.ID, d.FriendlyName, d.ID == defId));
        }
        catch { }
        return list;
    }

    public double GetDuration(string filePath)
    {
        try
        {
            using var r = new AudioFileReader(filePath);
            return Math.Round(r.TotalTime.TotalSeconds, 2);
        }
        catch { return 0; }
    }

    private MMDevice ResolveDevice(MMDeviceEnumerator en, string id, DataFlow flow, bool allowDefaultFallback)
    {
        if (!string.IsNullOrWhiteSpace(id) && id != "none" && id != "default")
        {
            try { return en.GetDevice(id); } catch { }
        }
        if (allowDefaultFallback && id != "none")
        {
            try { return en.GetDefaultAudioEndpoint(flow, Role.Multimedia); } catch { }
        }
        return null;
    }

    public string Play(PlayOptions opt) => PlayWithHandle(opt).error;

    public async Task<string> PlayAndWaitAsync(PlayOptions opt)
    {
        var (err, finished) = PlayWithHandle(opt);
        if (err != null) return err;
        if (finished != null) await finished;
        return null;
    }

    private (string error, Task finished) PlayWithHandle(PlayOptions opt)
    {
        if (string.IsNullOrWhiteSpace(opt.FilePath) || !File.Exists(opt.FilePath))
            return ("Audio file not found.", null);

        lock (_lock)
        {
            if (opt.Mode == "loop")
            {
                var existing = _activePlays.Where(p => p.PadId == opt.PadId).ToList();
                if (existing.Count > 0)
                {
                    foreach (var p in existing) StopPlayLocked(p);
                    return (null, Task.CompletedTask);
                }
            }
            else if (opt.Mode == "restart")
            {
                var existing = _activePlays.Where(p => p.PadId == opt.PadId).ToList();
                foreach (var p in existing) StopPlayLocked(p);
            }
        }

        return StartPlaybackInternal(opt);
    }

    private (string error, Task finished) StartPlaybackInternal(PlayOptions opt)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            var primary = ResolveDevice(en, opt.PrimaryDeviceId, DataFlow.Render, true);
            var secondary = ResolveDevice(en, opt.SecondaryDeviceId, DataFlow.Render, false);

            var targets = new List<(MMDevice dev, float busVol)>();
            if (primary != null && opt.PrimaryVolume > 0.001f)
                targets.Add((primary, opt.PrimaryVolume));
            if (secondary != null && opt.SecondaryVolume > 0.001f && (primary == null || secondary.ID != primary.ID))
                targets.Add((secondary, opt.SecondaryVolume));

            if (targets.Count == 0)
                return ("No active output device selected.", null);

            var active = new ActivePlay { PadId = opt.PadId, Options = opt };
            double totalDur = GetDuration(opt.FilePath);
            double start = Math.Max(0, opt.StartSec);
            double end = (opt.EndSec > start && opt.EndSec <= totalDur) ? opt.EndSec : totalDur;
            active.DurationSec = Math.Max(0.1, end - start);

            for (int i = 0; i < targets.Count; i++)
            {
                var (dev, busVol) = targets[i];
                var reader = new AudioFileReader(opt.FilePath);
                if (start > 0 && start < reader.TotalTime.TotalSeconds)
                    reader.CurrentTime = TimeSpan.FromSeconds(start);

                ISampleProvider chain = reader;

                if (end < totalDur && end > start)
                {
                    chain = new OffsetSampleProvider(chain)
                    {
                        Take = TimeSpan.FromSeconds(end - start)
                    };
                }

                if (Math.Abs(opt.Pitch - 1.0f) > 0.01f)
                {
                    var pitch = new SmbPitchShiftingSampleProvider(chain)
                    {
                        PitchFactor = Math.Clamp(opt.Pitch, 0.5f, 2.0f)
                    };
                    chain = pitch;
                }

                var vol = new VolumeSampleProvider(chain)
                {
                    Volume = Math.Clamp(opt.Volume * busVol, 0f, 3.0f)
                };

                var wasapi = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
                wasapi.Init(new SampleToWaveProvider(vol));

                var leg = new OutputLeg { Out = wasapi, Reader = reader };
                bool isMasterLeg = (i == 0);

                wasapi.PlaybackStopped += (_, _) =>
                {
                    bool shouldLoop = false;
                    lock (_lock)
                    {
                        if (isMasterLeg)
                        {
                            shouldLoop = opt.Mode == "loop" && !active.ManualStop;
                            StopPlayLocked(active);
                        }
                    }
                    if (shouldLoop)
                        Task.Run(() => StartPlaybackInternal(opt));
                };

                active.Legs.Add(leg);
            }

            lock (_lock) { _activePlays.Add(active); }
            foreach (var leg in active.Legs) leg.Out.Play();
            return (null, active.Finished.Task);
        }
        catch (Exception ex)
        {
            return ($"Playback error: {ex.Message}", null);
        }
    }

    private void StopPlayLocked(ActivePlay p)
    {
        p.ManualStop = true;
        _activePlays.Remove(p);
        foreach (var leg in p.Legs)
        {
            try { leg.Out?.Stop(); } catch { }
            try { leg.Out?.Dispose(); } catch { }
            try { leg.Reader?.Dispose(); } catch { }
        }
        p.Legs.Clear();
        p.Finished.TrySetResult(true);
    }

    public void StopAll()
    {
        lock (_lock)
        {
            foreach (var p in _activePlays.ToList())
                StopPlayLocked(p);
        }
    }

    public Dictionary<string, double> GetProgressSnapshot()
    {
        var map = new Dictionary<string, double>();
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            foreach (var p in _activePlays)
            {
                if (string.IsNullOrEmpty(p.PadId)) continue;
                double pct = Math.Clamp((now - p.StartedAt).TotalSeconds / p.DurationSec, 0, 1);
                if (!map.ContainsKey(p.PadId) || pct > map[p.PadId])
                    map[p.PadId] = Math.Round(pct, 3);
            }
        }
        return map;
    }

    // --- LIVE FISH VOICE CAPTURE (PTT & AUTO-VAD) ---
    public string StartLiveVoice(string micDeviceId, string mode, float threshold, int silenceMs, Action<byte[]> onUtteranceReady)
    {
        StopLiveVoice();
        try
        {
            using var en = new MMDeviceEnumerator();
            var mic = ResolveDevice(en, micDeviceId, DataFlow.Capture, true);
            if (mic == null) return "No microphone found.";

            lock (_liveLock)
            {
                _liveMode = mode == "vad" ? "vad" : "ptt";
                _liveThreshold = Math.Clamp(threshold, 0.005f, 0.35f);
                _liveSilenceMs = Math.Clamp(silenceMs, 250, 2000);
                _onUtteranceReady = onUtteranceReady;
                _preRoll.Clear();
                _livePcm = null;
                _liveCapturing = false;
                _pttHeld = false;

                _liveCap = new WasapiCapture(mic);
                _liveSampleRate = _liveCap.WaveFormat.SampleRate;
                _liveCap.DataAvailable += OnLiveMicData;
                _liveCap.StartRecording();
                IsLiveVoiceActive = true;
            }
            return null;
        }
        catch (Exception ex)
        {
            StopLiveVoice();
            return $"Live mic error: {ex.Message}";
        }
    }

    public void UpdateLiveVoiceSettings(string mode, float threshold, int silenceMs)
    {
        lock (_liveLock)
        {
            string nextMode = mode == "vad" ? "vad" : "ptt";
            if (_liveMode != nextMode)
            {
                _liveMode = nextMode;
                _pttHeld = false;
                _liveCapturing = false;
                _livePcm?.Dispose();
                _livePcm = null;
            }
            _liveThreshold = Math.Clamp(threshold, 0.005f, 0.35f);
            _liveSilenceMs = Math.Clamp(silenceMs, 250, 2000);
        }
    }

    public void SetPttHeld(bool held)
    {
        byte[] readyWav = null;
        lock (_liveLock)
        {
            if (!IsLiveVoiceActive || _liveMode != "ptt") return;
            if (held && !_pttHeld)
            {
                _pttHeld = true;
                _liveCapturing = true;
                _livePcm?.Dispose();
                _livePcm = new MemoryStream();
                _liveSpeechStartUtc = DateTime.UtcNow;
                foreach (var pre in _preRoll) _livePcm.Write(pre, 0, pre.Length);
            }
            else if (!held && _pttHeld)
            {
                _pttHeld = false;
                readyWav = FlushLiveBufferLocked(minMs: 220);
            }
        }
        if (readyWav != null) DispatchUtterance(readyWav);
    }

    public void StopLiveVoice()
    {
        lock (_liveLock)
        {
            IsLiveVoiceActive = false;
            _liveCapturing = false;
            _pttHeld = false;
            CurrentMicLevel = 0;
            try { _liveCap?.StopRecording(); } catch { }
            try { _liveCap?.Dispose(); } catch { }
            _liveCap = null;
            _livePcm?.Dispose();
            _livePcm = null;
            _preRoll.Clear();
            _onUtteranceReady = null;
        }
    }

    private void OnLiveMicData(object sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _liveCap == null) return;

        var fmt = _liveCap.WaveFormat;
        byte[] mono16 = ConvertToMono16(e.Buffer, e.BytesRecorded, fmt, out float rms);
        CurrentMicLevel = Math.Clamp(rms * 2.5f, 0f, 1f);

        byte[] readyWav = null;
        var now = DateTime.UtcNow;

        lock (_liveLock)
        {
            if (!IsLiveVoiceActive) return;

            // Keep ~280ms pre-roll buffer so first syllable never clips
            _preRoll.Enqueue(mono16);
            while (_preRoll.Count > 10) _preRoll.Dequeue();

            if (_liveMode == "ptt")
            {
                if (_pttHeld && _livePcm != null)
                {
                    _livePcm.Write(mono16, 0, mono16.Length);
                    if ((now - _liveSpeechStartUtc).TotalSeconds >= 20)
                    {
                        _pttHeld = false;
                        readyWav = FlushLiveBufferLocked(minMs: 220);
                    }
                }
            }
            else // Auto-Talk (VAD)
            {
                bool speaking = rms >= _liveThreshold;
                if (speaking)
                {
                    _liveLastVoiceUtc = now;
                    if (!_liveCapturing)
                    {
                        _liveCapturing = true;
                        _liveSpeechStartUtc = now;
                        _livePcm?.Dispose();
                        _livePcm = new MemoryStream();
                        foreach (var pre in _preRoll) _livePcm.Write(pre, 0, pre.Length);
                    }
                    else
                    {
                        _livePcm?.Write(mono16, 0, mono16.Length);
                    }
                }
                else if (_liveCapturing)
                {
                    _livePcm?.Write(mono16, 0, mono16.Length);
                    if ((now - _liveLastVoiceUtc).TotalMilliseconds >= _liveSilenceMs ||
                        (now - _liveSpeechStartUtc).TotalSeconds >= 15)
                    {
                        readyWav = FlushLiveBufferLocked(minMs: 320);
                    }
                }
            }
        }

        if (readyWav != null) DispatchUtterance(readyWav);
    }

    private byte[] FlushLiveBufferLocked(int minMs)
    {
        _liveCapturing = false;
        if (_livePcm == null) return null;
        byte[] pcm = _livePcm.ToArray();
        _livePcm.Dispose();
        _livePcm = null;

        double durMs = (pcm.Length / 2.0) / _liveSampleRate * 1000.0;
        if (durMs < minMs) return null;
        return BuildWav16Mono(pcm, _liveSampleRate);
    }

    private void DispatchUtterance(byte[] wavBytes)
    {
        var cb = _onUtteranceReady;
        if (cb != null) Task.Run(() => cb(wavBytes));
    }

    private static byte[] ConvertToMono16(byte[] buffer, int bytesRecorded, WaveFormat fmt, out float rms)
    {
        int ch = Math.Max(1, fmt.Channels);
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            int frames = bytesRecorded / (4 * ch);
            byte[] outBytes = new byte[frames * 2];
            double sumSq = 0;
            for (int i = 0; i < frames; i++)
            {
                float mix = 0;
                int frameOffset = i * 4 * ch;
                for (int c = 0; c < ch; c++)
                    mix += BitConverter.ToSingle(buffer, frameOffset + c * 4);
                mix /= ch;
                mix = Math.Clamp(mix, -1f, 1f);
                sumSq += mix * mix;
                short s = (short)(mix * 32767f);
                outBytes[i * 2] = (byte)(s & 0xFF);
                outBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            rms = frames > 0 ? (float)Math.Sqrt(sumSq / frames) : 0;
            return outBytes;
        }
        else // 16-bit PCM
        {
            int frames = bytesRecorded / (2 * ch);
            byte[] outBytes = new byte[frames * 2];
            double sumSq = 0;
            for (int i = 0; i < frames; i++)
            {
                int mix = 0;
                int frameOffset = i * 2 * ch;
                for (int c = 0; c < ch; c++)
                    mix += BitConverter.ToInt16(buffer, frameOffset + c * 2);
                short s = (short)(mix / ch);
                float f = s / 32768f;
                sumSq += f * f;
                outBytes[i * 2] = (byte)(s & 0xFF);
                outBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            rms = frames > 0 ? (float)Math.Sqrt(sumSq / frames) : 0;
            return outBytes;
        }
    }

    private static byte[] BuildWav16Mono(byte[] pcm16, int sampleRate)
    {
        using var ms = new MemoryStream(44 + pcm16.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        int byteRate = sampleRate * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcm16.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write((short)2); // BlockAlign
        bw.Write((short)16); // BitsPerSample
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcm16.Length);
        bw.Write(pcm16);
        bw.Flush();
        return ms.ToArray();
    }

    // --- 3-MODE STUDIO RECORDER (mic | system | both) ---
    public string StartRecording(string mode, string micDeviceId, string loopbackDeviceId, string tempDir)
    {
        if (IsRecording) return "Already recording.";
        try
        {
            Directory.CreateDirectory(tempDir);
            _recordMode = mode;
            string stamp = Guid.NewGuid().ToString("N")[..8];
            _tempMicPath = Path.Combine(tempDir, $"rec_mic_{stamp}.wav");
            _tempSysPath = Path.Combine(tempDir, $"rec_sys_{stamp}.wav");

            using var en = new MMDeviceEnumerator();

            if (mode == "mic" || mode == "both")
            {
                var micDev = ResolveDevice(en, micDeviceId, DataFlow.Capture, true);
                if (micDev == null) return "No microphone found.";
                _micCap = new WasapiCapture(micDev);
                _micWriter = new WaveFileWriter(_tempMicPath, _micCap.WaveFormat);
                _micDone = new ManualResetEventSlim(false);
                _micCap.DataAvailable += (_, a) => { try { _micWriter?.Write(a.Buffer, 0, a.BytesRecorded); } catch { } };
                _micCap.RecordingStopped += (_, _) =>
                {
                    try { _micWriter?.Dispose(); } catch { }
                    _micWriter = null;
                    _micDone?.Set();
                };
            }

            if (mode == "system" || mode == "both")
            {
                var sysDev = ResolveDevice(en, loopbackDeviceId, DataFlow.Render, true);
                if (sysDev == null) return "No system output device found for loopback.";
                _sysCap = new WasapiLoopbackCapture(sysDev);
                _sysWriter = new WaveFileWriter(_tempSysPath, _sysCap.WaveFormat);
                _sysDone = new ManualResetEventSlim(false);
                _sysCap.DataAvailable += (_, a) => { try { _sysWriter?.Write(a.Buffer, 0, a.BytesRecorded); } catch { } };
                _sysCap.RecordingStopped += (_, _) =>
                {
                    try { _sysWriter?.Dispose(); } catch { }
                    _sysWriter = null;
                    _sysDone?.Set();
                };
            }

            _micCap?.StartRecording();
            _sysCap?.StartRecording();
            IsRecording = true;
            return null;
        }
        catch (Exception ex)
        {
            CleanupRecording();
            return $"Recorder error: {ex.Message}";
        }
    }

    public (bool ok, string error) StopRecordingAndSave(string finalWavPath)
    {
        if (!IsRecording) return (false, "Not recording.");
        try
        {
            try { _micCap?.StopRecording(); } catch { }
            try { _sysCap?.StopRecording(); } catch { }
            _micDone?.Wait(1500);
            _sysDone?.Wait(1500);
            CleanupRecording();

            var validFiles = new List<string>();
            if ((_recordMode == "mic" || _recordMode == "both") && File.Exists(_tempMicPath) && new FileInfo(_tempMicPath).Length > 100)
                validFiles.Add(_tempMicPath);
            if ((_recordMode == "system" || _recordMode == "both") && File.Exists(_tempSysPath) && new FileInfo(_tempSysPath).Length > 100)
                validFiles.Add(_tempSysPath);

            if (validFiles.Count == 0)
            {
                TryDelete(_tempMicPath);
                TryDelete(_tempSysPath);
                return (false, "No audio captured (system loopback only records while audio is playing).");
            }

            if (validFiles.Count == 1)
            {
                File.Copy(validFiles[0], finalWavPath, true);
            }
            else
            {
                var readers = new List<AudioFileReader>();
                try
                {
                    var providers = new List<ISampleProvider>();
                    foreach (var f in validFiles)
                    {
                        var r = new AudioFileReader(f);
                        readers.Add(r);
                        ISampleProvider sp = r;
                        if (sp.WaveFormat.Channels == 1)
                            sp = new MonoToStereoSampleProvider(sp);
                        if (sp.WaveFormat.SampleRate != 44100)
                            sp = new WdlResamplingSampleProvider(sp, 44100);
                        providers.Add(sp);
                    }
                    var mixer = new MixingSampleProvider(providers);
                    WaveFileWriter.CreateWaveFile16(finalWavPath, mixer);
                }
                finally
                {
                    foreach (var r in readers) r.Dispose();
                }
            }

            TryDelete(_tempMicPath);
            TryDelete(_tempSysPath);
            return (true, null);
        }
        catch (Exception ex)
        {
            CleanupRecording();
            return (false, $"Save failed: {ex.Message}");
        }
    }

    private void CleanupRecording()
    {
        IsRecording = false;
        try { _micCap?.Dispose(); } catch { }
        try { _sysCap?.Dispose(); } catch { }
        try { _micWriter?.Dispose(); } catch { }
        try { _sysWriter?.Dispose(); } catch { }
        _micCap = null; _sysCap = null; _micWriter = null; _sysWriter = null;
    }

    // --- LIVE MIC PASSTHROUGH TO VIRTUAL CABLE ---
    public string SetMicPassthrough(bool enabled, string micDeviceId, string secondaryOutId, float gain)
    {
        StopMicPassthrough();
        if (!enabled) return null;

        try
        {
            using var en = new MMDeviceEnumerator();
            var mic = ResolveDevice(en, micDeviceId, DataFlow.Capture, true);
            var dst = ResolveDevice(en, secondaryOutId, DataFlow.Render, false);
            if (mic == null) return "Select a Microphone device first.";
            if (dst == null) return "Select a Secondary Output (like VB-Cable) first.";

            _passCap = new WasapiCapture(mic);
            _passBuffer = new BufferedWaveProvider(_passCap.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(250)
            };
            _passCap.DataAvailable += (_, a) => _passBuffer.AddSamples(a.Buffer, 0, a.BytesRecorded);

            ISampleProvider sp = _passBuffer.ToSampleProvider();
            var vol = new VolumeSampleProvider(sp) { Volume = Math.Clamp(gain, 0f, 2.5f) };

            _passOut = new WasapiOut(dst, AudioClientShareMode.Shared, true, 40);
            _passOut.Init(new SampleToWaveProvider(vol));
            _passOut.Play();
            _passCap.StartRecording();
            IsPassthroughActive = true;
            return null;
        }
        catch (Exception ex)
        {
            StopMicPassthrough();
            return $"Passthrough error: {ex.Message}";
        }
    }

    public void StopMicPassthrough()
    {
        IsPassthroughActive = false;
        try { _passCap?.StopRecording(); } catch { }
        try { _passOut?.Stop(); } catch { }
        try { _passCap?.Dispose(); } catch { }
        try { _passOut?.Dispose(); } catch { }
        _passCap = null; _passOut = null; _passBuffer = null;
    }

    private static void TryDelete(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        StopAll();
        StopLiveVoice();
        CleanupRecording();
        StopMicPassthrough();
    }
}
