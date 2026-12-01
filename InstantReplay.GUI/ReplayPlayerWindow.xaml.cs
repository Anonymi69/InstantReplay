using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InstantReplay.GUI.Playback;
using InstantReplay.Core;
using InstantReplay.Models;
using InstantReplay.Services;

namespace InstantReplay.GUI;

/// <summary>
/// Standalone Media Foundation replay player. Only one instance is created by MainWindow at a time.
/// </summary>
public sealed partial class ReplayPlayerWindow : Wpf.Ui.Controls.FluentWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    private const uint MonitorDefaultToNearest = 0;
    private const uint SwpNoMove = 0x0001;
    private const uint SwpNoSize = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFrameChanged = 0x0020;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotopmost = new(-2);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private readonly MfPlayer _player = new();
    private readonly DispatcherTimer _pollTimer;
    private RoutedEventHandler? _pendingOpenHandler;
    private DispatcherTimer? _openTimeoutTimer;
    private bool _pendingOpen;
    private bool _updatingUi;
    private bool _seeking;
    private bool _closed;
    private bool _fullScreen;
    private bool _muted;
    private WindowState _restoreState = WindowState.Normal;
    private WindowStyle _restoreStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _restoreResizeMode = ResizeMode.CanResize;
    private Rect _restoreRect;
    private Brush? _restoreBackground;
    private Brush? _restoreBorderBrush;
    private Thickness _restoreBorderThickness;
    private Wpf.Ui.Controls.WindowCornerPreference _restoreCorner;
    private Wpf.Ui.Controls.WindowBackdropType _restoreBackdrop;
    private System.Windows.Shell.WindowChrome? _restoreChrome;

    public ReplayPlayerWindow(Window owner, ReplayItem item)
    {
        InitializeComponent();
        Owner = owner;
        Item = item;
        Title = $"{Path.GetFileName(item.VideoPath)} - Instant Replay";

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pollTimer.Tick += (_, _) =>
        {
            _player.Poll();
            UpdatePosition();
            if (!_player.VideoDisplayControlReady) UpdateVideoPosition();
        };

        VideoHost.SizeChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateVideoPosition));

        _player.Ended += (_, _) =>
        {
            SetPlayGlyph(false, replay: true);
            UpdatePosition();
        };
        _player.Failed += (_, message) =>
        {
            Logger.Warn($"[Player] {message}");
            Fail(message);
        };

        SetPlayGlyph(false);
        SetMuteGlyph(false);
        LoadIcon();
    }

    public ReplayItem Item { get; }

    public bool IsFor(ReplayItem item) =>
        ReferenceEquals(Item, item) ||
        string.Equals(Item.VideoPath, item.VideoPath, StringComparison.OrdinalIgnoreCase);

    public void Open() => _ = OpenAsync();

    public async Task OpenAsync()
    {
        if (VideoHost.VideoHandle == IntPtr.Zero)
        {
            WaitForVideoHandle();
            return;
        }

        if (!File.Exists(Item.VideoPath))
        {
            Fail("This replay no longer exists.");
            return;
        }

        // Validate the clip off the dispatcher and with a hard timeout. Handing a
        // truncated fMP4 to Media Foundation is what hangs the whole UI.
        Task<bool> validation = Task.Run(() =>
            Mp4DurationReader.TryReadSeconds(Item.VideoPath, out _, out bool usable) && usable);
        Task finished = await Task.WhenAny(validation, Task.Delay(TimeSpan.FromSeconds(3)));
        if (_closed) return;
        if (finished != validation)
        {
            Fail("This replay could not be read. The file may be incomplete.");
            return;
        }

        bool valid;
        try { valid = await validation; }
        catch { valid = false; }
        if (!valid)
        {
            Logger.Warn($"[Player] Rejected invalid replay '{Item.VideoPath}'.");
            Fail("This replay is incomplete or corrupt.");
            return;
        }

        try
        {
            StatusText.Visibility = Visibility.Collapsed;
            _player.Open(Item.VideoPath, VideoHost.VideoHandle);
            SetPlayGlyph(_player.IsPlaying);
            UpdatePosition();
            UpdateVideoPosition();
            _pollTimer.Start();
            Focus();
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Player] Could not open '{Item.VideoPath}': {ex.Message}");
            Fail("The replay could not be opened.");
        }
    }

    private void WaitForVideoHandle()
    {
        if (_pendingOpen) return;
        _pendingOpen = true;

        _pendingOpenHandler = (_, _) => Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!_pendingOpen || _closed) return;
            ClearPendingOpen();
            await OpenAsync();
        }));
        VideoHost.Loaded += _pendingOpenHandler;

        _openTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _openTimeoutTimer.Tick += (_, _) =>
        {
            _openTimeoutTimer?.Stop();
            if (!_pendingOpen || _closed) return;
            ClearPendingOpen();
            Fail("The video surface did not initialize in time.");
        };
        _openTimeoutTimer.Start();
    }

    private void ClearPendingOpen()
    {
        _pendingOpen = false;
        if (_pendingOpenHandler != null)
        {
            VideoHost.Loaded -= _pendingOpenHandler;
            _pendingOpenHandler = null;
        }
        _openTimeoutTimer?.Stop();
        _openTimeoutTimer = null;
    }

    public async Task CloseAndWaitAsync()
    {
        if (_closed) return;
        ClearPendingOpen();

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onClosed = (_, _) => done.TrySetResult(true);
        Closed += onClosed;

        ReleaseMedia();
        try { Close(); }
        catch (Exception ex) { Logger.Warn($"[Player] Close failed: {ex.Message}"); done.TrySetResult(true); }

        if (!_closed) await Task.WhenAny(done.Task, Task.Delay(1000));
        Closed -= onClosed;
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void MuteButton_Click(object sender, RoutedEventArgs e) => SetMuted(!_muted);
    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseNow();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
            case Key.K:
                TogglePlay();
                e.Handled = true;
                break;
            case Key.Left:
                Seek(TimeSliderValue() - 5);
                e.Handled = true;
                break;
            case Key.Right:
                Seek(TimeSliderValue() + 5);
                e.Handled = true;
                break;
            case Key.M:
                SetMuted(!_muted);
                e.Handled = true;
                break;
            case Key.F:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case Key.Escape:
                if (_fullScreen) ToggleFullscreen();
                else CloseNow();
                e.Handled = true;
                break;
        }
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e) => ReleaseMedia();

    private void Window_Closed(object sender, EventArgs e)
    {
        _closed = true;
        ClearPendingOpen();
        ReleaseMedia();
        _player.Dispose();
    }

    private void TogglePlay()
    {
        _player.TogglePlay();
        SetPlayGlyph(_player.IsPlaying, _player.HasEnded);
    }

    private void Seek(double seconds)
    {
        if (!_player.HasEnded && _player.DurationSeconds <= 0) return;
        _player.Seek(seconds);
    }

    private void SetMuted(bool muted)
    {
        _muted = muted;
        _player.SetMuted(muted);
        SetMuteGlyph(muted || VolumeSlider.Value <= 0.001);
    }

    private void ToggleFullscreen()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            if (!_fullScreen)
            {
                _restoreState = WindowState;
                _restoreStyle = WindowStyle;
                _restoreResizeMode = ResizeMode;
                _restoreBackground = Background;
                _restoreBorderBrush = BorderBrush;
                _restoreBorderThickness = BorderThickness;
                _restoreCorner = WindowCornerPreference;
                _restoreBackdrop = WindowBackdropType;
                _restoreChrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
                _restoreRect = WindowState == WindowState.Maximized
                    ? RestoreBounds
                    : new Rect(Left, Top, Width, Height);

                TitleBarRow.Height = new GridLength(0);
                PlayerTitleBar.Visibility = Visibility.Collapsed;
                ControlsBar.Visibility = Visibility.Collapsed;
                Background = Brushes.Black;
                BorderBrush = Brushes.Black;
                BorderThickness = new Thickness(0);
                WindowCornerPreference = Wpf.Ui.Controls.WindowCornerPreference.DoNotRound;
                WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.None;
                System.Windows.Shell.WindowChrome.SetWindowChrome(this, null);
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Normal;

                NativeRect monitor = GetCurrentMonitorRect(hwnd);
                int physicalWidth = Math.Max(1, monitor.Right - monitor.Left);
                int physicalHeight = Math.Max(1, monitor.Bottom - monitor.Top);
                double scaleX = 1;
                double scaleY = 1;
                PresentationSource? source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    scaleX = source.CompositionTarget.TransformFromDevice.M11;
                    scaleY = source.CompositionTarget.TransformFromDevice.M22;
                }

                Left = monitor.Left * scaleX;
                Top = monitor.Top * scaleY;
                Width = physicalWidth * scaleX;
                Height = physicalHeight * scaleY;
                SetWindowPos(hwnd, HwndTopmost, monitor.Left, monitor.Top,
                    physicalWidth, physicalHeight, SwpShowWindow | SwpFrameChanged);
                Dispatcher.BeginInvoke(new Action(UpdateVideoPosition));

                _fullScreen = true;
                Focus();
            }
            else
            {
                SetWindowPos(hwnd, HwndNotopmost, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpShowWindow | SwpFrameChanged);

                WindowStyle = _restoreStyle;
                ResizeMode = _restoreResizeMode;
                WindowState = _restoreState;
                System.Windows.Shell.WindowChrome.SetWindowChrome(this, _restoreChrome);
                TitleBarRow.Height = GridLength.Auto;
                PlayerTitleBar.Visibility = Visibility.Visible;
                ControlsBar.Visibility = Visibility.Visible;
                Background = _restoreBackground ?? Brushes.Black;
                BorderBrush = _restoreBorderBrush ?? Brushes.Black;
                BorderThickness = _restoreBorderThickness;
                WindowCornerPreference = _restoreCorner;
                WindowBackdropType = _restoreBackdrop;

                if (_restoreState == WindowState.Normal)
                {
                    Left = _restoreRect.Left;
                    Top = _restoreRect.Top;
                    Width = _restoreRect.Width;
                    Height = _restoreRect.Height;
                }

                Dispatcher.BeginInvoke(new Action(UpdateVideoPosition));
                _fullScreen = false;
            }
        }
        catch (Exception ex) { Logger.Warn($"[Player] Fullscreen toggle failed: {ex.Message}"); }
    }

    private NativeRect GetCurrentMonitorRect(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf(typeof(MonitorInfo)) };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info)) return info.Monitor;

        return new NativeRect
        {
            Left = 0,
            Top = 0,
            Right = GetSystemMetrics(0),
            Bottom = GetSystemMetrics(1)
        };
    }

    private void CloseNow()
    {
        ReleaseMedia();
        try { Close(); }
        catch (Exception ex) { Logger.Warn($"[Player] Close failed: {ex.Message}"); }
    }

    private void ReleaseMedia()
    {
        _pollTimer.Stop();
        _player.Shutdown();
    }

    private void UpdatePosition()
    {
        if (_updatingUi) return;

        try
        {
            double position = _player.PositionSeconds;
            double duration = _player.DurationSeconds;
            _updatingUi = true;
            SeekSlider.Maximum = Math.Max(0.1, duration);
            SeekSlider.Value = Math.Min(SeekSlider.Maximum, Math.Max(0, position));
            _updatingUi = false;
            TimeText.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
        }
        catch (Exception ex)
        {
            _updatingUi = false;
            Logger.Warn($"[Player] Position update failed: {ex.Message}");
        }
    }

    private void UpdateVideoPosition()
    {
        if (_closed || VideoHost.VideoHandle == IntPtr.Zero) return;

        double scaleX = 1;
        double scaleY = 1;
        try
        {
            PresentationSource? source = PresentationSource.FromVisual(VideoHost);
            if (source?.CompositionTarget != null)
            {
                scaleX = source.CompositionTarget.TransformToDevice.M11;
                scaleY = source.CompositionTarget.TransformToDevice.M22;
            }
        }
        catch { }

        int width = Math.Max(1, (int)Math.Round(VideoHost.ActualWidth * scaleX));
        int height = Math.Max(1, (int)Math.Round(VideoHost.ActualHeight * scaleY));
        _player.ResizeVideo(width, height);
    }

    private double TimeSliderValue() => _seeking ? SeekSlider.Value : _player.PositionSeconds;

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingUi || _seeking || _player.DurationSeconds <= 0) return;
        _player.Seek(e.NewValue);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingUi) return;
        double value = double.IsNaN(e.NewValue) ? 0 : Math.Min(1, Math.Max(0, e.NewValue));
        _player.SetVolume((float)value);
        SetMuteGlyph(_muted || value <= 0.001);
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _seeking = true;
    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        _player.Seek(SeekSlider.Value);
    }

    private void SetPlayGlyph(bool playing, bool replay = false)
    {
        PlayGlyph.Glyph = replay ? "\uE8D2" : playing ? "\uE769" : "\uE768";
    }

    private void SetMuteGlyph(bool muted)
    {
        MuteGlyph.Glyph = muted ? "\uE74F" : "\uE767";
    }

    private void Fail(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void LoadIcon()
    {
        try
        {
            string icon = Path.Combine(AppContext.BaseDirectory, "assets", "icons", "icon.ico");
            if (File.Exists(icon)) Icon = BitmapFrame.Create(new Uri(icon, UriKind.Absolute));
        }
        catch (Exception ex) { Logger.Warn($"[Player] Could not set window icon: {ex.Message}"); }
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        int total = (int)seconds;
        int hours = total / 3600;
        int minutes = total / 60 % 60;
        int secs = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes}:{secs:00}";
    }
}
