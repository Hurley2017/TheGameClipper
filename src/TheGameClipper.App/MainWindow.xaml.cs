using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using TheGameClipper.App.ViewModels;
using TheGameClipper.Core.Models;

namespace TheGameClipper.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _playheadTimer;
    private bool _isPlaying;
    private bool _isDraggingSlider;
    private bool _mediaIsOpen;
    private bool _useFfmpegFramePreview;
    private double? _pendingSeekSeconds;
    private double? _stopAtSeconds;
    private string? _loadedMediaPath;
    private double _currentDurationSeconds;
    private VideoSourceItem? _activeVideoModel;
    private CancellationTokenSource? _framePreviewCts;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.ActiveVideoChanged += OnActiveVideoChanged;
        _viewModel.ActiveClipSeekRequested += OnActiveClipSeekRequested;

        _playheadTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _playheadTimer.Tick += PlayheadTimer_Tick;

        Loaded += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_viewModel.HardwareStatusDetail))
                await _viewModel.ProbeHardwareAsync();
            if (App.StartupPaths.Length > 0)
                await _viewModel.AddPathsAsync(App.StartupPaths);
        };
    }

    private void OnActiveVideoChanged(VideoSourceItem? source)
    {
        _activeVideoModel = source;
        if (source is null || !File.Exists(source.FilePath))
        {
            _framePreviewCts?.Cancel();
            PreviewPlayer.Stop();
            PreviewPlayer.Source = null;
            FallbackPreviewFrame.Source = null;
            FallbackPreviewFrame.Visibility = Visibility.Collapsed;
            PreviewPlayer.Visibility = Visibility.Visible;
            _loadedMediaPath = null;
            _useFfmpegFramePreview = false;
            _isPlaying = false;
            PlayPauseBtn.Content = "Play";
            PlayerOverlayPlaceholder.Visibility = Visibility.Visible;
            ActivePlayerBadge.Text = "No video loaded";
            SignalTimelineCanvas.Children.Clear();
            return;
        }

        if (!string.Equals(_loadedMediaPath, source!.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            _framePreviewCts?.Cancel();
            _loadedMediaPath = source.FilePath;
            _mediaIsOpen = false;
            _useFfmpegFramePreview = false;
            FallbackPreviewFrame.Source = null;
            FallbackPreviewFrame.Visibility = Visibility.Collapsed;
            PreviewPlayer.Visibility = Visibility.Visible;
            _pendingSeekSeconds = null;
            _stopAtSeconds = null;
            PreviewPlayer.Source = new Uri(source.FilePath);
            PreviewPlayer.Volume = VolumeSlider.Value;
            PreviewPlayer.Play();
            PreviewPlayer.Pause();
            _isPlaying = false;
            PlayPauseBtn.Content = "Play";
            PlayerOverlayPlaceholder.Visibility = Visibility.Collapsed;
            ActivePlayerBadge.Text = source.FileName;
        }

        _currentDurationSeconds = source.DurationSeconds;
        if (_currentDurationSeconds > 0)
        {
            TimelineSlider.Maximum = _currentDurationSeconds;
            TotalTimeText.Text = FormatTime(_currentDurationSeconds);
        }

        DrawSignalTimeline();
    }

    private void OnActiveClipSeekRequested(ClipCandidate? clip)
    {
        if (clip is null || _loadedMediaPath is null) return;
        _stopAtSeconds = null;
        SeekToSeconds(clip.StartSeconds);
        ActivePlayerBadge.Text = $"{clip.SourceFileName} • {clip.Title} [{FormatTime(clip.StartSeconds)} - {FormatTime(clip.EndSeconds)}]";
        DrawSignalTimeline();
    }

    private void PreviewPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        _mediaIsOpen = true;
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            _currentDurationSeconds = PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            TimelineSlider.Maximum = Math.Max(1, _currentDurationSeconds);
            TotalTimeText.Text = FormatTime(_currentDurationSeconds);
            DrawSignalTimeline();
        }

        if (_pendingSeekSeconds.HasValue)
        {
            var target = _pendingSeekSeconds.Value;
            _pendingSeekSeconds = null;
            SeekToSeconds(target);
        }
    }

    private void PreviewPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        _stopAtSeconds = null;
        _playheadTimer.Stop();
        PlayPauseBtn.Content = "Play";
    }

    private void PreviewPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _isPlaying = false;
        _mediaIsOpen = false;
        _useFfmpegFramePreview = true;
        _playheadTimer.Stop();
        PlayPauseBtn.Content = "Play";
        PreviewPlayer.Visibility = Visibility.Collapsed;
        FallbackPreviewFrame.Visibility = Visibility.Visible;
        var target = _pendingSeekSeconds ?? 0;
        _pendingSeekSeconds = null;
        ActivePlayerBadge.Text = $"{_activeVideoModel?.FileName} (FFmpeg Frame Preview)";
        _ = LoadFallbackFrameAsync(target);
    }

    private void PlayheadTimer_Tick(object? sender, EventArgs e)
    {
        if (_isDraggingSlider || _loadedMediaPath is null) return;

        var pos = PreviewPlayer.Position.TotalSeconds;
        TimelineSlider.Value = Math.Clamp(pos, 0, TimelineSlider.Maximum);
        CurrentTimeText.Text = FormatTime(pos);

        if (_stopAtSeconds.HasValue && pos >= _stopAtSeconds.Value)
        {
            PausePlayback();
            _stopAtSeconds = null;
        }
    }

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_loadedMediaPath is null) return;
        if (_isPlaying)
        {
            PausePlayback();
        }
        else
        {
            _stopAtSeconds = null;
            StartPlayback();
        }
    }

    private void PlaySelectedClipBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedClip is null) return;
        SeekToSeconds(_viewModel.SelectedClip.StartSeconds);
        _stopAtSeconds = _viewModel.SelectedClip.EndSeconds;
        StartPlayback();
    }

    private void SeekBackBtn_Click(object sender, RoutedEventArgs e) =>
        SeekToSeconds(Math.Max(0, PreviewPlayer.Position.TotalSeconds - 2.0));

    private void SeekForwardBtn_Click(object sender, RoutedEventArgs e) =>
        SeekToSeconds(Math.Min(TimelineSlider.Maximum, PreviewPlayer.Position.TotalSeconds + 2.0));

    private void AddClipAtPlayheadBtn_Click(object sender, RoutedEventArgs e) =>
        _viewModel.AddManualClipAt(PreviewPlayer.Position.TotalSeconds);

    private void TimelineSlider_DragStart(object sender, MouseButtonEventArgs e) => _isDraggingSlider = true;

    private void TimelineSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = false;
        SeekToSeconds(TimelineSlider.Value);
    }

    private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isDraggingSlider)
            CurrentTimeText.Text = FormatTime(TimelineSlider.Value);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PreviewPlayer is not null)
            PreviewPlayer.Volume = VolumeSlider.Value;
    }

    private void SignalTimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawSignalTimeline();

    private void SignalTimelineCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentDurationSeconds <= 0 || SignalTimelineCanvas.ActualWidth <= 0) return;
        var pt = e.GetPosition(SignalTimelineCanvas);
        var targetSec = Math.Clamp(pt.X / SignalTimelineCanvas.ActualWidth * _currentDurationSeconds, 0, _currentDurationSeconds);
        _stopAtSeconds = null;
        SeekToSeconds(targetSec);
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            await _viewModel.AddPathsAsync(paths);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void StartPlayback()
    {
        PreviewPlayer.Play();
        _isPlaying = true;
        PlayPauseBtn.Content = "Pause";
        _playheadTimer.Start();
    }

    private void PausePlayback()
    {
        PreviewPlayer.Pause();
        _isPlaying = false;
        PlayPauseBtn.Content = "Play";
        _playheadTimer.Stop();
    }

    private void SeekToSeconds(double seconds)
    {
        if (_loadedMediaPath is null) return;
        var clamped = Math.Clamp(seconds, 0, Math.Max(0, _currentDurationSeconds));
        TimelineSlider.Value = clamped;
        CurrentTimeText.Text = FormatTime(clamped);

        if (_useFfmpegFramePreview)
        {
            _ = LoadFallbackFrameAsync(clamped);
            return;
        }

        if (!_mediaIsOpen)
        {
            _pendingSeekSeconds = seconds;
            return;
        }

        PreviewPlayer.Position = TimeSpan.FromSeconds(clamped);
    }

    private async Task LoadFallbackFrameAsync(double seconds)
    {
        var path = _loadedMediaPath;
        var ffmpeg = _viewModel.ProbeResult.FfmpegPath;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
            return;

        _framePreviewCts?.Cancel();
        _framePreviewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _framePreviewCts = cts;

        try
        {
            var bytes = await Task.Run(async () =>
            {
                using var proc = new Process();
                proc.StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                proc.StartInfo.ArgumentList.Add("-hide_banner");
                proc.StartInfo.ArgumentList.Add("-loglevel");
                proc.StartInfo.ArgumentList.Add("error");
                proc.StartInfo.ArgumentList.Add("-ss");
                proc.StartInfo.ArgumentList.Add(seconds.ToString("F2", CultureInfo.InvariantCulture));
                proc.StartInfo.ArgumentList.Add("-i");
                proc.StartInfo.ArgumentList.Add(path);
                proc.StartInfo.ArgumentList.Add("-frames:v");
                proc.StartInfo.ArgumentList.Add("1");
                proc.StartInfo.ArgumentList.Add("-vf");
                proc.StartInfo.ArgumentList.Add("scale='min(960,iw)':-2");
                proc.StartInfo.ArgumentList.Add("-q:v");
                proc.StartInfo.ArgumentList.Add("4");
                proc.StartInfo.ArgumentList.Add("-f");
                proc.StartInfo.ArgumentList.Add("image2pipe");
                proc.StartInfo.ArgumentList.Add("-vcodec");
                proc.StartInfo.ArgumentList.Add("mjpeg");
                proc.StartInfo.ArgumentList.Add("-");

                proc.Start();
                using var ms = new MemoryStream();
                await proc.StandardOutput.BaseStream.CopyToAsync(ms, cts.Token).ConfigureAwait(false);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return proc.ExitCode == 0 ? ms.ToArray() : [];
            }, cts.Token);

            if (cts.Token.IsCancellationRequested || bytes.Length == 0) return;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();

            FallbackPreviewFrame.Source = bmp;
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer scrub position.
        }
        catch
        {
            // Keep last valid frame on transient decode errors.
        }
    }

    private void DrawSignalTimeline()
    {
        SignalTimelineCanvas.Children.Clear();
        var width = SignalTimelineCanvas.ActualWidth;
        var height = SignalTimelineCanvas.ActualHeight;
        var source = _activeVideoModel;
        if (source is null || width <= 4 || height <= 4) return;

        var duration = Math.Max(source.DurationSeconds, _currentDurationSeconds);
        if (duration <= 0) return;

        // 1. Draw clip candidate spans in NVIDIA green background bands
        foreach (var clip in source.Clips)
        {
            var x1 = (clip.StartSeconds / duration) * width;
            var x2 = (clip.EndSeconds / duration) * width;
            var isFocused = _viewModel.SelectedClip?.Model.Id == clip.Id;
            var rect = new Rectangle
            {
                Width = Math.Max(2, x2 - x1),
                Height = height,
                Fill = new SolidColorBrush(Color.FromArgb(isFocused ? (byte)115 : (byte)55, 118, 185, 0)),
                Stroke = isFocused ? new SolidColorBrush(Color.FromRgb(163, 230, 53)) : null,
                StrokeThickness = isFocused ? 1 : 0
            };
            Canvas.SetLeft(rect, x1);
            Canvas.SetTop(rect, 0);
            SignalTimelineCanvas.Children.Add(rect);
        }

        // 2. Draw sampled audio spikes (top half, cyan) and motion spikes (bottom half, amber)
        var timeline = source.Timeline;
        if (timeline is null) return;

        var maxStep = Math.Max(1, timeline.AudioSamples.Count / 220);
        var cyanBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        for (int i = 0; i < timeline.AudioSamples.Count; i += maxStep)
        {
            var sample = timeline.AudioSamples[i];
            var norm = Math.Clamp((sample.RmsDb - (timeline.BaselineAudioRmsDb - 10)) / 30.0, 0.05, 1.0);
            var barH = norm * (height * 0.45);
            var bar = new Rectangle
            {
                Width = 2,
                Height = barH,
                Fill = cyanBrush
            };
            Canvas.SetLeft(bar, (sample.TimeSeconds / duration) * width);
            Canvas.SetTop(bar, (height * 0.5) - barH);
            SignalTimelineCanvas.Children.Add(bar);
        }

        var motionStep = Math.Max(1, timeline.MotionSamples.Count / 220);
        var amberBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        for (int i = 0; i < timeline.MotionSamples.Count; i += motionStep)
        {
            var m = timeline.MotionSamples[i];
            var norm = Math.Clamp(m.FrameDiffMean / Math.Max(5.0, timeline.BaselineMotionMean * 4.0), 0.05, 1.0);
            var barH = norm * (height * 0.45);
            var bar = new Rectangle
            {
                Width = 2,
                Height = barH,
                Fill = amberBrush
            };
            Canvas.SetLeft(bar, (m.TimeSeconds / duration) * width);
            Canvas.SetTop(bar, height * 0.5);
            SignalTimelineCanvas.Children.Add(bar);
        }
    }

    private static string FormatTime(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
