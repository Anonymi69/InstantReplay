using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InstantReplay.Models;
using InstantReplay.Services;

namespace InstantReplay.GUI;

/// <summary>
/// Standalone WPF replay player. Only one instance is created by MainWindow at a time.
/// </summary>
public sealed partial class ReplayPlayerWindow : Window
{
    private readonly DispatcherTimer _pollTimer;
    private bool _mediaOpened;
    private bool _isPlaying;
    private bool _pendingPlay = true;
    private bool _updatingUi;
    private bool _seeking;
    private bool _releasing;
    private bool _closed;
    private bool _fullScreen;
    private WindowState _restoreState = WindowState.Normal;
    private WindowStyle _restoreStyle = WindowStyle.SingleBorderWindow;

    public ReplayPlayerWindow(Window owner, ReplayItem item)
    {
        InitializeComponent();
        Owner = owner;
        Item = item;
        Title = $"{Path.GetFileName(item.VideoPath)} - Instant Replay";

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _pollTimer.Tick += (_, _) => UpdatePosition();
        Media.Volume = 1;
        SetPlayGlyph(false);
        SetMuteGlyph(false);
        LoadIcon();
    }

    public ReplayItem Item { get; }

    public bool IsFor(ReplayItem item) =>
        ReferenceEquals(Item, item) ||
        string.Equals(Item.VideoPath, item.VideoPath, StringComparison.OrdinalIgnoreCase);

    public void Open()
    {
        if (!File.Exists(Item.VideoPath))
        {
            Fail("This replay no longer exists.");
            return;
        }

        try
        {
            _mediaOpened = false;
            _isPlaying = false;
            _pendingPlay = true;
            StatusText.Visibility = Visibility.Collapsed;
            Media.Source = new Uri(Item.VideoPath, UriKind.Absolute);
            Media.Play();
        }
        catch (Exception ex)
        {
            Logger.Warn($"[Player] Could not open '{Item.VideoPath}': {ex.Message}");
            Fail("The replay could not be opened.");
        }
    }

    public async Task CloseAndWaitAsync()
    {
        if (_closed) return;

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onClosed = (_, _) => done.TrySetResult(true);
        Closed += onClosed;

        ReleaseMedia();
        try { Close(); }
        catch (Exception ex) { Logger.Warn($"[Player] Close failed: {ex.Message}"); done.TrySetResult(true); }

        if (!_closed) await Task.WhenAny(done.Task, Task.Delay(1000));
        Closed -= onClosed;
    }

    private void Media_MediaOpened(object sender, RoutedEventArgs e)
    {
        _mediaOpened = true;
        double duration = Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan.TotalSeconds : 0;
        SeekSlider.Maximum = Math.Max(0.1, duration);
        StatusText.Visibility = Visibility.Collapsed;

        if (_pendingPlay)
        {
            _pendingPlay = false;
            Media.Play();
            _isPlaying = true;
            SetPlayGlyph(true);
        }

        UpdatePosition();
        _pollTimer.Start();
        Focus();
    }

    private void Media_MediaEnded(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        SetPlayGlyph(false, replay: true);
        UpdatePosition();
    }

    private void Media_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        Logger.Warn($"[Player] Media failed: {e.ErrorException.Message}");
        _mediaOpened = false;
        _isPlaying = false;
        _pollTimer.Stop();
        SetPlayGlyph(false);
        Fail("Windows Media Player could not play this replay.");
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void MuteButton_Click(object sender, RoutedEventArgs e) => SetMuted(!Media.IsMuted);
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
                Seek(Media.Position.TotalSeconds - 5);
                e.Handled = true;
                break;
            case Key.Right:
                Seek(Media.Position.TotalSeconds + 5);
                e.Handled = true;
                break;
            case Key.M:
                SetMuted(!Media.IsMuted);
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
        ReleaseMedia();
    }

    private void TogglePlay()
    {
        if (!_mediaOpened) return;

        double duration = Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (duration > 0 && Media.Position.TotalSeconds >= duration - 0.25)
            Media.Position = TimeSpan.Zero;

        if (_isPlaying)
        {
            Media.Pause();
            _isPlaying = false;
        }
        else
        {
            Media.Play();
            _isPlaying = true;
        }

        SetPlayGlyph(_isPlaying);
    }

    private void Seek(double seconds)
    {
        if (!_mediaOpened) return;
        double max = Math.Max(0, SeekSlider.Maximum);
        double value = double.IsNaN(seconds) ? 0 : Math.Min(max, Math.Max(0, seconds));
        try { Media.Position = TimeSpan.FromSeconds(value); }
        catch (Exception ex) { Logger.Warn($"[Player] Seek failed: {ex.Message}"); }
    }

    private void SetMuted(bool muted)
    {
        Media.IsMuted = muted;
        SetMuteGlyph(muted || Media.Volume <= 0.001);
    }

    private void ToggleFullscreen()
    {
        try
        {
            if (!_fullScreen)
            {
                _restoreState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState;
                _restoreStyle = WindowStyle;
                WindowStyle = WindowStyle.None;
                WindowState = WindowState.Maximized;
                _fullScreen = true;
            }
            else
            {
                WindowState = _restoreState;
                WindowStyle = _restoreStyle;
                _fullScreen = false;
            }
        }
        catch (Exception ex) { Logger.Warn($"[Player] Fullscreen toggle failed: {ex.Message}"); }
    }

    private void CloseNow()
    {
        ReleaseMedia();
        try { Close(); }
        catch (Exception ex) { Logger.Warn($"[Player] Close failed: {ex.Message}"); }
    }

    private void ReleaseMedia()
    {
        if (_releasing) return;
        _releasing = true;

        _pollTimer.Stop();
        try { Media.Stop(); } catch { }
        try { Media.Close(); } catch { }
        try { Media.Source = null; } catch { }
    }

    private void UpdatePosition()
    {
        if (_updatingUi || _seeking || !_mediaOpened) return;

        try
        {
            double position = Media.Position.TotalSeconds;
            double duration = Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan.TotalSeconds : 0;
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

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingUi || _seeking || !_mediaOpened) return;
        Seek(e.NewValue);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingUi) return;
        double value = double.IsNaN(e.NewValue) ? 0 : Math.Min(1, Math.Max(0, e.NewValue));
        Media.Volume = value;
        SetMuteGlyph(Media.IsMuted || value <= 0.001);
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _seeking = true;
    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        Seek(SeekSlider.Value);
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
