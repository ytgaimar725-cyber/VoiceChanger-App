using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VoidBoard;

public class SoundPadModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Untitled";
    public string FilePath { get; set; } = "";
    public List<string> PoolPaths { get; set; } = new();
    public string Hotkey { get; set; } = "";
    public float Volume { get; set; } = 1.0f;
    public float Pitch { get; set; } = 1.0f;
    public double StartSec { get; set; } = 0;
    public double EndSec { get; set; } = 0;
    public double DurationSec { get; set; } = 0;
    public string Mode { get; set; } = "overlap"; // overlap | restart | loop
    public bool Favorite { get; set; } = false;
}

public class SectionModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Section";
    public string Color { get; set; } = "#8B5CF6";
    public bool Collapsed { get; set; } = false;
    public List<SoundPadModel> Pads { get; set; } = new();
}

public class BoardModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Main Board";
    public string Hotkey { get; set; } = "";
    public List<SectionModel> Sections { get; set; } = new();
}

public class FishVoiceModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string ReferenceId { get; set; } = "";
}

public class AppConfig
{
    public string ActiveBoardId { get; set; } = "";
    public string PrimaryDeviceId { get; set; } = "default";
    public string SecondaryDeviceId { get; set; } = "none";
    public string MicDeviceId { get; set; } = "default";
    public float PrimaryVolume { get; set; } = 1.0f;
    public float SecondaryVolume { get; set; } = 1.0f;
    public bool MicPassthrough { get; set; } = false;
    public float MicGain { get; set; } = 1.0f;
    public bool HotkeysEnabled { get; set; } = true;
    public string PanicHotkey { get; set; } = "Ctrl+Shift+Space";
    public bool MinimizeToTray { get; set; } = true;

    // Fish Audio TTS & Live Mic Voice Changer
    public string FishApiKey { get; set; } = "";
    public string FishModel { get; set; } = "s3-pro-free";
    public string LiveVoiceMode { get; set; } = "ptt"; // ptt | vad
    public string LiveVoicePttKey { get; set; } = "CapsLock";
    public float LiveVoiceThreshold { get; set; } = 0.04f;
    public int LiveVoiceSilenceMs { get; set; } = 650;
    public bool LiveVoiceMonitorSelf { get; set; } = true;
    public bool LiveVoiceKeepEmotions { get; set; } = true;
    public string LiveVoiceLanguage { get; set; } = "";
    public string LiveVoiceRefId { get; set; } = "";
    public float LiveVoiceSpeed { get; set; } = 1.0f;

    public List<FishVoiceModel> FishVoices { get; set; } = new();
    public List<BoardModel> Boards { get; set; } = new();
}

public class MainForm : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private IntPtr _hookId = IntPtr.Zero;
    private LowLevelKeyboardProc _hookProc;
    private readonly HashSet<uint> _heldVks = new();
    private uint _pttHeldVk;
    private Dictionary<string, string> _hotkeyMap = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressHotkeys;

    // Live Voice pipeline state
    private readonly SemaphoreSlim _livePlayLock = new(1, 1);
    private readonly Dictionary<string, (string text, string filePath)> _liveClips = new();
    private readonly Queue<string> _liveClipOrder = new();
    private string _liveStatus = "off";

    private readonly WebView2 _web = new();
    private readonly AudioEngine _audio = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly NotifyIcon _tray = new();
    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 85 };
    private readonly Dictionary<string, int> _lastPoolIndex = new();
    private readonly Random _rng = new();

    private readonly string _dataDir;
    private readonly string _soundsDir;
    private readonly string _tempDir;
    private readonly string _configPath;
    private AppConfig _cfg;
    private bool _realExit;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public MainForm()
    {
        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VoidBoard");
        _soundsDir = Path.Combine(_dataDir, "sounds");
        _tempDir = Path.Combine(_dataDir, "temp");
        _configPath = Path.Combine(_dataDir, "config.json");
        Directory.CreateDirectory(_soundsDir);
        Directory.CreateDirectory(_tempDir);

        LoadConfig();

        Text = "VoidBoard";
        Width = 1220;
        Height = 760;
        MinimumSize = new Size(880, 560);
        BackColor = Color.FromArgb(9, 9, 13);
        StartPosition = FormStartPosition.CenterScreen;

        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(9, 9, 13);
        Controls.Add(_web);

        SetupTray();

        _progressTimer.Tick += (_, _) =>
        {
            if (_web.CoreWebView2 == null) return;
            var prog = _audio.GetProgressSnapshot();
            SendToUi(new
            {
                type = "progress",
                active = prog,
                recording = _audio.IsRecording,
                liveActive = _audio.IsLiveVoiceActive,
                liveCapturing = _audio.IsLiveCapturing,
                liveStatus = _liveStatus,
                micLevel = Math.Round(_audio.CurrentMicLevel, 3)
            });
        };

        Deactivate += (_, _) => _suppressHotkeys = false;

        Load += async (_, _) => await InitWebViewAsync();
        FormClosing += OnClosingHandler;
    }

    private void SetupTray()
    {
        _tray.Icon = SystemIcons.Application;
        _tray.Text = "VoidBoard";
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open VoidBoard", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Stop All Sounds", null, (_, _) => _audio.StopAll());
        menu.Items.Add("-");
        menu.Items.Add("Exit", null, (_, _) => { _realExit = true; Close(); });
        _tray.ContextMenuStrip = menu;
    }

    private void OnClosingHandler(object sender, FormClosingEventArgs e)
    {
        if (!_realExit && _cfg.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        UninstallKeyboardHook();
        _progressTimer.Stop();
        _audio.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
    }

    private async Task InitWebViewAsync()
    {
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_dataDir, "WebView2"));
        await _web.EnsureCoreWebView2Async(env);
        _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _web.CoreWebView2.Settings.AreDevToolsEnabled = true;
        _web.CoreWebView2.WebMessageReceived += async (_, e) => await HandleUiMessageAsync(e.TryGetWebMessageAsString());

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("VoidBoard.ui.html");
        using var reader = new StreamReader(stream!);
        _web.NavigateToString(reader.ReadToEnd());

        RebuildHotkeyMap();
        InstallKeyboardHook();

        if (_cfg.MicPassthrough)
            _audio.SetMicPassthrough(true, _cfg.MicDeviceId, _cfg.SecondaryDeviceId, _cfg.MicGain);
        _progressTimer.Start();
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
                _cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_configPath), JsonOpts);
        }
        catch { }

        if (_cfg == null || _cfg.Boards == null || _cfg.Boards.Count == 0)
        {
            var mainBoard = new BoardModel
            {
                Name = "Main Board",
                Sections = new List<SectionModel>
                {
                    new() { Name = "Reactions", Color = "#8B5CF6" },
                    new() { Name = "Voice & TTS", Color = "#C084FC" }
                }
            };
            _cfg = new AppConfig
            {
                ActiveBoardId = mainBoard.Id,
                Boards = new List<BoardModel> { mainBoard }
            };
            SaveConfig();
        }
        if (string.IsNullOrEmpty(_cfg.ActiveBoardId) || !_cfg.Boards.Any(b => b.Id == _cfg.ActiveBoardId))
            _cfg.ActiveBoardId = _cfg.Boards[0].Id;
    }

    private void SaveConfig()
    {
        try { File.WriteAllText(_configPath, JsonSerializer.Serialize(_cfg, JsonOpts)); } catch { }
    }

    private void SendToUi(object payload)
    {
        if (_web.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        if (InvokeRequired) BeginInvoke(() => _web.CoreWebView2?.PostWebMessageAsJson(json));
        else _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void PushFullState(string toast = null, bool isError = false)
    {
        SendToUi(new
        {
            type = "state",
            config = _cfg,
            outputs = _audio.GetOutputDevices(),
            inputs = _audio.GetInputDevices(),
            passthroughActive = _audio.IsPassthroughActive,
            recording = _audio.IsRecording,
            liveActive = _audio.IsLiveVoiceActive,
            liveStatus = _liveStatus,
            toast,
            isError
        });
    }

    private async Task HandleUiMessageAsync(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string cmd = root.GetProperty("cmd").GetString();

            switch (cmd)
            {
                case "init":
                case "refreshDevices":
                    PushFullState();
                    break;

                case "setSuppressHotkeys":
                    _suppressHotkeys = root.GetProperty("value").GetBoolean();
                    break;

                case "saveConfig":
                    _cfg = JsonSerializer.Deserialize<AppConfig>(root.GetProperty("config").GetRawText(), JsonOpts);
                    SaveConfig();
                    RebuildHotkeyMap();
                    if (_audio.IsLiveVoiceActive)
                    {
                        _audio.UpdateLiveVoiceSettings(_cfg.LiveVoiceMode, _cfg.LiveVoiceThreshold, _cfg.LiveVoiceSilenceMs);
                    }
                    else if (_cfg.MicPassthrough)
                    {
                        var err = _audio.SetMicPassthrough(true, _cfg.MicDeviceId, _cfg.SecondaryDeviceId, _cfg.MicGain);
                        if (err != null) { _cfg.MicPassthrough = false; SaveConfig(); PushFullState(err, true); break; }
                    }
                    else
                    {
                        _audio.StopMicPassthrough();
                    }
                    PushFullState();
                    break;

                case "toggleLiveVoice":
                    if (_audio.IsLiveVoiceActive) StopLiveVoicePipeline();
                    else StartLiveVoicePipeline();
                    break;

                case "replayLiveClip":
                    {
                        string clipId = root.GetProperty("clipId").GetString();
                        if (_liveClips.TryGetValue(clipId, out var clip) && File.Exists(clip.filePath))
                            PlayLiveAudioFile(clip.filePath, forceMonitor: true);
                        break;
                    }

                case "saveLiveClip":
                    {
                        string clipId = root.GetProperty("clipId").GetString();
                        string sectionId = root.GetProperty("sectionId").GetString();
                        if (_liveClips.TryGetValue(clipId, out var clip) && File.Exists(clip.filePath))
                        {
                            var sec = FindSection(sectionId) ?? GetActiveBoard()?.Sections.FirstOrDefault();
                            if (sec != null)
                            {
                                string dest = Path.Combine(_soundsDir, $"live_{Guid.NewGuid():N}.mp3");
                                File.Copy(clip.filePath, dest, true);
                                string name = clip.text.Length > 22 ? clip.text[..22] + "…" : clip.text;
                                sec.Pads.Add(new SoundPadModel
                                {
                                    Name = name,
                                    FilePath = dest,
                                    DurationSec = _audio.GetDuration(dest)
                                });
                                SaveConfig();
                                PushFullState($"Saved \"{name}\" to soundboard!");
                            }
                        }
                        break;
                    }

                case "playPad":
                    PlayPadById(root.GetProperty("padId").GetString());
                    break;

                case "stopAll":
                    _audio.StopAll();
                    break;

                case "pickAudioFiles":
                    {
                        string sectionId = root.GetProperty("sectionId").GetString();
                        using var dlg = new OpenFileDialog
                        {
                            Multiselect = true,
                            Title = "Add Audio Files to VoidBoard",
                            Filter = "Audio Files|*.mp3;*.wav;*.ogg;*.m4a;*.wma;*.aiff;*.flac|All Files|*.*"
                        };
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                        {
                            var sec = FindSection(sectionId);
                            if (sec != null)
                            {
                                foreach (var file in dlg.FileNames)
                                {
                                    string ext = Path.GetExtension(file);
                                    string dest = Path.Combine(_soundsDir, $"{Guid.NewGuid():N}{ext}");
                                    File.Copy(file, dest, true);
                                    sec.Pads.Add(new SoundPadModel
                                    {
                                        Name = Path.GetFileNameWithoutExtension(file),
                                        FilePath = dest,
                                        DurationSec = _audio.GetDuration(dest)
                                    });
                                }
                                SaveConfig();
                                RebuildHotkeyMap();
                                PushFullState($"Added {dlg.FileNames.Length} sound(s).");
                            }
                        }
                        break;
                    }

                case "addPoolFiles":
                    {
                        string padId = root.GetProperty("padId").GetString();
                        var pad = FindPad(padId);
                        if (pad == null) break;
                        using var dlg = new OpenFileDialog
                        {
                            Multiselect = true,
                            Title = "Add Randomizer Pool Clips",
                            Filter = "Audio Files|*.mp3;*.wav;*.m4a;*.wma|All Files|*.*"
                        };
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                        {
                            if (pad.PoolPaths.Count == 0 && !string.IsNullOrEmpty(pad.FilePath))
                                pad.PoolPaths.Add(pad.FilePath);
                            foreach (var file in dlg.FileNames)
                            {
                                string dest = Path.Combine(_soundsDir, $"{Guid.NewGuid():N}{Path.GetExtension(file)}");
                                File.Copy(file, dest, true);
                                pad.PoolPaths.Add(dest);
                            }
                            SaveConfig();
                            PushFullState($"Pool now has {pad.PoolPaths.Count} clips.");
                        }
                        break;
                    }

                case "startRecord":
                    {
                        string mode = root.GetProperty("mode").GetString();
                        string micId = root.GetProperty("micId").GetString();
                        string sysId = root.GetProperty("sysId").GetString();
                        var err = _audio.StartRecording(mode, micId, sysId, _tempDir);
                        if (err != null) PushFullState(err, true);
                        else SendToUi(new { type = "recordState", recording = true });
                        break;
                    }

                case "stopRecord":
                    {
                        string name = root.GetProperty("name").GetString();
                        string sectionId = root.GetProperty("sectionId").GetString();
                        string finalPath = Path.Combine(_soundsDir, $"rec_{Guid.NewGuid():N}.wav");
                        var (ok, err) = _audio.StopRecordingAndSave(finalPath);
                        SendToUi(new { type = "recordState", recording = false });
                        if (!ok) { PushFullState(err, true); break; }

                        var sec = FindSection(sectionId) ?? GetActiveBoard()?.Sections.FirstOrDefault();
                        if (sec != null)
                        {
                            sec.Pads.Add(new SoundPadModel
                            {
                                Name = string.IsNullOrWhiteSpace(name) ? $"Clip {DateTime.Now:HH:mm:ss}" : name.Trim(),
                                FilePath = finalPath,
                                DurationSec = _audio.GetDuration(finalPath)
                            });
                            SaveConfig();
                            PushFullState("Recording saved to board!");
                        }
                        break;
                    }

                case "fishTts":
                    {
                        string text = root.GetProperty("text").GetString();
                        string refId = root.TryGetProperty("referenceId", out var rEl) ? rEl.GetString() : "";
                        string model = root.TryGetProperty("model", out var mEl) ? mEl.GetString() : _cfg.FishModel;
                        float speed = root.TryGetProperty("speed", out var sEl) ? sEl.GetSingle() : 1.0f;
                        bool saveToPad = root.GetProperty("saveToPad").GetBoolean();
                        string padName = root.TryGetProperty("padName", out var nEl) ? nEl.GetString() : "";
                        string sectionId = root.TryGetProperty("sectionId", out var secEl) ? secEl.GetString() : "";
                        await RunFishTtsAsync(text, refId, model, speed, saveToPad, padName, sectionId);
                        break;
                    }

                case "exportBoard":
                    ExportActiveBoard();
                    break;

                case "importBoard":
                    ImportBoardZip();
                    break;
            }
        }
        catch (Exception ex)
        {
            PushFullState($"Error: {ex.Message}", true);
        }
    }

    // --- LIVE FISH AUDIO MIC -> ASR -> TTS PIPELINE ---
    private void StartLiveVoicePipeline()
    {
        if (string.IsNullOrWhiteSpace(_cfg.FishApiKey))
        {
            PushFullState("Paste your Fish Audio API key first.", true);
            return;
        }

        // Mute raw mic passthrough so real voice does not bleed into Discord/VB-Cable
        _audio.StopMicPassthrough();
        _pttHeldVk = 0;

        var err = _audio.StartLiveVoice(
            _cfg.MicDeviceId,
            _cfg.LiveVoiceMode,
            _cfg.LiveVoiceThreshold,
            _cfg.LiveVoiceSilenceMs,
            wavBytes => _ = ProcessLiveUtteranceAsync(wavBytes));

        if (err != null)
        {
            _liveStatus = "off";
            PushFullState(err, true);
            return;
        }

        _liveStatus = _cfg.LiveVoiceMode == "ptt" ? "ready (hold PTT)" : "listening";
        PushFullState(_cfg.LiveVoiceMode == "ptt"
            ? $"Live Voice ON — hold {_cfg.LiveVoicePttKey} to talk!"
            : "Live Voice ON — speak naturally!");
    }

    private void StopLiveVoicePipeline()
    {
        _pttHeldVk = 0;
        _audio.StopLiveVoice();
        _liveStatus = "off";

        if (_cfg.MicPassthrough)
            _audio.SetMicPassthrough(true, _cfg.MicDeviceId, _cfg.SecondaryDeviceId, _cfg.MicGain);

        PushFullState("Live Voice stopped.");
    }

    private async Task ProcessLiveUtteranceAsync(byte[] wavBytes)
    {
        try
        {
            _liveStatus = "transcribing...";
            var (text, asrErr) = await TranscribeFishAsrAsync(wavBytes);
            if (asrErr != null)
            {
                _liveStatus = _audio.IsLiveVoiceActive ? "listening" : "off";
                PushFullState(asrErr, true);
                return;
            }

            text = Regex.Replace(text ?? "", @"<\|speaker:\d+\|>", "").Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                _liveStatus = _audio.IsLiveVoiceActive ? (_cfg.LiveVoiceMode == "ptt" ? "ready (hold PTT)" : "listening") : "off";
                return;
            }

            _liveStatus = "synthesizing...";
            var (mp3Bytes, ttsErr) = await GenerateFishTtsBytesAsync(
                text,
                _cfg.LiveVoiceRefId,
                _cfg.FishModel,
                _cfg.LiveVoiceSpeed);

            if (ttsErr != null)
            {
                _liveStatus = _audio.IsLiveVoiceActive ? "listening" : "off";
                PushFullState(ttsErr, true);
                return;
            }

            string clipId = Guid.NewGuid().ToString("N")[..8];
            string mp3Path = Path.Combine(_tempDir, $"live_tts_{clipId}.mp3");
            await File.WriteAllBytesAsync(mp3Path, mp3Bytes);

            lock (_liveClips)
            {
                _liveClips[clipId] = (text, mp3Path);
                _liveClipOrder.Enqueue(clipId);
                while (_liveClipOrder.Count > 8)
                {
                    string oldId = _liveClipOrder.Dequeue();
                    if (_liveClips.Remove(oldId, out var oldClip))
                        try { if (File.Exists(oldClip.filePath)) File.Delete(oldClip.filePath); } catch { }
                }
            }

            SendToUi(new { type = "liveTranscript", id = clipId, text, time = DateTime.Now.ToString("HH:mm:ss") });

            // Play live sentences sequentially so they never overlap each other
            await _livePlayLock.WaitAsync();
            try
            {
                _liveStatus = "speaking";
                await PlayLiveAudioFileAsync(mp3Path, forceMonitor: false);
            }
            finally
            {
                _livePlayLock.Release();
                _liveStatus = _audio.IsLiveVoiceActive
                    ? (_cfg.LiveVoiceMode == "ptt" ? "ready (hold PTT)" : "listening")
                    : "off";
            }
        }
        catch (Exception ex)
        {
            _liveStatus = _audio.IsLiveVoiceActive ? "listening" : "off";
            PushFullState($"Live Voice error: {ex.Message}", true);
        }
    }

    private PlayOptions BuildLivePlayOptions(string mp3Path, bool forceMonitor)
    {
        bool hasSecondary = !string.IsNullOrWhiteSpace(_cfg.SecondaryDeviceId) && _cfg.SecondaryDeviceId != "none";
        bool usePrimary = forceMonitor || _cfg.LiveVoiceMonitorSelf || !hasSecondary;

        return new PlayOptions
        {
            PadId = "live_voice",
            FilePath = mp3Path,
            Volume = 1.0f,
            Mode = "overlap",
            PrimaryDeviceId = usePrimary ? _cfg.PrimaryDeviceId : "none",
            SecondaryDeviceId = _cfg.SecondaryDeviceId,
            PrimaryVolume = usePrimary ? _cfg.PrimaryVolume : 0f,
            SecondaryVolume = _cfg.SecondaryVolume
        };
    }

    private void PlayLiveAudioFile(string mp3Path, bool forceMonitor) =>
        _audio.Play(BuildLivePlayOptions(mp3Path, forceMonitor));

    private Task<string> PlayLiveAudioFileAsync(string mp3Path, bool forceMonitor) =>
        _audio.PlayAndWaitAsync(BuildLivePlayOptions(mp3Path, forceMonitor));

    private async Task<(string text, string error)> TranscribeFishAsrAsync(byte[] wavBytes)
    {
        using var form = new MultipartFormDataContent();
        var audioPart = new ByteArrayContent(wavBytes);
        audioPart.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audioPart, "audio", "speech.wav");
        form.Add(new StringContent("true"), "ignore_timestamps");
        form.Add(new StringContent("false"), "diarize");
        form.Add(new StringContent(_cfg.LiveVoiceKeepEmotions ? "true" : "false"), "tag_audio_events");
        if (!string.IsNullOrWhiteSpace(_cfg.LiveVoiceLanguage))
            form.Add(new StringContent(_cfg.LiveVoiceLanguage.Trim()), "language");

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.fish.audio/v1/asr");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _cfg.FishApiKey.Trim());
        req.Headers.Add("model", "transcribe-2-pro");
        req.Content = form;

        using var resp = await _http.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            return (null, $"Fish ASR {(int)resp.StatusCode}: {body[..Math.Min(120, body.Length)]}");

        using var doc = JsonDocument.Parse(body);
        string text = doc.RootElement.TryGetProperty("text", out var tEl) ? tEl.GetString() : "";
        return (text, null);
    }

    private async Task<(byte[] mp3, string error)> GenerateFishTtsBytesAsync(string text, string referenceId, string model, float speed)
    {
        var body = new Dictionary<string, object>
        {
            ["text"] = text,
            ["format"] = "mp3",
            ["latency"] = "balanced",
            ["prosody"] = new { speed = Math.Clamp(speed, 0.5f, 2.0f) }
        };
        if (!string.IsNullOrWhiteSpace(referenceId))
            body["reference_id"] = referenceId.Trim();

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.fish.audio/v1/tts");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _cfg.FishApiKey.Trim());
        req.Headers.Add("model", string.IsNullOrWhiteSpace(model) ? "s3-pro-free" : model.Trim());
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await resp.Content.ReadAsStringAsync();
            return (null, $"Fish TTS {(int)resp.StatusCode}: {errBody[..Math.Min(120, errBody.Length)]}");
        }

        return (await resp.Content.ReadAsByteArrayAsync(), null);
    }

    private async Task RunFishTtsAsync(string text, string referenceId, string model, float speed, bool saveToPad, string padName, string sectionId)
    {
        if (string.IsNullOrWhiteSpace(_cfg.FishApiKey))
        {
            SendToUi(new { type = "ttsDone" });
            PushFullState("Add your Fish Audio API key first.", true);
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            SendToUi(new { type = "ttsDone" });
            PushFullState("Enter some text to speak.", true);
            return;
        }

        try
        {
            var (mp3, err) = await GenerateFishTtsBytesAsync(text, referenceId, model, speed);
            if (err != null)
            {
                SendToUi(new { type = "ttsDone" });
                PushFullState(err, true);
                return;
            }

            string outPath = saveToPad
                ? Path.Combine(_soundsDir, $"tts_{Guid.NewGuid():N}.mp3")
                : Path.Combine(_tempDir, $"tts_live_{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(outPath, mp3);

            if (saveToPad)
            {
                var sec = FindSection(sectionId) ?? GetActiveBoard()?.Sections.FirstOrDefault();
                if (sec != null)
                {
                    string cleanName = string.IsNullOrWhiteSpace(padName)
                        ? (text.Length > 22 ? text[..22] + "…" : text)
                        : padName.Trim();
                    var pad = new SoundPadModel
                    {
                        Name = cleanName,
                        FilePath = outPath,
                        DurationSec = _audio.GetDuration(outPath)
                    };
                    sec.Pads.Add(pad);
                    SaveConfig();
                    PlayPadModel(pad);
                    SendToUi(new { type = "ttsDone" });
                    PushFullState("TTS saved to pad & playing!");
                    return;
                }
            }

            _audio.Play(new PlayOptions
            {
                PadId = "tts_live",
                FilePath = outPath,
                Volume = 1.0f,
                Mode = "restart",
                PrimaryDeviceId = _cfg.PrimaryDeviceId,
                SecondaryDeviceId = _cfg.SecondaryDeviceId,
                PrimaryVolume = _cfg.PrimaryVolume,
                SecondaryVolume = _cfg.SecondaryVolume
            });
            SendToUi(new { type = "ttsDone" });
            PushFullState("Playing Fish Audio TTS...");
        }
        catch (Exception ex)
        {
            SendToUi(new { type = "ttsDone" });
            PushFullState($"Fish Audio failed: {ex.Message}", true);
        }
    }

    private void ExportActiveBoard()
    {
        var board = GetActiveBoard();
        if (board == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = "Export Board Pack",
            FileName = $"{board.Name.Replace(" ", "_")}.zip",
            Filter = "VoidBoard Pack (*.zip)|*.zip"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
        var clone = JsonSerializer.Deserialize<BoardModel>(JsonSerializer.Serialize(board, JsonOpts), JsonOpts);

        using var zip = ZipFile.Open(dlg.FileName, ZipArchiveMode.Create);
        var added = new HashSet<string>();
        foreach (var sec in clone.Sections)
        {
            foreach (var pad in sec.Pads)
            {
                if (File.Exists(pad.FilePath))
                {
                    string fn = Path.GetFileName(pad.FilePath);
                    if (added.Add(fn)) zip.CreateEntryFromFile(pad.FilePath, $"sounds/{fn}");
                    pad.FilePath = fn;
                }
                for (int i = 0; i < pad.PoolPaths.Count; i++)
                {
                    if (File.Exists(pad.PoolPaths[i]))
                    {
                        string fn = Path.GetFileName(pad.PoolPaths[i]);
                        if (added.Add(fn)) zip.CreateEntryFromFile(pad.PoolPaths[i], $"sounds/{fn}");
                        pad.PoolPaths[i] = fn;
                    }
                }
            }
        }
        var meta = zip.CreateEntry("board.json");
        using var sw = new StreamWriter(meta.Open());
        sw.Write(JsonSerializer.Serialize(clone, JsonOpts));
        PushFullState("Board exported successfully!");
    }

    private void ImportBoardZip()
    {
        using var dlg = new OpenFileDialog { Title = "Import VoidBoard Pack", Filter = "VoidBoard Pack (*.zip)|*.zip" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        using var zip = ZipFile.OpenRead(dlg.FileName);
        var meta = zip.GetEntry("board.json");
        if (meta == null) { PushFullState("Invalid pack (missing board.json).", true); return; }

        using var sr = new StreamReader(meta.Open());
        var board = JsonSerializer.Deserialize<BoardModel>(sr.ReadToEnd(), JsonOpts);
        board.Id = Guid.NewGuid().ToString("N")[..8];

        var fileMap = new Dictionary<string, string>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("sounds/") && !string.IsNullOrEmpty(e.Name)))
        {
            string dest = Path.Combine(_soundsDir, $"{Guid.NewGuid():N}{Path.GetExtension(entry.Name)}");
            entry.ExtractToFile(dest, true);
            fileMap[entry.Name] = dest;
        }

        foreach (var sec in board.Sections)
        {
            sec.Id = Guid.NewGuid().ToString("N")[..8];
            foreach (var pad in sec.Pads)
            {
                pad.Id = Guid.NewGuid().ToString("N")[..8];
                if (fileMap.TryGetValue(pad.FilePath, out var mapped)) pad.FilePath = mapped;
                for (int i = 0; i < pad.PoolPaths.Count; i++)
                    if (fileMap.TryGetValue(pad.PoolPaths[i], out var mp)) pad.PoolPaths[i] = mp;
            }
        }

        _cfg.Boards.Add(board);
        _cfg.ActiveBoardId = board.Id;
        SaveConfig();
        RebuildHotkeyMap();
        PushFullState($"Imported board \"{board.Name}\"!");
    }

    private BoardModel GetActiveBoard() => _cfg.Boards.FirstOrDefault(b => b.Id == _cfg.ActiveBoardId);

    private SectionModel FindSection(string id)
    {
        foreach (var b in _cfg.Boards)
            foreach (var s in b.Sections)
                if (s.Id == id) return s;
        return null;
    }

    private SoundPadModel FindPad(string id)
    {
        foreach (var b in _cfg.Boards)
            foreach (var s in b.Sections)
                foreach (var p in s.Pads)
                    if (p.Id == id) return p;
        return null;
    }

    private void PlayPadById(string padId)
    {
        var pad = FindPad(padId);
        if (pad != null) PlayPadModel(pad);
    }

    private void PlayPadModel(SoundPadModel pad)
    {
        string path = pad.FilePath;
        if (pad.PoolPaths != null && pad.PoolPaths.Count > 1)
        {
            int last = _lastPoolIndex.TryGetValue(pad.Id, out var li) ? li : -1;
            int idx;
            do { idx = _rng.Next(pad.PoolPaths.Count); } while (idx == last && pad.PoolPaths.Count > 1);
            _lastPoolIndex[pad.Id] = idx;
            path = pad.PoolPaths[idx];
        }

        var err = _audio.Play(new PlayOptions
        {
            PadId = pad.Id,
            FilePath = path,
            Volume = pad.Volume,
            Pitch = pad.Pitch,
            StartSec = pad.StartSec,
            EndSec = pad.EndSec,
            Mode = pad.Mode,
            PrimaryDeviceId = _cfg.PrimaryDeviceId,
            SecondaryDeviceId = _cfg.SecondaryDeviceId,
            PrimaryVolume = _cfg.PrimaryVolume,
            SecondaryVolume = _cfg.SecondaryVolume
        });
        if (err != null) PushFullState(err, true);
    }

    // --- GLOBAL LOW-LEVEL KEYBOARD HOOK (ANY KEY, NUMPAD, PTT, NON-BLOCKING) ---
    private void InstallKeyboardHook()
    {
        UninstallKeyboardHook();
        _hookProc = KeyboardHookCallback;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
    }

    private void UninstallKeyboardHook()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private void RebuildHotkeyMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_cfg.PanicHotkey))
            map[_cfg.PanicHotkey.Trim()] = "panic";

        foreach (var b in _cfg.Boards)
        {
            if (!string.IsNullOrWhiteSpace(b.Hotkey))
                map[b.Hotkey.Trim()] = $"board:{b.Id}";

            if (b.Id == _cfg.ActiveBoardId)
            {
                foreach (var s in b.Sections)
                    foreach (var p in s.Pads)
                        if (!string.IsNullOrWhiteSpace(p.Hotkey))
                            map[p.Hotkey.Trim()] = $"pad:{p.Id}";
            }
        }

        _hotkeyMap = map;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

            if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
            {
                _heldVks.Remove(kb.vkCode);
                if (_pttHeldVk != 0 && kb.vkCode == _pttHeldVk)
                {
                    _pttHeldVk = 0;
                    _audio.SetPttHeld(false);
                }
            }
            else if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && !_suppressHotkeys)
            {
                if (_heldVks.Add(kb.vkCode))
                {
                    bool extended = (kb.flags & 0x01) != 0;
                    string keyName = MapVkToKeyName(kb.vkCode, extended);
                    if (keyName != null)
                    {
                        var sb = new StringBuilder();
                        if ((GetAsyncKeyState(0x11) & 0x8000) != 0) sb.Append("Ctrl+");
                        if ((GetAsyncKeyState(0x12) & 0x8000) != 0) sb.Append("Alt+");
                        if ((GetAsyncKeyState(0x10) & 0x8000) != 0) sb.Append("Shift+");
                        sb.Append(keyName);
                        string combo = sb.ToString();

                        // Live Voice Push-to-Talk check
                        if (_audio.IsLiveVoiceActive &&
                            _cfg.LiveVoiceMode == "ptt" &&
                            !string.IsNullOrWhiteSpace(_cfg.LiveVoicePttKey) &&
                            combo.Equals(_cfg.LiveVoicePttKey.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            _pttHeldVk = kb.vkCode;
                            _audio.SetPttHeld(true);
                            return CallNextHookEx(_hookId, nCode, wParam, lParam);
                        }

                        if (_cfg.HotkeysEnabled && _hotkeyMap.TryGetValue(combo, out var action))
                        {
                            BeginInvoke(() => ExecuteHotkeyAction(action));
                        }
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void ExecuteHotkeyAction(string action)
    {
        if (action == "panic")
        {
            _audio.StopAll();
        }
        else if (action.StartsWith("pad:"))
        {
            PlayPadById(action[4..]);
        }
        else if (action.StartsWith("board:"))
        {
            _cfg.ActiveBoardId = action[6..];
            SaveConfig();
            RebuildHotkeyMap();
            PushFullState($"Switched to {GetActiveBoard()?.Name}");
        }
    }

    private static string MapVkToKeyName(uint vk, bool extended)
    {
        if (vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5)
            return null;

        if (vk is >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x30 and <= 0x39) return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return $"F{vk - 0x6F}";
        if (vk is >= 0x60 and <= 0x69) return $"Numpad{vk - 0x60}";

        if (!extended)
        {
            switch (vk)
            {
                case 0x2D: return "Numpad0";
                case 0x23: return "Numpad1";
                case 0x28: return "Numpad2";
                case 0x22: return "Numpad3";
                case 0x25: return "Numpad4";
                case 0x0C: return "Numpad5";
                case 0x27: return "Numpad6";
                case 0x24: return "Numpad7";
                case 0x26: return "Numpad8";
                case 0x21: return "Numpad9";
                case 0x2E: return "Numpad.";
                case 0x0D: return "Enter";
            }
        }

        return vk switch
        {
            0x0D => "NumpadEnter",
            0x6A => "Numpad*",
            0x6B => "Numpad+",
            0x6D => "Numpad-",
            0x6E => "Numpad.",
            0x6F => "Numpad/",
            0x20 => "Space",
            0x09 => "Tab",
            0x08 => "Backspace",
            0x14 => "CapsLock",
            0x1B => "Escape",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            0x2C => "PrintScreen",
            0x91 => "ScrollLock",
            0x13 => "Pause",
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            0xBA => ";",
            0xDE => "'",
            0xBC => ",",
            0xBE => ".",
            0xBF => "/",
            _ => null
        };
    }

    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
