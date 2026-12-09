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

    // Recording state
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

    public string Play(PlayOptions opt)
    {
        if (string.IsNullOrWhiteSpace(opt.FilePath) || !File.Exists(opt.FilePath))
            return "Audio file not found.";

        lock (_lock)
        {
            if (opt.Mode == "loop")
            {
                var existing = _activePlays.Where(p => p.PadId == opt.PadId).ToList();
                if (existing.Count > 0)
                {
                    foreach (var p in existing) StopPlayLocked(p);
                    return null;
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

    private string StartPlaybackInternal(PlayOptions opt)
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
                return "No active output device selected.";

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
            return null;
        }
        catch (Exception ex)
        {
            return $"Playback error: {ex.Message}";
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

    // --- 3-MODE RECORDER (mic | system | both) ---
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
        CleanupRecording();
        StopMicPassthrough();
    }
}
