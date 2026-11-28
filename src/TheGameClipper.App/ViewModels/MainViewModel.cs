using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.App.ViewModels;

public sealed record EnumChoice<T>(T Value, string Label);

public sealed class MainViewModel : ObservableObject
{
    private readonly HardwareEncoderProbe _hardwareProbe = new();
    private readonly BatchPipelineService _pipeline = new();
    private readonly VideoClipExporter _exporter = new();
    private readonly WhisperDownloader _whisperDownloader = new();

    private CancellationTokenSource? _analysisCts;
    private CancellationTokenSource? _exportCts;
    private HardwareProbeResult _probeResult = new();

    private VideoSourceViewModel? _selectedSource;
    private ClipCandidateViewModel? _selectedClip;

    private bool _isAnalyzing;
    private bool _isExporting;
    private bool _isDownloadingWhisper;
    private bool _isSettingsOpen;
    private bool _showAllVideosClips = true;
    private string _hardwareStatusTitle = "Probing GPU & FFmpeg...";
    private string _hardwareStatusDetail = string.Empty;
    private bool _isNvencReady;
    private string _whisperStatusText = "Whisper: Checking...";
    private bool _isWhisperReady;
    private string _globalStatusText = "Ready — Drop game recordings or click Add Videos / Add Folder.";
    private double _exportProgressPercent;
    private string _exportStatusText = string.Empty;
    private string _intentSummaryText = string.Empty;

    private ClippingPreferences _preferences = new();
    private ExportSettings _exportSettings = new();

    public MainViewModel()
    {
        AddFilesCommand = new AsyncRelayCommand(AddFilesAsync, () => !IsAnalyzing);
        AddFolderCommand = new AsyncRelayCommand(AddFolderAsync, () => !IsAnalyzing);
        RemoveSelectedVideoCommand = new RelayCommand(RemoveSelectedVideo, () => SelectedSource is not null && !IsAnalyzing);
        ClearQueueCommand = new RelayCommand(ClearQueue, () => Sources.Count > 0 && !IsAnalyzing);

        AnalyzeAllCommand = new AsyncRelayCommand(AnalyzeAllAsync, () => Sources.Count > 0 && !IsAnalyzing && _probeResult.FfmpegAvailable);
        AutoClipCommand = new AsyncRelayCommand(AutoClipAsync, () => Sources.Count > 0 && !IsAnalyzing && _probeResult.FfmpegAvailable);
        CancelAnalysisCommand = new RelayCommand(() => _analysisCts?.Cancel(), () => IsAnalyzing);
        ApplyAndRescoreCommand = new RelayCommand(ApplyAndRescore, () => Sources.Count > 0);
        ToggleSettingsCommand = new RelayCommand(() => IsSettingsOpen = !IsSettingsOpen);

        SelectAllClipsCommand = new RelayCommand(() => SetAllClipsSelected(true), () => VisibleClips.Count > 0);
        DeselectAllClipsCommand = new RelayCommand(() => SetAllClipsSelected(false), () => VisibleClips.Count > 0);
        DeleteClipCommand = new RelayCommand(p => DeleteClip(p as ClipCandidateViewModel ?? SelectedClip), p => (p as ClipCandidateViewModel ?? SelectedClip) is not null);
        NudgeStartCommand = new RelayCommand(p => NudgeSelectedClipStart(Convert.ToDouble(p)));
        NudgeEndCommand = new RelayCommand(p => NudgeSelectedClipEnd(Convert.ToDouble(p)));

        ExportSelectedCommand = new AsyncRelayCommand(ExportSelectedAsync, () => !IsExporting && SelectedClipCount > 0 && _probeResult.FfmpegAvailable);
        CancelExportCommand = new RelayCommand(() => _exportCts?.Cancel(), () => IsExporting);
        BrowseOutputFolderCommand = new RelayCommand(BrowseOutputFolder);
        OpenOutputFolderCommand = new RelayCommand(OpenOutputFolder);

        ReProbeHardwareCommand = new AsyncRelayCommand(ProbeHardwareAsync);
        SetupWhisperCommand = new AsyncRelayCommand(SetupWhisperAsync, () => !IsDownloadingWhisper && !IsAnalyzing);
        SaveProjectCommand = new AsyncRelayCommand(SaveProjectAsync, () => Sources.Count > 0);
        LoadProjectCommand = new AsyncRelayCommand(LoadProjectAsync, () => !IsAnalyzing && !IsExporting);

        UpdateIntentSummary();
    }

    public ObservableCollection<VideoSourceViewModel> Sources { get; } = [];
    public ObservableCollection<ClipCandidateViewModel> VisibleClips { get; } = [];

    public IReadOnlyList<EnumChoice<ContentPreset>> AvailablePresets { get; } =
    [
        new(ContentPreset.BalancedHighlights, "Balanced Gaming Highlights"),
        new(ContentPreset.FpsCombatAndClutches, "FPS / Combat & Clutches"),
        new(ContentPreset.FunnyReactionsAndVoice, "Funny Reactions & Voice"),
        new(ContentPreset.HighActionMontage, "High-Action Montage (Fast Cuts)"),
        new(ContentPreset.SilenceTrimmedHighlights, "Silence-Trimmed Highlights"),
        new(ContentPreset.Custom, "Custom Weights")
    ];

    public IReadOnlyList<EnumChoice<EncoderPreference>> AvailableEncoders { get; } =
    [
        new(EncoderPreference.AutoPreferNvenc, "Auto (Prefer NVIDIA NVENC)"),
        new(EncoderPreference.NvencH264, "NVIDIA NVENC — H.264"),
        new(EncoderPreference.NvencHevc, "NVIDIA NVENC — HEVC (H.265)"),
        new(EncoderPreference.NvencAv1, "NVIDIA NVENC — AV1 (RTX 40+)"),
        new(EncoderPreference.QsvH264, "Intel Quick Sync — H.264"),
        new(EncoderPreference.QsvHevc, "Intel Quick Sync — HEVC"),
        new(EncoderPreference.AmfH264, "AMD AMF — H.264"),
        new(EncoderPreference.CpuX264, "CPU Software — x264"),
        new(EncoderPreference.CpuX265, "CPU Software — x265"),
        new(EncoderPreference.StreamCopy, "Lossless Stream Copy (Instant)")
    ];

    public IReadOnlyList<EnumChoice<NvencPreset>> AvailableNvencPresets { get; } =
    [
        new(NvencPreset.P1, "P1 (Fastest)"),
        new(NvencPreset.P2, "P2 (Faster)"),
        new(NvencPreset.P3, "P3 (Fast)"),
        new(NvencPreset.P4, "P4 (Balanced — Default)"),
        new(NvencPreset.P5, "P5 (Good Quality)"),
        new(NvencPreset.P6, "P6 (Higher Quality)"),
        new(NvencPreset.P7, "P7 (Maximum Quality)")
    ];

    public IReadOnlyList<EnumChoice<OutputAspectMode>> AvailableAspectModes { get; } =
    [
        new(OutputAspectMode.Original, "Original Aspect (16:9 / Native)"),
        new(OutputAspectMode.Vertical9x16Blur, "9:16 Vertical (Blurred BG)"),
        new(OutputAspectMode.Vertical9x16CenterCrop, "9:16 Vertical (Center Crop)")
    ];

    public AsyncRelayCommand AddFilesCommand { get; }
    public AsyncRelayCommand AddFolderCommand { get; }
    public RelayCommand RemoveSelectedVideoCommand { get; }
    public RelayCommand ClearQueueCommand { get; }
    public AsyncRelayCommand AnalyzeAllCommand { get; }
    public AsyncRelayCommand AutoClipCommand { get; }
    public RelayCommand CancelAnalysisCommand { get; }
    public RelayCommand ApplyAndRescoreCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }
    public RelayCommand SelectAllClipsCommand { get; }
    public RelayCommand DeselectAllClipsCommand { get; }
    public RelayCommand DeleteClipCommand { get; }
    public RelayCommand NudgeStartCommand { get; }
    public RelayCommand NudgeEndCommand { get; }
    public AsyncRelayCommand ExportSelectedCommand { get; }
    public RelayCommand CancelExportCommand { get; }
    public RelayCommand BrowseOutputFolderCommand { get; }
    public RelayCommand OpenOutputFolderCommand { get; }
    public AsyncRelayCommand ReProbeHardwareCommand { get; }
    public AsyncRelayCommand SetupWhisperCommand { get; }
    public AsyncRelayCommand SaveProjectCommand { get; }
    public AsyncRelayCommand LoadProjectCommand { get; }

    public event Action<VideoSourceItem?>? ActiveVideoChanged;
    public event Action<ClipCandidate?>? ActiveClipSeekRequested;

    public HardwareProbeResult ProbeResult => _probeResult;

    public VideoSourceViewModel? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (!SetProperty(ref _selectedSource, value)) return;
            RefreshVisibleClips();
            ActiveVideoChanged?.Invoke(value?.Model);
            RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public ClipCandidateViewModel? SelectedClip
    {
        get => _selectedClip;
        set
        {
            if (!SetProperty(ref _selectedClip, value)) return;
            if (value is not null)
            {
                var matchingSource = Sources.FirstOrDefault(s => s.Model.Id == value.Model.SourceId);
                if (matchingSource is not null && !ReferenceEquals(_selectedSource, matchingSource))
                {
                    _selectedSource = matchingSource;
                    OnPropertyChanged(nameof(SelectedSource));
                    ActiveVideoChanged?.Invoke(matchingSource.Model);
                }

                ActiveClipSeekRequested?.Invoke(value.Model);
            }
            RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowAllVideosClips
    {
        get => _showAllVideosClips;
        set
        {
            if (!SetProperty(ref _showAllVideosClips, value)) return;
            RefreshVisibleClips();
        }
    }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set => SetProperty(ref _isSettingsOpen, value);
    }

    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        private set
        {
            if (SetProperty(ref _isAnalyzing, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsExporting
    {
        get => _isExporting;
        private set
        {
            if (SetProperty(ref _isExporting, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsDownloadingWhisper
    {
        get => _isDownloadingWhisper;
        private set
        {
            if (SetProperty(ref _isDownloadingWhisper, value))
                RelayCommand.RaiseCanExecuteChanged();
        }
    }

    public string HardwareStatusTitle
    {
        get => _hardwareStatusTitle;
        private set => SetProperty(ref _hardwareStatusTitle, value);
    }

    public string HardwareStatusDetail
    {
        get => _hardwareStatusDetail;
        private set => SetProperty(ref _hardwareStatusDetail, value);
    }

    public bool IsNvencReady
    {
        get => _isNvencReady;
        private set => SetProperty(ref _isNvencReady, value);
    }

    public string WhisperStatusText
    {
        get => _whisperStatusText;
        private set => SetProperty(ref _whisperStatusText, value);
    }

    public bool IsWhisperReady
    {
        get => _isWhisperReady;
        private set => SetProperty(ref _isWhisperReady, value);
    }

    public string GlobalStatusText
    {
        get => _globalStatusText;
        private set => SetProperty(ref _globalStatusText, value);
    }

    public double ExportProgressPercent
    {
        get => _exportProgressPercent;
        private set => SetProperty(ref _exportProgressPercent, value);
    }

    public string ExportStatusText
    {
        get => _exportStatusText;
        private set => SetProperty(ref _exportStatusText, value);
    }

    public string IntentSummaryText
    {
        get => _intentSummaryText;
        private set => SetProperty(ref _intentSummaryText, value);
    }

    public int TotalClipCount => Sources.Sum(s => s.Model.Clips.Count);
    public int SelectedClipCount => Sources.Sum(s => s.Model.Clips.Count(c => c.IsSelected));
    public string ClipHeaderSummary => $"Clips ({SelectedClipCount} selected / {TotalClipCount} total)";

    // User Clipping Preferences bound properties
    public ContentPreset SelectedPreset
    {
        get => _preferences.Preset;
        set
        {
            if (_preferences.Preset == value) return;
            if (value != ContentPreset.Custom)
            {
                var prompt = _preferences.UserPrompt;
                var manual = _preferences.ManualRangesRaw;
                var useWhisper = _preferences.EnableWhisperTranscription;
                _preferences = UserIntentParser.CreatePresetDefaults(value);
                _preferences.UserPrompt = prompt;
                _preferences.ManualRangesRaw = manual;
                _preferences.EnableWhisperTranscription = useWhisper;
                NotifyAllPreferencesChanged();
            }
            else
            {
                _preferences.Preset = value;
                OnPropertyChanged();
            }
            UpdateIntentSummary();
        }
    }

    public string UserPrompt
    {
        get => _preferences.UserPrompt;
        set { if (_preferences.UserPrompt != value) { _preferences.UserPrompt = value; OnPropertyChanged(); UpdateIntentSummary(); } }
    }

    public string KeywordsRaw
    {
        get => _preferences.KeywordsRaw;
        set { if (_preferences.KeywordsRaw != value) { _preferences.KeywordsRaw = value; OnPropertyChanged(); } }
    }

    public string ManualRangesRaw
    {
        get => _preferences.ManualRangesRaw;
        set { if (_preferences.ManualRangesRaw != value) { _preferences.ManualRangesRaw = value; OnPropertyChanged(); UpdateIntentSummary(); } }
    }

    public double AudioSpikeWeight
    {
        get => _preferences.AudioSpikeWeight;
        set { _preferences.AudioSpikeWeight = Math.Round(value, 2); OnPropertyChanged(); }
    }

    public double LaughterBurstWeight
    {
        get => _preferences.LaughterBurstWeight;
        set { _preferences.LaughterBurstWeight = Math.Round(value, 2); OnPropertyChanged(); }
    }

    public double MotionBurstWeight
    {
        get => _preferences.MotionBurstWeight;
        set { _preferences.MotionBurstWeight = Math.Round(value, 2); OnPropertyChanged(); }
    }

    public double SpeechKeywordWeight
    {
        get => _preferences.SpeechKeywordWeight;
        set { _preferences.SpeechKeywordWeight = Math.Round(value, 2); OnPropertyChanged(); }
    }

    public double SilencePenaltyWeight
    {
        get => _preferences.SilencePenaltyWeight;
        set { _preferences.SilencePenaltyWeight = Math.Round(value, 2); OnPropertyChanged(); }
    }

    public double PreRollSeconds
    {
        get => _preferences.PreRollSeconds;
        set { _preferences.PreRollSeconds = Math.Round(value, 1); OnPropertyChanged(); }
    }

    public double PostRollSeconds
    {
        get => _preferences.PostRollSeconds;
        set { _preferences.PostRollSeconds = Math.Round(value, 1); OnPropertyChanged(); }
    }

    public double MinClipSeconds
    {
        get => _preferences.MinClipSeconds;
        set { _preferences.MinClipSeconds = Math.Round(value, 1); OnPropertyChanged(); }
    }

    public double MaxClipSeconds
    {
        get => _preferences.MaxClipSeconds;
        set { _preferences.MaxClipSeconds = Math.Round(value, 1); OnPropertyChanged(); }
    }

    public double MinScoreThreshold
    {
        get => _preferences.MinScoreThreshold;
        set { _preferences.MinScoreThreshold = Math.Round(value, 0); OnPropertyChanged(); }
    }

    public int MaxClipsPerVideo
    {
        get => _preferences.MaxClipsPerVideo;
        set { _preferences.MaxClipsPerVideo = Math.Clamp(value, 1, 100); OnPropertyChanged(); }
    }

    public bool TrimSilenceBoundaries
    {
        get => _preferences.TrimSilenceBoundaries;
        set { _preferences.TrimSilenceBoundaries = value; OnPropertyChanged(); }
    }

    public bool EnableWhisperTranscription
    {
        get => _preferences.EnableWhisperTranscription;
        set { _preferences.EnableWhisperTranscription = value; OnPropertyChanged(); }
    }

    // Export Settings bound properties
    public EncoderPreference SelectedEncoderPreference
    {
        get => _exportSettings.EncoderPreference;
        set { if (_exportSettings.EncoderPreference != value) { _exportSettings.EncoderPreference = value; OnPropertyChanged(); } }
    }

    public NvencPreset SelectedNvencPreset
    {
        get => _exportSettings.NvencPreset;
        set { if (_exportSettings.NvencPreset != value) { _exportSettings.NvencPreset = value; OnPropertyChanged(); } }
    }

    public int QualityCq
    {
        get => _exportSettings.QualityCq;
        set { _exportSettings.QualityCq = Math.Clamp(value, 10, 35); OnPropertyChanged(); }
    }

    public OutputAspectMode SelectedAspectMode
    {
        get => _exportSettings.AspectMode;
        set { if (_exportSettings.AspectMode != value) { _exportSettings.AspectMode = value; OnPropertyChanged(); } }
    }

    public bool UseHardwareDecode
    {
        get => _exportSettings.UseHardwareDecode;
        set { _exportSettings.UseHardwareDecode = value; OnPropertyChanged(); }
    }

    public bool EnableNvencAq
    {
        get => _exportSettings.EnableNvencSpatialTemporalAq;
        set { _exportSettings.EnableNvencSpatialTemporalAq = value; OnPropertyChanged(); }
    }

    public bool AutoFallbackOnEncoderFailure
    {
        get => _exportSettings.AutoFallbackOnEncoderFailure;
        set { _exportSettings.AutoFallbackOnEncoderFailure = value; OnPropertyChanged(); }
    }

    public bool CompileHighlightReel
    {
        get => _exportSettings.CompileHighlightReel;
        set { _exportSettings.CompileHighlightReel = value; OnPropertyChanged(); }
    }

    public string OutputDirectory
    {
        get => _exportSettings.OutputDirectory;
        set { _exportSettings.OutputDirectory = value; OnPropertyChanged(); }
    }

    public async Task ProbeHardwareAsync()
    {
        HardwareStatusTitle = "Probing GPU & FFmpeg...";
        _probeResult = await _hardwareProbe.ProbeAsync();

        var gpuNames = _probeResult.Gpus.Count > 0
            ? string.Join(" + ", _probeResult.Gpus.Select(g => g.Name))
            : "Unknown GPU";

        IsNvencReady = _probeResult.HasWorkingNvenc;

        if (!_probeResult.FfmpegAvailable)
        {
            HardwareStatusTitle = "FFmpeg Not Found";
            HardwareStatusDetail = "Install FFmpeg (e.g. winget install Gyan.FFmpeg) to enable video analysis & export.";
        }
        else if (_probeResult.HasWorkingNvenc)
        {
            var nvencCodecs = new[] { "h264_nvenc", "hevc_nvenc", "av1_nvenc" }
                .Where(e => _probeResult.VerifiedEncoders.Contains(e));
            HardwareStatusTitle = $"NVIDIA NVENC Ready ({_probeResult.RecommendedFfmpegEncoder})";
            HardwareStatusDetail = $"GPU: {gpuNames} | Verified: {string.Join(", ", nvencCodecs)} | CUDA Decode: {(_probeResult.HasWorkingCudaDecode ? "On" : "Off")}";
        }
        else
        {
            HardwareStatusTitle = $"Fallback Active: {_probeResult.RecommendedFfmpegEncoder}";
            HardwareStatusDetail = $"GPU: {gpuNames} | NVENC unavailable on this GPU | Verified: {string.Join(", ", _probeResult.VerifiedEncoders)}";
        }

        IsWhisperReady = _probeResult.WhisperAvailable;
        WhisperStatusText = _probeResult.WhisperAvailable
            ? $"Whisper Ready ({Path.GetFileName(_probeResult.WhisperModelPath)})"
            : "Whisper Optional (Click Setup)";

        RelayCommand.RaiseCanExecuteChanged();
    }

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var files = BatchPipelineService.EnumerateVideoFiles(paths)
            .Where(f => !Sources.Any(s => s.FilePath.Equals(f, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (files.Count == 0)
        {
            GlobalStatusText = "No new supported video files found.";
            return;
        }

        GlobalStatusText = $"Adding {files.Count} recording(s)...";
        foreach (var file in files)
        {
            var placeholder = new VideoSourceItem
            {
                FilePath = file,
                FileSizeBytes = new FileInfo(file).Length,
                Status = VideoAnalysisStatus.Probing,
                StatusMessage = "Probing metadata..."
            };
            var vm = new VideoSourceViewModel(placeholder);
            Sources.Add(vm);
            SelectedSource ??= vm;

            if (_probeResult.FfprobeAvailable)
            {
                try
                {
                    var probed = await _pipeline.ProbeVideoAsync(file, _probeResult);
                    placeholder.DurationSeconds = probed.DurationSeconds;
                    placeholder.Width = probed.Width;
                    placeholder.Height = probed.Height;
                    placeholder.Fps = probed.Fps;
                    placeholder.VideoCodec = probed.VideoCodec;
                    placeholder.PixelFormat = probed.PixelFormat;
                    placeholder.AudioCodec = probed.AudioCodec;
                    placeholder.AudioChannels = probed.AudioChannels;
                    placeholder.AudioSampleRate = probed.AudioSampleRate;
                    placeholder.Status = VideoAnalysisStatus.Pending;
                    placeholder.StatusMessage = "Queued for analysis";
                }
                catch (Exception ex)
                {
                    placeholder.Status = VideoAnalysisStatus.Error;
                    placeholder.ErrorMessage = ex.Message;
                    placeholder.StatusMessage = "Probe failed";
                }
            }
            else
            {
                placeholder.Status = VideoAnalysisStatus.Pending;
                placeholder.StatusMessage = "Queued (ffprobe missing)";
            }

            vm.RefreshFromModel();
        }

        GlobalStatusText = $"Queue ready: {Sources.Count} recording(s) loaded.";
        RelayCommand.RaiseCanExecuteChanged();
    }

    public void AddManualClipAt(double playheadSeconds)
    {
        if (SelectedSource is null) return;
        var dur = Math.Max(1.0, SelectedSource.DurationSeconds);
        var start = Math.Max(0, playheadSeconds - 7.0);
        var end = Math.Min(dur, start + 14.0);
        if (end - start < 1.5) return;

        var clip = new ClipCandidate
        {
            SourceId = SelectedSource.Model.Id,
            SourceFilePath = SelectedSource.FilePath,
            StartSeconds = Math.Round(start, 2),
            EndSeconds = Math.Round(end, 2),
            PeakSeconds = Math.Round(playheadSeconds, 2),
            Score = 100,
            Title = $"Manual Clip @ {TimeSpan.FromSeconds(playheadSeconds):mm\\:ss}",
            ReasonSummary = "Added manually at playhead",
            SignalTags = ["Manual"],
            IsManual = true,
            IsSelected = true
        };

        SelectedSource.Model.Clips.Add(clip);
        SelectedSource.Model.Clips = SelectedSource.Model.Clips.OrderBy(c => c.StartSeconds).ToList();
        SelectedSource.RefreshFromModel();
        RefreshVisibleClips();
        SelectedClip = VisibleClips.FirstOrDefault(v => v.Model.Id == clip.Id);
        ActiveVideoChanged?.Invoke(SelectedSource.Model);
    }

    private async Task AddFilesAsync()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Select Game Recordings",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.ts;*.m4v;*.flv;*.wmv|All Files|*.*"
        };

        if (dlg.ShowDialog() == true)
            await AddPathsAsync(dlg.FileNames);
    }

    private async Task AddFolderAsync()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Folder Containing Game Recordings",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
            await AddPathsAsync(dlg.FolderNames);
    }

    private void RemoveSelectedVideo()
    {
        if (SelectedSource is null) return;
        var idx = Sources.IndexOf(SelectedSource);
        Sources.Remove(SelectedSource);
        SelectedSource = Sources.Count > 0 ? Sources[Math.Clamp(idx, 0, Sources.Count - 1)] : null;
        RefreshVisibleClips();
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void ClearQueue()
    {
        Sources.Clear();
        SelectedSource = null;
        VisibleClips.Clear();
        UpdateClipHeaderCounts();
        GlobalStatusText = "Queue cleared.";
        RelayCommand.RaiseCanExecuteChanged();
    }

    private async Task AutoClipAsync()
    {
        if (Sources.Count == 0) return;

        // If any recordings haven't been analyzed yet (or failed earlier), analyze those first,
        // otherwise re-score all existing timelines immediately with the latest user prompt/rules.
        var unanalyzed = Sources
            .Where(s => s.Model.Timeline is null || s.Model.Status != VideoAnalysisStatus.Ready)
            .Select(s => s.Model)
            .ToList();

        if (unanalyzed.Count == 0)
        {
            ApplyAndRescore();
            return;
        }

        IsAnalyzing = true;
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();
        GlobalStatusText = $"Analyzing {unanalyzed.Count} recording(s) locally...";

        try
        {
            await _pipeline.AnalyzeBatchAsync(
                unanalyzed,
                _preferences,
                _probeResult,
                updated => Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    var vm = Sources.FirstOrDefault(s => s.Model.Id == updated.Id);
                    vm?.RefreshFromModel();
                    if (updated.Status == VideoAnalysisStatus.Ready)
                    {
                        RefreshVisibleClips();
                        if (ReferenceEquals(SelectedSource?.Model, updated))
                            ActiveVideoChanged?.Invoke(updated);
                    }
                }),
                _analysisCts.Token);

            // Re-score any previously analyzed items too so every video matches current user input.
            _pipeline.RescoreAll(Sources.Select(s => s.Model), _preferences);
            foreach (var src in Sources)
                src.RefreshFromModel();

            RefreshVisibleClips();
            if (SelectedSource is not null)
                ActiveVideoChanged?.Invoke(SelectedSource.Model);

            GlobalStatusText = $"Ready — {TotalClipCount} clip(s) matched across {Sources.Count} video(s).";
        }
        catch (OperationCanceledException)
        {
            GlobalStatusText = "Analysis cancelled.";
        }
        catch (Exception ex)
        {
            GlobalStatusText = $"Analysis error: {ex.Message}";
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private async Task AnalyzeAllAsync()
    {
        if (Sources.Count == 0) return;

        IsAnalyzing = true;
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();
        GlobalStatusText = "Analyzing recordings (audio, silence, motion & optional Whisper)...";

        try
        {
            var models = Sources.Select(s => s.Model).ToList();
            await _pipeline.AnalyzeBatchAsync(
                models,
                _preferences,
                _probeResult,
                updated => Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    var vm = Sources.FirstOrDefault(s => s.Model.Id == updated.Id);
                    vm?.RefreshFromModel();
                    if (updated.Status == VideoAnalysisStatus.Ready)
                    {
                        RefreshVisibleClips();
                        if (ReferenceEquals(SelectedSource?.Model, updated))
                            ActiveVideoChanged?.Invoke(updated);
                    }
                }),
                _analysisCts.Token);

            RefreshVisibleClips();
            if (SelectedSource is not null)
                ActiveVideoChanged?.Invoke(SelectedSource.Model);

            GlobalStatusText = $"Analysis complete — {TotalClipCount} clip candidate(s) ready across {Sources.Count} video(s).";
        }
        catch (OperationCanceledException)
        {
            GlobalStatusText = "Analysis cancelled.";
        }
        catch (Exception ex)
        {
            GlobalStatusText = $"Analysis error: {ex.Message}";
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private void ApplyAndRescore()
    {
        _pipeline.RescoreAll(Sources.Select(s => s.Model), _preferences);
        foreach (var src in Sources)
            src.RefreshFromModel();

        RefreshVisibleClips();
        if (SelectedSource is not null)
            ActiveVideoChanged?.Invoke(SelectedSource.Model);

        UpdateIntentSummary();
        GlobalStatusText = $"Re-scored clips from user input — {TotalClipCount} clip(s) matched.";
    }

    private async Task ExportSelectedAsync()
    {
        var allSelected = Sources.SelectMany(s => s.Model.Clips).Where(c => c.IsSelected).ToList();
        if (allSelected.Count == 0) return;

        IsExporting = true;
        ExportProgressPercent = 0;
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();

        var chain = HardwareEncoderProbe.BuildEncoderChain(
            _exportSettings.EncoderPreference,
            _probeResult,
            _exportSettings.AutoFallbackOnEncoderFailure);
        ExportStatusText = $"Starting export with {chain[0]}...";
        GlobalStatusText = $"Exporting {allSelected.Count} clip(s) via {chain[0]}...";

        try
        {
            var progress = new Progress<ExportProgress>(p =>
            {
                ExportProgressPercent = p.OverallPercent;
                ExportStatusText = $"{p.StatusMessage} ({p.ClipPercent:F0}%{(p.SpeedText is not null ? $" • {p.SpeedText}" : "")})";
                foreach (var cv in VisibleClips)
                    cv.RefreshStatus();
            });

            var result = await _exporter.ExportSelectedClipsAsync(
                allSelected,
                _exportSettings,
                _probeResult,
                progress,
                _exportCts.Token);

            foreach (var cv in VisibleClips)
                cv.RefreshStatus();

            ExportProgressPercent = 100;
            var fallbackNote = result.UsedFallbackEncoder ? " (used fallback encoder)" : string.Empty;
            var reelNote = result.CompiledReelPath is not null ? " + highlight reel compiled" : string.Empty;
            ExportStatusText = $"Exported {result.SucceededCount} clip(s), {result.FailedCount} failed{fallbackNote}{reelNote}.";
            GlobalStatusText = ExportStatusText;

            if (result.Errors.Count > 0)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, result.Errors.Take(5)),
                    "Export Warnings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            ExportStatusText = "Export cancelled.";
            GlobalStatusText = "Export cancelled.";
        }
        finally
        {
            IsExporting = false;
            RelayCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task SetupWhisperAsync()
    {
        IsDownloadingWhisper = true;
        try
        {
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                WhisperStatusText = p.Status;
                GlobalStatusText = p.Status;
            });

            var (exe, model) = await _whisperDownloader.DownloadWhisperBundleAsync(useBaseModel: false, progress: progress);
            _probeResult.WhisperExePath = exe;
            _probeResult.WhisperModelPath = model;
            IsWhisperReady = true;
            WhisperStatusText = $"Whisper Ready ({Path.GetFileName(model)})";
            GlobalStatusText = "Local Whisper speech recognition installed and ready.";
        }
        catch (Exception ex)
        {
            WhisperStatusText = "Whisper setup failed";
            GlobalStatusText = $"Whisper download failed: {ex.Message}";
            MessageBox.Show(ex.Message, "Whisper Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsDownloadingWhisper = false;
        }
    }

    private async Task SaveProjectAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Clipper Project",
            Filter = "TheGameClipper Project|*.clipproj.json",
            FileName = $"GameClipper_{DateTime.Now:yyyyMMdd_HHmm}.clipproj.json"
        };
        if (dlg.ShowDialog() != true) return;

        var manifest = new ProjectManifest
        {
            Preferences = _preferences,
            ExportSettings = _exportSettings,
            Sources = Sources.Select(s => s.Model).ToList()
        };

        await _pipeline.SaveProjectAsync(dlg.FileName, manifest);
        GlobalStatusText = $"Saved project to {Path.GetFileName(dlg.FileName)}.";
    }

    private async Task LoadProjectAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Load Clipper Project",
            Filter = "TheGameClipper Project|*.clipproj.json|JSON Files|*.json"
        };
        if (dlg.ShowDialog() != true) return;

        var manifest = await _pipeline.LoadProjectAsync(dlg.FileName);
        if (manifest is null) return;

        _preferences = manifest.Preferences;
        _exportSettings = manifest.ExportSettings;
        Sources.Clear();
        foreach (var src in manifest.Sources)
            Sources.Add(new VideoSourceViewModel(src));

        SelectedSource = Sources.FirstOrDefault();
        NotifyAllPreferencesChanged();
        NotifyAllExportSettingsChanged();
        UpdateIntentSummary();
        RefreshVisibleClips();
        GlobalStatusText = $"Loaded project with {Sources.Count} video(s) and {TotalClipCount} clip(s).";
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void BrowseOutputFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose Output Folder for Exported Clips",
            InitialDirectory = Directory.Exists(OutputDirectory) ? OutputDirectory : null
        };
        if (dlg.ShowDialog() == true)
            OutputDirectory = dlg.FolderName;
    }

    private void OpenOutputFolder()
    {
        Directory.CreateDirectory(OutputDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = OutputDirectory,
            UseShellExecute = true
        });
    }

    private void SetAllClipsSelected(bool selected)
    {
        foreach (var clip in VisibleClips)
            clip.IsSelected = selected;
        UpdateClipHeaderCounts();
    }

    private void DeleteClip(ClipCandidateViewModel? clipVm)
    {
        if (clipVm is null) return;
        var source = Sources.FirstOrDefault(s => s.Model.Id == clipVm.Model.SourceId);
        source?.Model.Clips.Remove(clipVm.Model);
        source?.RefreshFromModel();
        VisibleClips.Remove(clipVm);
        if (ReferenceEquals(SelectedClip, clipVm))
            SelectedClip = VisibleClips.FirstOrDefault();
        UpdateClipHeaderCounts();
        if (SelectedSource is not null)
            ActiveVideoChanged?.Invoke(SelectedSource.Model);
    }

    private void NudgeSelectedClipStart(double deltaSeconds)
    {
        if (SelectedClip is null) return;
        SelectedClip.StartSeconds = Math.Max(0, SelectedClip.StartSeconds + deltaSeconds);
        ActiveClipSeekRequested?.Invoke(SelectedClip.Model);
        if (SelectedSource is not null)
            ActiveVideoChanged?.Invoke(SelectedSource.Model);
    }

    private void NudgeSelectedClipEnd(double deltaSeconds)
    {
        if (SelectedClip is null) return;
        var source = Sources.FirstOrDefault(s => s.Model.Id == SelectedClip.Model.SourceId);
        var maxDur = source is not null && source.DurationSeconds > 0 ? source.DurationSeconds : double.MaxValue;
        SelectedClip.EndSeconds = Math.Min(maxDur, SelectedClip.EndSeconds + deltaSeconds);
        if (SelectedSource is not null)
            ActiveVideoChanged?.Invoke(SelectedSource.Model);
    }

    private void RefreshVisibleClips()
    {
        var previousSelectedId = SelectedClip?.Model.Id;
        VisibleClips.Clear();

        IEnumerable<ClipCandidate> clips = ShowAllVideosClips
            ? Sources.SelectMany(s => s.Model.Clips)
            : (SelectedSource?.Model.Clips ?? Enumerable.Empty<ClipCandidate>());

        foreach (var clip in clips)
        {
            VisibleClips.Add(new ClipCandidateViewModel(clip, UpdateClipHeaderCounts));
        }

        if (previousSelectedId.HasValue)
            _selectedClip = VisibleClips.FirstOrDefault(c => c.Model.Id == previousSelectedId.Value);
        else
            _selectedClip = VisibleClips.FirstOrDefault();

        OnPropertyChanged(nameof(SelectedClip));
        UpdateClipHeaderCounts();
    }

    private void UpdateClipHeaderCounts()
    {
        OnPropertyChanged(nameof(TotalClipCount));
        OnPropertyChanged(nameof(SelectedClipCount));
        OnPropertyChanged(nameof(ClipHeaderSummary));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void UpdateIntentSummary()
    {
        var parsed = UserIntentParser.Parse(_preferences);
        IntentSummaryText = parsed.AppliedNotes.Count > 0
            ? $"Intent active: {string.Join(" • ", parsed.AppliedNotes)}"
            : "Tip: Describe what to clip (e.g. \"loud laughter, clutch, 'clip that', 15-25s, top 8\").";
    }

    private void NotifyAllPreferencesChanged()
    {
        OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(UserPrompt));
        OnPropertyChanged(nameof(KeywordsRaw));
        OnPropertyChanged(nameof(ManualRangesRaw));
        OnPropertyChanged(nameof(AudioSpikeWeight));
        OnPropertyChanged(nameof(LaughterBurstWeight));
        OnPropertyChanged(nameof(MotionBurstWeight));
        OnPropertyChanged(nameof(SpeechKeywordWeight));
        OnPropertyChanged(nameof(SilencePenaltyWeight));
        OnPropertyChanged(nameof(PreRollSeconds));
        OnPropertyChanged(nameof(PostRollSeconds));
        OnPropertyChanged(nameof(MinClipSeconds));
        OnPropertyChanged(nameof(MaxClipSeconds));
        OnPropertyChanged(nameof(MinScoreThreshold));
        OnPropertyChanged(nameof(MaxClipsPerVideo));
        OnPropertyChanged(nameof(TrimSilenceBoundaries));
        OnPropertyChanged(nameof(EnableWhisperTranscription));
    }

    private void NotifyAllExportSettingsChanged()
    {
        OnPropertyChanged(nameof(SelectedEncoderPreference));
        OnPropertyChanged(nameof(SelectedNvencPreset));
        OnPropertyChanged(nameof(QualityCq));
        OnPropertyChanged(nameof(SelectedAspectMode));
        OnPropertyChanged(nameof(UseHardwareDecode));
        OnPropertyChanged(nameof(EnableNvencAq));
        OnPropertyChanged(nameof(AutoFallbackOnEncoderFailure));
        OnPropertyChanged(nameof(CompileHighlightReel));
        OnPropertyChanged(nameof(OutputDirectory));
    }
}
