using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using MediaFoundation;
using MediaFoundation.EVR;
using MediaFoundation.Misc;
using InstantReplay.Core;

namespace InstantReplay.GUI.Playback;

/// <summary>
/// Managed translation of the Media Foundation playback topology sample.
/// Renders video into a supplied HWND and plays audio through the default device.
/// </summary>
public sealed class MfPlayer : IDisposable
{
    private const int MfVersion = 0x00020070;
    private const int MaxEventsPerPoll = 64;
    private const int MaxVideoServiceAttempts = 20;
    private static readonly FieldInfo? ConstVariantTypeField =
        typeof(ConstPropVariant).GetField("type", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ConstInt64Field =
        typeof(ConstPropVariant).GetField("longValue", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly object MfLock = new();
    private static int _mfRefs;

    private readonly object _sync = new();
    private IMFMediaSession? _session;
    private IMFPresentationClock? _clock;
    private IMFSimpleAudioVolume? _volume;
    private IMFVideoDisplayControl? _videoDisplayControl;
    private readonly List<object> _keepAlive = new();

    private long _durationTicks;
    private volatile bool _ended;
    private volatile bool _playing;
    private bool _muted;
    private float _volumeLevel = 1;
    private bool _disposed;
    private bool _mfEntered;
    private int _videoServiceAttempts;
    private bool _videoServiceDisabled;

    public event EventHandler? Ended;
    public event EventHandler<string>? Failed;

    public bool IsPlaying => _playing;
    public bool HasEnded => _ended;

    public double DurationSeconds
    {
        get { lock (_sync) return _durationTicks / 10_000_000.0; }
    }

    public double PositionSeconds
    {
        get
        {
            IMFPresentationClock? clock;
            lock (_sync) clock = _clock;
            try
            {
                if (clock != null && clock.GetTime(out long ticks).Succeeded() && ticks >= 0)
                    return ticks / 10_000_000.0;
            }
            catch { }
            return 0;
        }
    }

    public void Open(string path, IntPtr videoHwnd)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MfPlayer));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Replay path is empty.", nameof(path));
        if (videoHwnd == IntPtr.Zero) throw new InvalidOperationException("Video render handle is not ready.");

        string? error = null;
        lock (_sync)
        {
            ShutdownCore();
            try
            {
                if (!_mfEntered)
                {
                    EnterMf();
                    _mfEntered = true;
                }

                // Reject truncated/garbage files before MF touches them. Corrupt MP4s
                // can make source resolution or topology building hang indefinitely.
                if (!Mp4DurationReader.TryReadSeconds(path, out _, out bool usable) || !usable)
                    throw new InvalidOperationException("The replay file is incomplete or corrupt.");

                MFExtern.MFCreateSourceResolver(out IMFSourceResolver resolver).Check("MFCreateSourceResolver");
                _keepAlive.Add(resolver);

                string url = "file:///" + path.Replace('\\', '/');
                HResult hr = resolver.CreateObjectFromURL(url, MFResolution.MediaSource, null,
                    out MFObjectType _, out object sourceObject);
                hr.Check("CreateObjectFromURL");

                var source = sourceObject as IMFMediaSource
                    ?? throw new InvalidOperationException("Media Foundation did not return an IMFMediaSource.");
                _keepAlive.Add(source);

                source.CreatePresentationDescriptor(out IMFPresentationDescriptor pd).Check("CreatePresentationDescriptor");
                _keepAlive.Add(pd);

                HResult durationResult = pd.GetUINT64(MFAttributesClsid.MF_PD_DURATION, out long duration);
                _durationTicks = durationResult.Succeeded() ? duration : 0;
                if (_durationTicks <= 0)
                    _durationTicks = (long)(Mp4DurationReader.TryReadSeconds(path) * 10_000_000.0);
                if (_durationTicks <= 0)
                    throw new InvalidOperationException("The replay has no readable duration.");

                pd.GetStreamDescriptorCount(out int streamCount).Check("GetStreamDescriptorCount");

                MFExtern.MFCreateTopology(out IMFTopology topology).Check("MFCreateTopology");
                _keepAlive.Add(topology);

                for (int i = 0; i < streamCount; i++)
                {
                    hr = pd.GetStreamDescriptorByIndex(i, out bool selected, out IMFStreamDescriptor sd);
                    if (!hr.Succeeded() || !selected) continue;
                    _keepAlive.Add(sd);

                    hr = sd.GetMediaTypeHandler(out IMFMediaTypeHandler handler);
                    if (!hr.Succeeded()) continue;
                    _keepAlive.Add(handler);

                    hr = handler.GetMajorType(out Guid majorType);
                    if (!hr.Succeeded()) continue;

                    IMFActivate? activate = null;
                    if (majorType == MFMediaType.Video)
                    {
                        MFExtern.MFCreateVideoRendererActivate(videoHwnd, out activate).Check("MFCreateVideoRendererActivate");
                    }
                    else if (majorType == MFMediaType.Audio)
                    {
                        MFExtern.MFCreateAudioRendererActivate(out activate).Check("MFCreateAudioRendererActivate");
                    }

                    if (activate == null) continue;
                    _keepAlive.Add(activate);

                    var sourceNode = CreateNode(MFTopologyType.SourcestreamNode);
                    sourceNode.SetUnknown(MFAttributesClsid.MF_TOPONODE_SOURCE, source).Check("SetUnknown source");
                    sourceNode.SetUnknown(MFAttributesClsid.MF_TOPONODE_PRESENTATION_DESCRIPTOR, pd)
                        .Check("SetUnknown presentation descriptor");
                    sourceNode.SetUnknown(MFAttributesClsid.MF_TOPONODE_STREAM_DESCRIPTOR, sd)
                        .Check("SetUnknown stream descriptor");
                    topology.AddNode(sourceNode).Check("AddNode source");

                    var outputNode = CreateNode(MFTopologyType.OutputNode);
                    outputNode.SetObject(activate).Check("SetObject activate");
                    topology.AddNode(outputNode).Check("AddNode output");

                    sourceNode.ConnectOutput(0, outputNode, 0).Check("ConnectOutput");
                }

                MFExtern.MFCreateMediaSession(null, out IMFMediaSession session).Check("MFCreateMediaSession");
                _session = session;

                session.SetTopology(MFSessionSetTopologyFlags.None, topology).Check("SetTopology");

                try
                {
                    HResult volumeResult = MFExtern.MFGetService(session,
                        MFServices.MR_POLICY_VOLUME_SERVICE, typeof(IMFSimpleAudioVolume).GUID,
                        out object volumeObject);
                    if (volumeResult.Succeeded())
                        _volume = volumeObject as IMFSimpleAudioVolume;
                    _volume?.SetMasterVolume(_volumeLevel);
                    _volume?.SetMute(_muted);
                }
                catch { }

                try
                {
                    if (session.GetClock(out IMFClock clock).Succeeded())
                        _clock = clock as IMFPresentationClock;
                }
                catch { }

                _ended = false;
                session.Start(Guid.Empty, new ConstPropVariant()).Check("Start");
                _playing = true;
                _videoServiceAttempts = 0;
                _videoServiceDisabled = false;
                TryAcquireVideoDisplayControl();
            }
            catch (Exception ex)
            {
                error = ex.Message;
                ShutdownCore();
            }
        }

        if (error != null) Failed?.Invoke(this, error);
    }

    public bool VideoDisplayControlReady
    {
        get { lock (_sync) return _videoDisplayControl != null; }
    }

    /// <summary>
    /// Sets the EVR destination rectangle in physical pixels. Without this, the renderer keeps
    /// the source video size and only paints in the top-left corner of the host window.
    /// </summary>
    public void ResizeVideo(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        string? error = null;
        lock (_sync)
        {
            TryAcquireVideoDisplayControl();
            if (_videoDisplayControl == null) return;
            try
            {
                _videoDisplayControl.SetVideoPosition(
                    new MFVideoNormalizedRect(0, 0, 1, 1),
                    new MFRect(0, 0, width, height));
                _videoDisplayControl.RepaintVideo();
            }
            catch (Exception ex)
            {
                error = $"Video resize failed: {ex.Message}";
            }
        }
        if (error != null) Failed?.Invoke(this, error);
    }

    private void TryAcquireVideoDisplayControl()
    {
        if (_videoDisplayControl != null || _session == null || _videoServiceDisabled) return;
        if (++_videoServiceAttempts > MaxVideoServiceAttempts)
        {
            _videoServiceDisabled = true;
            return;
        }

        try
        {
            HResult hr = MFExtern.MFGetService(_session, MFServices.MR_VIDEO_RENDER_SERVICE,
                typeof(IMFVideoDisplayControl).GUID, out object service);
            if (!hr.Succeeded() || service is not IMFVideoDisplayControl displayControl) return;

            _videoDisplayControl = displayControl;
            displayControl.SetAspectRatioMode(MFVideoAspectRatioMode.PreservePicture);
            displayControl.SetRenderingPrefs(MFVideoRenderPrefs.AllowScaling | MFVideoRenderPrefs.DoNotRenderBorder);
        }
        catch
        {
            // Renderer service may not be published until the topology has resolved.
        }
    }

    private static ConstPropVariant CreateInt64Variant(long value)
    {
        var variant = new ConstPropVariant();
        if (ConstVariantTypeField != null && ConstInt64Field != null)
        {
            ConstVariantTypeField.SetValue(variant, Enum.Parse(ConstVariantTypeField.FieldType, "Int64"));
            ConstInt64Field.SetValue(variant, value);
        }
        return variant;
    }

    private IMFTopologyNode CreateNode(MFTopologyType type)
    {
        MFExtern.MFCreateTopologyNode(type, out IMFTopologyNode node).Check("MFCreateTopologyNode");
        _keepAlive.Add(node);
        return node;
    }

    public void Poll()
    {
        bool raiseEnded = false;
        string? error = null;
        lock (_sync)
        {
            var session = _session;
            if (session == null) return;
            try
            {
                for (int i = 0; i < MaxEventsPerPoll; i++)
                {
                    if (!session.GetEvent(MFEventFlag.NoWait, out IMFMediaEvent mediaEvent).Succeeded()) break;
                    try
                    {
                        mediaEvent.GetType(out MediaEventType eventType);
                        switch (eventType)
                        {
                            case MediaEventType.MESessionEnded:
                                _ended = true;
                                _playing = false;
                                raiseEnded = true;
                                break;
                            case MediaEventType.MEError:
                                if (mediaEvent.GetStatus(out HResult status).Succeeded())
                                    error = $"Media Foundation error: {status}";
                                _playing = false;
                                _ended = true;
                                break;
                        }
                    }
                    finally
                    {
                        ReleaseCom(mediaEvent);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _playing = false;
                _ended = true;
            }
        }

        if (raiseEnded) Ended?.Invoke(this, EventArgs.Empty);
        if (error != null) Failed?.Invoke(this, error);
    }

    public void TogglePlay()
    {
        string? error = null;
        lock (_sync)
        {
            if (_session == null) return;
            try
            {
                if (_playing)
                {
                    _session.Pause().Check("Pause");
                    _playing = false;
                }
                else
                {
                    // Start from zero after end; a VT_EMPTY start resumes at the end.
                    _session.Start(Guid.Empty, _ended ? CreateInt64Variant(0) : new ConstPropVariant())
                        .Check(_ended ? "Restart" : "Resume");
                    _ended = false;
                    _playing = true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }
        if (error != null) Failed?.Invoke(this, error);
    }

    public void Seek(double seconds)
    {
        string? error = null;
        lock (_sync)
        {
            if (_session == null) return;
            double clamped = Math.Max(0, Math.Min(Math.Max(0, DurationSeconds), seconds));
            bool wasPlaying = _playing;
            try
            {
                long ticks = (long)(clamped * 10_000_000.0);
                _session.Start(Guid.Empty, CreateInt64Variant(ticks)).Check("Seek");
                if (!wasPlaying) _session.Pause().Check("Pause after seek");
                _ended = false;
                _playing = wasPlaying;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }
        if (error != null) Failed?.Invoke(this, error);
    }

    public void SetVolume(float level)
    {
        _volumeLevel = Math.Min(1, Math.Max(0, level));
        IMFSimpleAudioVolume? volume;
        lock (_sync) volume = _volume;
        try { volume?.SetMasterVolume(_volumeLevel); } catch { }
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        IMFSimpleAudioVolume? volume;
        lock (_sync) volume = _volume;
        try { volume?.SetMute(_muted); } catch { }
    }

    public void Shutdown()
    {
        lock (_sync) ShutdownCore();
    }

    private void ShutdownCore()
    {
        try { _session?.Stop(); } catch { }
        try { _session?.Close(); } catch { }
        try { _session?.Shutdown(); } catch { }

        ReleaseCom(_session);
        ReleaseCom(_clock);
        ReleaseCom(_volume);
        ReleaseCom(_videoDisplayControl);
        _session = null;
        _clock = null;
        _volume = null;
        _videoDisplayControl = null;
        _durationTicks = 0;
        _ended = false;
        _playing = false;
        _videoServiceAttempts = 0;
        _videoServiceDisabled = false;

        for (int i = _keepAlive.Count - 1; i >= 0; i--)
        {
            object item = _keepAlive[i];
            try
            {
                if (item is IMFMediaSource source) source.Shutdown();
                else if (item is IMFActivate activate) activate.ShutdownObject();
            }
            catch { }
            ReleaseCom(item);
        }
        _keepAlive.Clear();
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject == null) return;
        try { Marshal.FinalReleaseComObject(comObject); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            ShutdownCore();
            if (_mfEntered)
            {
                _mfEntered = false;
                LeaveMf();
            }
        }
    }

    private static void EnterMf()
    {
        lock (MfLock)
        {
            if (_mfRefs == 0)
                MFExtern.MFStartup(MfVersion, MediaFoundation.MFStartup.Full).Check("MFStartup");
            _mfRefs++;
        }
    }

    private static void LeaveMf()
    {
        lock (MfLock)
        {
            if (_mfRefs > 0 && --_mfRefs == 0)
                MFExtern.MFShutdown();
        }
    }
}

internal static class MfResultExtensions
{
    public static bool Succeeded(this HResult hr) => (int)hr >= 0;

    public static void Check(this HResult hr, string operation)
    {
        if ((int)hr < 0)
            throw new InvalidOperationException($"{operation} failed: 0x{(int)hr:X8} ({hr})");
    }
}
