using System;
using System.Collections.Generic;
using System.Reflection;
using MediaFoundation;
using MediaFoundation.EVR;
using MediaFoundation.Misc;

namespace InstantReplay.GUI.Playback;

/// <summary>
/// Managed translation of the Media Foundation playback topology sample.
/// Renders video into a supplied HWND and plays audio through the default device.
/// </summary>
public sealed class MfPlayer : IDisposable
{
    private const int MfVersion = 0x00020070;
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
    private bool _ended;
    private bool _playing;
    private bool _muted;
    private float _volumeLevel = 1;
    private bool _disposed;
    private bool _mfEntered;

    public event EventHandler? Ended;
    public event EventHandler<string>? Failed;

    public bool IsPlaying => _playing;
    public bool HasEnded => _ended;
    public double DurationSeconds => _durationTicks / 10_000_000.0;

    public double PositionSeconds
    {
        get
        {
            try
            {
                if (_clock != null && _clock.GetTime(out long ticks).Succeeded() && ticks >= 0)
                    return ticks / 10_000_000.0;
            }
            catch { }
            return 0;
        }
    }

    public void Open(string path, IntPtr videoHwnd)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Replay path is empty.", nameof(path));
        if (videoHwnd == IntPtr.Zero) throw new InvalidOperationException("Video render handle is not ready.");

        lock (_sync)
        {
            ShutdownCore();
            try
            {
                EnterMf();
                _mfEntered = true;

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
                TryAcquireVideoDisplayControl();
            }
            catch (Exception ex)
            {
                Failed?.Invoke(this, ex.Message);
                ShutdownCore();
            }
        }
    }

    public bool VideoDisplayControlReady
    {
        get
        {
            lock (_sync) return _videoDisplayControl != null;
        }
    }

    /// <summary>
    /// Sets the EVR destination rectangle in physical pixels. Without this, the renderer keeps
    /// the source video size and only paints in the top-left corner of the host window.
    /// </summary>
    public void ResizeVideo(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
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
                Failed?.Invoke(this, $"Video resize failed: {ex.Message}");
            }
        }
    }

    private void TryAcquireVideoDisplayControl()
    {
        if (_videoDisplayControl != null || _session == null) return;
        try
        {
            HResult hr = MFExtern.MFGetService(_session, MFServices.MR_VIDEO_RENDER_SERVICE,
                typeof(IMFVideoDisplayControl).GUID, out object service);
            if (!hr.Succeeded() || service is not IMFVideoDisplayControl displayControl) return;

            _videoDisplayControl = displayControl;
            _keepAlive.Add(displayControl);
            displayControl.SetAspectRatioMode(MFVideoAspectRatioMode.PreservePicture);
            displayControl.SetRenderingPrefs(MFVideoRenderPrefs.AllowScaling | MFVideoRenderPrefs.DoNotRenderBorder);
        }
        catch
        {
            // Renderer service may not be published until the topology has resolved; ResizeVideo retries.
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
        if (_session == null) return;
        try
        {
            while (_session.GetEvent(MFEventFlag.NoWait, out IMFMediaEvent mediaEvent).Succeeded())
            {
                mediaEvent.GetType(out MediaEventType eventType);
                switch (eventType)
                {
                    case MediaEventType.MESessionEnded:
                        _ended = true;
                        _playing = false;
                        Ended?.Invoke(this, EventArgs.Empty);
                        break;
                    case MediaEventType.MEError:
                        if (mediaEvent.GetStatus(out HResult status).Succeeded())
                            Failed?.Invoke(this, $"Media Foundation error: {status}");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(this, ex.Message);
        }
    }

    public void TogglePlay()
    {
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
                    if (_ended) _session.Start(Guid.Empty, new ConstPropVariant()).Check("Restart");
                    else _session.Start(Guid.Empty, new ConstPropVariant()).Check("Resume");
                    _ended = false;
                    _playing = true;
                }
            }
            catch (Exception ex)
            {
                Failed?.Invoke(this, ex.Message);
            }
        }
    }

    public void Seek(double seconds)
    {
        lock (_sync)
        {
            if (_session == null) return;
            double clamped = Math.Max(0, Math.Min(Math.Max(0, DurationSeconds), seconds));
            try
            {
                long ticks = (long)(clamped * 10_000_000.0);
                _session.Start(Guid.Empty, CreateInt64Variant(ticks)).Check("Seek");
                _ended = false;
                _playing = true;
            }
            catch (Exception ex)
            {
                Failed?.Invoke(this, ex.Message);
            }
        }
    }

    public void SetVolume(float level)
    {
        _volumeLevel = Math.Min(1, Math.Max(0, level));
        try { _volume?.SetMasterVolume(_volumeLevel); } catch { }
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        try { _volume?.SetMute(_muted); } catch { }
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
        try { _clock = null; } catch { }
        _volume = null;
        _videoDisplayControl = null;
        _session = null;
        _durationTicks = 0;
        _ended = false;
        _playing = false;

        for (int i = _keepAlive.Count - 1; i >= 0; i--)
        {
            try
            {
                if (_keepAlive[i] is IMFMediaSource source) source.Shutdown();
                else if (_keepAlive[i] is IMFActivate activate) activate.ShutdownObject();
            }
            catch { }
        }
        _keepAlive.Clear();
        if (_mfEntered)
        {
            _mfEntered = false;
            LeaveMf();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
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
