using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ScreenRecorderLib;
using InstantReplay.Models;
using InstantReplay.Services;

namespace InstantReplay.Core;

public sealed class ReplayEngine : IDisposable
{
    public const int SaveOk = 0;
    public const int SaveFailed = -1;
    public const int SaveNotEnoughData = -30;
    public const int SaveLowMemory = -31;
    public const int SavePending = -999;

    private const int CaptureClientArea = 1 << 0;
    private const int CaptureCursor = 1 << 1;
    private const int CaptureBorder = 1 << 2;
    private const int ApplicationLocalAudio = 1 << 6;
    private const int SpecificWindow = 1 << 7;
    private const int PreferenceHardware = 1 << 10;
    private const int PreferencePreferIGpu = 1 << 11;

    private readonly object _opLock = new();
    private readonly object _startLock = new();
    private Recorder? _recorder;
    private FragmentedMp4ReplayStream? _ring;
    private StartConfig? _config;
    private readonly Dictionary<ulong, SaveJob> _saveJobs = new();
    private readonly List<FragmentedMp4ReplayStream> _retiredStreams = new();
    private FragmentedMp4ReplayStream? _fallbackRing;
    private long _fallbackRetiredUtcTicks;
    private ulong _nextJobId;

    private volatile bool _hasError;
    private volatile bool _isBuffering;
    private volatile bool _paused;
    private volatile bool _stopping;
    private long _framesEncoded;
    private long _framesDropped;
    private long _audioFrames;
    private long _audioEvents;
    private long _audioGotFrames;
    private long _lastFrameTimestamp;
    private long _healthHeartbeat;
    private int _hardwareFailureCount;
    private int _lastConfiguredPreference = int.MinValue;
    private volatile bool _hardwareEncoderActive;
    private volatile bool _hardwareFallbackLogged;

    public ReplayEngine()
    {
    }

    public static bool DxgiDuplicationSupported()
    {
        try { return Recorder.GetDisplays().Count > 0 || System.Windows.Forms.Screen.AllScreens.Length > 0; }
        catch { return false; }
    }

    public static string LastStartError { get; private set; } = "";

    public static string GetLastErrorMessage() => LastStartError;

    public bool Initialize()
    {
        lock (_opLock) { return true; }
    }

    public bool StartBuffering(int monitorIndex, int ringSeconds, int fps, int bitrateKbps,
        bool captureAudio, int preference, CaptureMethod method = CaptureMethod.Dxgi,
        bool captureMic = false, string? micDevice = null, IntPtr targetWindow = default, uint captureOptions = 11,
        int outputWidthCap = 3840, int outputHeightCap = 2160, int encoderOptions = 0,
        int canvasWidth = 0, int canvasHeight = 0)
    {
        StartConfig config;
        lock (_opLock)
        {
            if (_recorder != null && _isBuffering && !_hasError) return true;

            int requestedPreference = preference | encoderOptions;
            if (_lastConfiguredPreference != requestedPreference)
            {
                // The user changed encoder settings: give hardware encoding another chance.
                Interlocked.Exchange(ref _hardwareFailureCount, 0);
                _hardwareFallbackLogged = false;
                _lastConfiguredPreference = requestedPreference;
            }

            config = new StartConfig
            {
                MonitorIndex = monitorIndex,
                RingSeconds = Math.Max(1, ringSeconds),
                Fps = Compat.Clamp(fps, 15, 240),
                BitrateKbps = Math.Max(1, bitrateKbps),
                CaptureAudio = captureAudio,
                Preference = requestedPreference,
                Method = method,
                CaptureMic = captureMic,
                MicDevice = (micDevice ?? "").Trim(),
                TargetWindow = targetWindow,
                CaptureOptions = captureOptions,
                OutputWidthCap = Math.Max(0, outputWidthCap),
                OutputHeightCap = Math.Max(0, outputHeightCap),
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
            };
        }

        return StartCore(config);
    }

    private bool StartCore(StartConfig config)
    {
        // Serialize start/restarts without holding _opLock while ScreenRecorderLib
        // stops or disposes; UI status polls need _opLock to stay responsive.
        lock (_startLock)
        {
            if ((config.Preference & PreferenceHardware) != 0 &&
                Volatile.Read(ref _hardwareFailureCount) >= 1)
            {
                config = config with
                {
                    Preference = (config.Preference & ~(PreferenceHardware | (1 << 11) | (0x3 << 15))) |
                                 (0x2 << 15) | (int)EncoderPreference.MfSoftware,
                };
                if (!_hardwareFallbackLogged)
                {
                    Logger.Warn("[Encoder] Hardware encoder failed repeatedly; using software H.264 for this session.");
                    _hardwareFallbackLogged = true;
                }
            }

            _hardwareEncoderActive = (config.Preference & PreferenceHardware) != 0;
            StopCore();

            lock (_opLock)
            {
                LastStartError = "";
                _hasError = false;
                _stopping = false;
                _config = config;
            }

            try
            {
                var sources = BuildRecordingSources(config, out string? sourceError);
                if (sources.Count == 0 || !string.IsNullOrEmpty(sourceError))
                {
                    LastStartError = sourceError ?? "No capture source is available.";
                    _hasError = true;
                    Logger.Error($"[Engine] {LastStartError}");
                    return false;
                }

                var options = BuildOptions(config, sources);
                long byteBudget = Math.Min(2L * 1024 * 1024 * 1024,
                    Math.Max(96L * 1024 * 1024, (long)config.BitrateKbps * 125 * config.RingSeconds * 2));
                var ring = new FragmentedMp4ReplayStream(config.RingSeconds, byteBudget);
                var recorder = Recorder.CreateRecorder(options);
                if (recorder == null)
                {
                    ring.Dispose();
                    LastStartError = "ScreenRecorderLib could not create a recorder.";
                    _hasError = true;
                    Logger.Error($"[Engine] {LastStartError}");
                    return false;
                }

                WireEvents(recorder);
                recorder.Record(ring);

                lock (_opLock)
                {
                    _recorder = recorder;
                    _ring = ring;
                    _isBuffering = true;
                    _paused = false;
                    Interlocked.Increment(ref _healthHeartbeat);
                }

                string codec = CodecName(config.Preference);
                string sourceName = config.Method == CaptureMethod.Wgc && config.TargetWindow != IntPtr.Zero
                    ? "WGC window capture"
                    : config.Method == CaptureMethod.Dxgi ? "DXGI display capture" : "WGC display capture";
                Logger.Info($"[Engine] Buffering started: {sourceName}, {codec}, {config.Fps} fps, " +
                            $"{config.RingSeconds}s ring, bitrate {config.BitrateKbps} kbps, " +
                            $"system audio={(config.CaptureAudio ? "on" : "off")}, " +
                            $"mic={(config.CaptureMic ? (config.MicDevice.Length > 0 ? config.MicDevice : "default") : "off")}.");
                return true;
            }
            catch (Exception ex)
            {
                LastStartError = ex.Message;
                _hasError = true;
                Logger.Error("[Engine] Buffering could not start", ex);
                return false;
            }
        }
    }

    private static List<RecordingSourceBase> BuildRecordingSources(StartConfig config, out string? error)
    {
        error = null;
        var sources = new List<RecordingSourceBase>();
        bool cursor = (config.CaptureOptions & CaptureCursor) != 0;
        bool border = (config.CaptureOptions & CaptureBorder) != 0;

        if (config.Method == CaptureMethod.Wgc && config.TargetWindow != IntPtr.Zero)
        {
            var window = new WindowRecordingSource(config.TargetWindow)
            {
                IsCursorCaptureEnabled = cursor,
                IsBorderRequired = border,
            };
            sources.Add(window);
            return sources;
        }

        string? deviceName = DisplayDeviceName(config.MonitorIndex);
        if (string.IsNullOrEmpty(deviceName))
        {
            error = $"Display {config.MonitorIndex + 1} is not available.";
            return sources;
        }

        sources.Add(new DisplayRecordingSource(deviceName)
        {
            RecorderApi = config.Method == CaptureMethod.Dxgi
                ? RecorderApi.DesktopDuplication
                : RecorderApi.WindowsGraphicsCapture,
            IsCursorCaptureEnabled = cursor,
            IsBorderRequired = false,
        });
        return sources;
    }

    private static RecorderOptions BuildOptions(StartConfig config, List<RecordingSourceBase> sources)
    {
        bool cursor = (config.CaptureOptions & CaptureCursor) != 0;
        var defaults = RecorderOptions.Default;
        var options = new RecorderOptions
        {
            LogOptions = new LogOptions
            {
                IsLogEnabled = false,
                LogSeverityLevel = LogLevel.Error,
                LogFilePath = defaults.LogOptions?.LogFilePath ?? "",
            },
            SnapshotOptions = new SnapshotOptions
            {
                SnapshotsWithVideo = false,
                SnapshotsIntervalMillis = defaults.SnapshotOptions?.SnapshotsIntervalMillis ?? 1000,
                SnapshotsDirectory = defaults.SnapshotOptions?.SnapshotsDirectory ?? "",
                SnapshotFormat = defaults.SnapshotOptions?.SnapshotFormat ?? ImageFormat.PNG,
            },
            OverlayOptions = new OverLayOptions(),
            MouseOptions = new MouseOptions
            {
                // ScreenRecorderLib draws the cursor through MouseOptions; the
                // per-source IsCursorCaptureEnabled flag alone is not enough for
                // DXGI display capture.
                IsMousePointerEnabled = cursor,
                IsMouseClicksDetected = false,
                MouseClickDetectionMode = MouseDetectionMode.Polling,
            },
            AudioOptions = new AudioOptions(),
            OutputOptions = new OutputOptions
            {
                RecorderMode = RecorderMode.Video,
                Stretch = StretchMode.Uniform,
                IsVideoCaptureEnabled = true,
            },
            SourceOptions = new SourceOptions
            {
                RecordingSources = sources,
            },
            VideoEncoderOptions = new VideoEncoderOptions(),
        };

        int codecBits = (config.Preference >> 15) & 0x3;
        int qualityIndex = Compat.Clamp((config.Preference >> 12) & 0x7, 0, 6);
        bool hardware = (config.Preference & PreferenceHardware) != 0;

        var video = options.VideoEncoderOptions;
        video.IsFragmentedMp4Enabled = true;
        video.IsMp4FastStartEnabled = false;
        video.IsHardwareEncodingEnabled = hardware;
        video.IsLowLatencyEnabled = true;
        video.IsThrottlingDisabled = false;
        video.IsFixedFramerate = true;
        video.Framerate = config.Fps;
        video.Bitrate = config.BitrateKbps * 1000;
        video.Quality = 55 + qualityIndex * 5;

        if (codecBits == 1)
        {
            video.Encoder = new H265VideoEncoder { BitrateMode = H265BitrateControlMode.CBR };
        }
        else
        {
            if (codecBits == 3)
                Logger.Warn("[Engine] AV1 is not exposed by ScreenRecorderLib; using H.264 instead.");
            video.Encoder = new H264VideoEncoder
            {
                BitrateMode = H264BitrateControlMode.UnconstrainedVBR,
                EncoderProfile = H264Profile.High,
            };
        }

        ApplyOutputSize(config, options.OutputOptions);
        ApplyAudio(config, options.AudioOptions);
        return options;
    }

    private static void ApplyOutputSize(StartConfig config, OutputOptions output)
    {
        if (config.OutputWidthCap <= 0 || config.OutputHeightCap <= 0) return;

        var screens = System.Windows.Forms.Screen.AllScreens;
        var screen = config.MonitorIndex >= 0 && config.MonitorIndex < screens.Length
            ? screens[config.MonitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen;
        if (screen == null) return;

        int sourceW = Math.Max(1, screen.Bounds.Width);
        int sourceH = Math.Max(1, screen.Bounds.Height);
        double scale = Math.Min(1.0,
            Math.Min(config.OutputWidthCap / (double)sourceW, config.OutputHeightCap / (double)sourceH));
        if (scale >= 0.999) return;

        output.OutputFrameSize = new ScreenSize(
            Math.Max(16, Math.Round(sourceW * scale)),
            Math.Max(16, Math.Round(sourceH * scale)));
    }

    private static void ApplyAudio(StartConfig config, AudioOptions audio)
    {
        bool appAudio = (config.CaptureOptions & ApplicationLocalAudio) != 0;
        // Per-process audio only makes sense when a specific window is being captured.
        // With display capture there is no target window, so fall back to system loopback;
        // otherwise enabling app-local audio silently disabled all audio.
        bool appAudioAvailable = appAudio && config.TargetWindow != IntPtr.Zero;
        bool systemAudio = config.CaptureAudio && !appAudioAvailable;
        audio.IsAudioEnabled = systemAudio || appAudioAvailable || config.CaptureMic;
        audio.Bitrate = AudioBitrateFromKbps(AudioBitrateKbps(config.CaptureOptions));
        audio.Channels = AudioChannels.Stereo;
        audio.MasterVolume = 1f;
        audio.AudioSources = new List<AudioSourceBase>();

        if (systemAudio)
        {
            var loopback = LoopbackAudioSource.Default;
            if (loopback != null)
            {
                audio.AudioSources.Add(loopback);
            }
            else
            {
                var device = Recorder.GetSystemAudioLoopbackDevices().FirstOrDefault();
                if (device != null && !string.IsNullOrEmpty(device.DeviceName))
                    audio.AudioSources.Add(new LoopbackAudioSource(device.DeviceName));
            }
        }

        if (config.CaptureMic)
        {
            audio.AudioSources.Add(BuildMicrophoneSource(config.MicDevice));
        }
        else if (appAudioAvailable)
        {
            int pid = ProcessIdFromWindow(config.TargetWindow);
            if (pid > 0) audio.AudioSources.Add(new ProcessAudioSource(pid));
        }

        Logger.Debug($"[Audio] sources={audio.AudioSources.Count}, enabled={audio.IsAudioEnabled}, " +
                     $"system={systemAudio}, app={appAudioAvailable}, mic={config.CaptureMic}");
    }

    private static AudioSourceBase BuildMicrophoneSource(string requested)
    {
        if (requested.Length > 0)
        {
            var match = Recorder.GetSystemAudioCaptureDevices().FirstOrDefault(d =>
                string.Equals(d.FriendlyName, requested, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.DeviceName, requested, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return new CaptureAudioSource(match.DeviceName) { ForceMono = false, InputDeviceMasterChannel = 0 };
        }

        return CaptureAudioSource.Default ?? new CaptureAudioSource();
    }

    private static ScreenRecorderLib.AudioBitrate AudioBitrateFromKbps(int kbps) => kbps switch
    {
        96 => ScreenRecorderLib.AudioBitrate.bitrate_96kbps,
        128 => ScreenRecorderLib.AudioBitrate.bitrate_128kbps,
        192 => ScreenRecorderLib.AudioBitrate.bitrate_192kbps,
        _ => ScreenRecorderLib.AudioBitrate.bitrate_160kbps,
    };

    private static int AudioBitrateKbps(uint options)
    {
        int index = (int)((options >> 8) & 0x3);
        return new[] { 96, 128, 160, 192 }[Math.Max(0, Math.Min(3, index))];
    }

    private static bool IsHardwareEncoderFailure(string message)
    {
        return message.IndexOf("hardware encoding", StringComparison.OrdinalIgnoreCase) >= 0 ||
               message.IndexOf("0xc00d36b5", StringComparison.OrdinalIgnoreCase) >= 0 ||
               message.IndexOf("video encoder", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string CodecName(int preference)
    {
        int codec = (preference >> 15) & 0x3;
        bool hardware = (preference & PreferenceHardware) != 0;
        return codec switch
        {
            1 => hardware ? "H.265/HEVC (hardware)" : "H.265/HEVC (software)",
            3 => "H.264/AV1 fallback",
            _ => hardware ? "H.264/AVC (hardware)" : "H.264/AVC (software)",
        };
    }

    private static string? DisplayDeviceName(int index)
    {
        try
        {
            var displays = Recorder.GetDisplays();
            if (index >= 0 && index < displays.Count && !string.IsNullOrEmpty(displays[index].DeviceName))
                return displays[index].DeviceName;

            var screens = System.Windows.Forms.Screen.AllScreens;
            if (index >= 0 && index < screens.Length) return screens[index].DeviceName;

            return displays.FirstOrDefault()?.DeviceName ?? screens.FirstOrDefault()?.DeviceName;
        }
        catch
        {
            return System.Windows.Forms.Screen.AllScreens.FirstOrDefault()?.DeviceName;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static int ProcessIdFromWindow(IntPtr window)
    {
        try
        {
            GetWindowThreadProcessId(window, out uint pid);
            return pid > 0 && pid <= int.MaxValue ? (int)pid : 0;
        }
        catch { return 0; }
    }

    private void WireEvents(Recorder recorder)
    {
        recorder.OnFrameRecorded += (_, args) =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            Interlocked.Exchange(ref _lastFrameTimestamp, args.Timestamp);
            long frame = Interlocked.Increment(ref _framesEncoded);
            if (frame % 15 == 0) Interlocked.Increment(ref _healthHeartbeat);
        };
        recorder.OnAudioPacketRecorded += (_, _) =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            Interlocked.Increment(ref _audioFrames);
            Interlocked.Increment(ref _audioGotFrames);
            Interlocked.Increment(ref _audioEvents);
        };
        recorder.OnStatusChanged += (_, args) =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            if (args.Status == RecorderStatus.Paused) _paused = true;
            else if (args.Status == RecorderStatus.Recording) _paused = false;
        };
        recorder.OnRecordingFailed += (_, args) =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            _hasError = true;
            _isBuffering = false;
            LastStartError = string.IsNullOrWhiteSpace(args.Error)
                ? "ScreenRecorderLib recording failed."
                : args.Error;
            Logger.Error($"[Engine] Recording failed: {LastStartError}");

            if (_hardwareEncoderActive && IsHardwareEncoderFailure(LastStartError))
            {
                int failures = Interlocked.Increment(ref _hardwareFailureCount);
                if (failures == 1)
                    Logger.Warn("[Encoder] Hardware encoder failed; the next restart will use software H.264.");
            }
        };
        recorder.OnRecordingComplete += (_, _) =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            _isBuffering = false;
            if (!_stopping)
            {
                _hasError = true;
                Logger.Warn("[Engine] Recording completed unexpectedly.");
            }
        };
    }

    public void StopBuffering()
    {
        lock (_startLock) StopCore();
    }

    private void StopCore()
    {
        Recorder? recorder;
        FragmentedMp4ReplayStream? ring;
        lock (_opLock)
        {
            recorder = _recorder;
            ring = _ring;
            _recorder = null;
            _ring = null;
            _isBuffering = false;
            _paused = false;
            _stopping = true;
        }

        // ScreenRecorderLib.Stop/Dispose can block while its callback thread drains.
        // Never do that while holding _opLock: the UI polls status and starts saves
        // through the same lock, so a slow dispose would freeze the window. Bound the
        // wait so a wedged recorder cannot block restart/start forever.
        if (recorder != null)
        {
            Logger.Debug("[Engine] StopCore: stopping recorder.");
            Task stopTask = Task.Run(() =>
            {
                try { recorder.Stop(); }
                catch (Exception ex) { Logger.Warn($"[Engine] Stop failed: {ex.Message}"); }
                Logger.Debug("[Engine] StopCore: recorder stopped; disposing.");
                try { recorder.Dispose(); }
                catch { }
                Logger.Debug("[Engine] StopCore: recorder disposed.");
            });
            if (!stopTask.Wait(TimeSpan.FromSeconds(10)))
            {
                Logger.Warn("[Engine] StopCore: recorder stop/dispose timed out after 10 seconds; abandoning recorder handle so restart can continue.");
                _ = stopTask.ContinueWith(t =>
                {
                    if (t.IsFaulted) Logger.Warn($"[Engine] Abandoned recorder stop faulted: {t.Exception?.GetBaseException().Message}");
                    else Logger.Debug("[Engine] Abandoned recorder stop eventually completed.");
                }, TaskScheduler.Default);
            }
        }

        if (ring != null) RetireStream(ring);
        DisposeRetiredStreamsIfIdle();
        Logger.Debug("[Engine] StopCore: cleanup complete.");
        Logger.Info("[Engine] Buffering stopped");
    }

    public void SetPaused(bool paused)
    {
        lock (_opLock)
        {
            var recorder = _recorder;
            if (recorder == null || !_isBuffering) return;
            try
            {
                if (paused && !_paused) recorder.Pause();
                else if (!paused && _paused) recorder.Resume();
                _paused = paused;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Engine] Pause/resume failed: {ex.Message}");
            }
        }
    }

    public bool SwitchSource(CaptureMethod method, int monitorIndex, IntPtr window, uint options,
                             int canvasWidth = 0, int canvasHeight = 0)
    {
        StartConfig next;
        lock (_opLock)
        {
            var config = _config;
            if (config == null) return false;

            next = config with
            {
                Method = method,
                MonitorIndex = monitorIndex,
                TargetWindow = window,
                CaptureOptions = options,
                CanvasWidth = canvasWidth,
                CanvasHeight = canvasHeight,
            };
        }

        bool ok = StartCore(next);
        if (ok)
            Logger.Info($"[Engine] Capture switched to {method} (display {monitorIndex}, window 0x{window.ToInt64():X}).");
        else
            LastStartError = GetLastErrorMessage();
        return ok;
    }

    public int SaveReplay(string outPath, int secondsBack)
    {
        int rc = BeginSaveReplay(outPath, secondsBack, out ulong jobId);
        if (rc != SaveOk) return rc;

        while (true)
        {
            if (!TryPollSave(jobId, out _, out int result)) return SaveFailed;
            if (result != SavePending) return result;
            Thread.Sleep(50);
        }
    }

    public int BeginSaveReplay(string outPath, int secondsBack, out ulong jobId)
    {
        jobId = 0;
        lock (_opLock)
        {
            var stream = _ring;
            if (stream == null || !_isBuffering) return SaveNotEnoughData;
            if (string.IsNullOrWhiteSpace(outPath)) return SaveFailed;

            int seconds = Math.Max(1, secondsBack);
            int configuredRing = _config?.RingSeconds ?? 60;
            bool liveReady = stream.FragmentCount > 0 &&
                             stream.DurationSeconds >= Math.Min(seconds, configuredRing) - 0.25;

            // A silent recovery starts a fresh ring. Until it fills up, fall back to
            // the ring that was live before the restart so a save still contains the
            // requested history instead of only the few seconds captured since then.
            if (!liveReady && _fallbackRing != null &&
                _fallbackRing.FragmentCount > 0 && _fallbackRing.DurationSeconds >= 0.4)
            {
                Logger.Debug($"[Engine] Live ring has {stream.DurationSeconds:F1}s; using pre-restart ring ({_fallbackRing.DurationSeconds:F1}s).");
                stream = _fallbackRing;
            }

            if (stream.FragmentCount == 0 || stream.DurationSeconds < 0.4)
                return SaveNotEnoughData;

            ulong id = ++_nextJobId;
            var job = new SaveJob { Id = id, Stream = stream };
            _saveJobs[id] = job;
            jobId = id;

            string path = outPath;
            job.Task = Task.Run(() =>
            {
                try
                {
                    job.Progress = 5;
                    stream.SaveReplay(path, seconds);
                    job.Progress = 100;
                    job.Result = SaveOk;
                    Logger.Info($"[Engine] Replay saved to '{path}'.");
                }
                catch (Exception ex)
                {
                    job.Progress = 100;
                    job.Result = SaveFailed;
                    Logger.Error("[Engine] Replay save failed", ex);
                }
                finally
                {
                    DisposeRetiredStreamsIfIdle();
                }
            });
            return SaveOk;
        }
    }

    public bool TryPollSave(ulong jobId, out int progress, out int result)
    {
        progress = -1;
        result = SaveFailed;
        lock (_opLock)
        {
            if (!_saveJobs.TryGetValue(jobId, out var job)) return false;
            progress = job.Progress;
            result = job.Result;
            return true;
        }
    }

    public int SaveProgress
    {
        get
        {
            lock (_opLock)
            {
                int progress = 0;
                foreach (var job in _saveJobs.Values)
                    progress = Math.Max(progress, job.Progress);
                return progress;
            }
        }
    }

    public bool IsRecorderActive()
    {
        lock (_opLock)
        {
            var recorder = _recorder;
            if (recorder == null || !_isBuffering || _hasError) return false;
            try
            {
                return recorder.Status == RecorderStatus.Recording ||
                       (_paused && recorder.Status == RecorderStatus.Paused);
            }
            catch
            {
                return false;
            }
        }
    }

    public void GetStatus(out bool isBuffering, out int segmentCount, out int ringSeconds,
        out long framesEncoded, out long framesDropped, out bool hasError,
        out long audioFrames, out long audioEvents, out long audioGotFrames, out long healthHeartbeat)
    {
        lock (_opLock)
        {
            isBuffering = _isBuffering && _recorder != null;
            segmentCount = _ring?.FragmentCount ?? 0;
            ringSeconds = _config?.RingSeconds ?? 0;
            framesEncoded = Interlocked.Read(ref _framesEncoded);
            framesDropped = Interlocked.Read(ref _framesDropped);
            hasError = _hasError;
            audioFrames = Interlocked.Read(ref _audioFrames);
            audioEvents = Interlocked.Read(ref _audioEvents);
            audioGotFrames = Interlocked.Read(ref _audioGotFrames);
            healthHeartbeat = Interlocked.Read(ref _healthHeartbeat);
        }
    }

    public bool TryGetTelemetry(out long captured, out long paced, out long rejected,
        out long encoded, out long dropped, out int encoder, out long lastPts)
    {
        lock (_opLock)
        {
            captured = encoded = Interlocked.Read(ref _framesEncoded);
            paced = captured;
            rejected = 0;
            dropped = Interlocked.Read(ref _framesDropped);
            encoder = (_config?.Preference ?? 0) & PreferenceHardware;
            lastPts = Interlocked.Read(ref _lastFrameTimestamp);
            return _recorder != null;
        }
    }

    public bool TryGetTiming(out double mapMs, out double encodeMs, out double renderMs,
        out double submitMs, out double snapshotMs, out double unmapMs, out long frames)
    {
        mapMs = encodeMs = renderMs = submitMs = snapshotMs = unmapMs = 0;
        frames = Interlocked.Read(ref _framesEncoded);
        lock (_opLock) return _recorder != null;
    }

    public bool TryGetAudioDiagnostics(int which, out long activateHr, out long initHr,
        out long startHr, out int tag, out int rate, out int channels, out int bits,
        out int isFloat, out int convertFailures, out long lastFailHr)
    {
        activateHr = initHr = startHr = lastFailHr = 0;
        tag = 0;
        rate = 48000;
        channels = 2;
        bits = 16;
        isFloat = 0;
        convertFailures = 0;
        lock (_opLock) return _recorder != null;
    }

    public string DescribeFailure()
    {
        string message = GetLastErrorMessage();
        return message.Length > 0 ? message : "ScreenRecorderLib engine is running";
    }

    public static List<(IntPtr Handle, string Title)> EnumerateWindows()
    {
        var result = new List<(IntPtr, string)>();
        try
        {
            foreach (var window in Recorder.GetWindows())
            {
                if (window.Handle == IntPtr.Zero || string.IsNullOrWhiteSpace(window.Title)) continue;
                if (!window.IsValidWindow() || window.IsMinmimized()) continue;
                result.Add((window.Handle, window.Title));
            }
        }
        catch (Exception error) { Logger.Warn($"[Engine] Window enumeration failed: {error.Message}"); }
        return result;
    }

    public static (int Width, int Height) MonitorSize(int index)
    {
        try
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (index >= 0 && index < screens.Length)
                return (screens[index].Bounds.Width, screens[index].Bounds.Height);
            var primary = System.Windows.Forms.Screen.PrimaryScreen;
            return primary == null ? (1920, 1080) : (primary.Bounds.Width, primary.Bounds.Height);
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Engine] MonitorSize failed: {ex.Message}");
            return (1920, 1080);
        }
    }

    public static List<(int Index, string Name)> EnumerateMonitors()
    {
        var result = new List<(int, string)>();
        try
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            for (int i = 0; i < screens.Length; ++i)
                result.Add((i, string.IsNullOrEmpty(screens[i].DeviceName) ? $"Display {i + 1}" : screens[i].DeviceName));
        }
        catch (Exception ex) { Logger.Warn($"[Engine] EnumerateMonitors failed: {ex.Message}"); }
        return result;
    }

    public static List<string> EnumerateMicrophones()
    {
        var result = new List<string>();
        try
        {
            foreach (var device in Recorder.GetSystemAudioCaptureDevices())
            {
                string name = device.FriendlyName?.Trim() ?? "";
                if (name.Length > 0 && !result.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Add(name);
            }
        }
        catch (Exception ex) { Logger.Warn($"[Engine] EnumerateMicrophones failed: {ex.Message}"); }
        return result;
    }

    public bool TryGetMicStatus(out long micFrames, out long micEvents, out long micGotFrames,
        out long micFailHr, out int sysPeak, out int micPeak, out string activeName)
    {
        lock (_opLock)
        {
            bool enabled = _config?.CaptureMic == true;
            activeName = enabled ? (_config!.MicDevice.Length > 0 ? _config.MicDevice : "default") : "";
            micFrames = enabled ? Interlocked.Read(ref _audioFrames) : 0;
            micEvents = enabled ? Interlocked.Read(ref _audioEvents) : 0;
            micGotFrames = enabled ? Interlocked.Read(ref _audioGotFrames) : 0;
            micFailHr = 0;
            sysPeak = 0;
            micPeak = 0;
            return _recorder != null;
        }
    }

    public static bool IsDxgiSupported()
    {
        try { return Recorder.GetDisplays().Count > 0; }
        catch { return false; }
    }

    public void Shutdown()
    {
        lock (_startLock)
        {
            StopCore();
            lock (_opLock)
            {
                _saveJobs.Clear();
                _fallbackRing = null;
                foreach (var stream in _retiredStreams) TryDeleteStream(stream);
                _retiredStreams.Clear();
            }
        }
    }

    public void Dispose() => Shutdown();

    private void RetireStream(FragmentedMp4ReplayStream stream)
    {
        lock (_opLock)
        {
            if (!_retiredStreams.Contains(stream)) _retiredStreams.Add(stream);
            _fallbackRing = stream;
            _fallbackRetiredUtcTicks = DateTime.UtcNow.Ticks;
        }
    }

    private bool FallbackStillNeeded(FragmentedMp4ReplayStream fallback)
    {
        int ringSeconds = _config?.RingSeconds ?? 60;
        long age = DateTime.UtcNow.Ticks - _fallbackRetiredUtcTicks;
        if (age >= TimeSpan.FromSeconds(ringSeconds * 2).Ticks) return false;
        if (fallback.DurationSeconds <= 0.4) return false;

        // During a stop/restart gap there is no live ring yet; keep the old one
        // until the replacement has filled or shutdown releases it explicitly.
        var live = _ring;
        return live == null || live.DurationSeconds < ringSeconds;
    }

    private void DisposeRetiredStreamsIfIdle()
    {
        List<FragmentedMp4ReplayStream>? dispose = null;
        lock (_opLock)
        {
            foreach (var stream in _retiredStreams.ToArray())
            {
                bool inUse = _saveJobs.Values.Any(j => j.Result == SavePending && ReferenceEquals(j.Stream, stream));
                if (inUse) continue;
                if (ReferenceEquals(stream, _fallbackRing) && FallbackStillNeeded(stream)) continue;
                _retiredStreams.Remove(stream);
                (dispose ??= new List<FragmentedMp4ReplayStream>()).Add(stream);
            }

            if (_fallbackRing != null && !_retiredStreams.Contains(_fallbackRing))
                _fallbackRing = null;
        }
        if (dispose == null) return;
        foreach (var stream in dispose) TryDeleteStream(stream);
    }

    private static void TryDeleteStream(FragmentedMp4ReplayStream stream)
    {
        try { stream.Dispose(); }
        catch { }
    }

    private sealed record StartConfig
    {
        public int MonitorIndex { get; init; }
        public int RingSeconds { get; init; }
        public int Fps { get; init; }
        public int BitrateKbps { get; init; }
        public bool CaptureAudio { get; init; }
        public int Preference { get; init; }
        public CaptureMethod Method { get; init; }
        public bool CaptureMic { get; init; }
        public string MicDevice { get; init; } = "";
        public IntPtr TargetWindow { get; init; }
        public uint CaptureOptions { get; init; }
        public int OutputWidthCap { get; init; }
        public int OutputHeightCap { get; init; }
        public int CanvasWidth { get; init; }
        public int CanvasHeight { get; init; }
    }

    private sealed class SaveJob
    {
        public ulong Id { get; init; }
        public FragmentedMp4ReplayStream Stream { get; init; } = null!;
        public Task Task { get; set; } = Task.CompletedTask;
        public int Progress { get; set; }
        public int Result { get; set; } = SavePending;
    }
}
