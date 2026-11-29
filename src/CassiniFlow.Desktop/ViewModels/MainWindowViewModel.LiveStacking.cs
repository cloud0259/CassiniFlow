using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CassiniFlow.Desktop.Localization;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Serialization;

namespace CassiniFlow.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    private ILiveStackingUseCase? _liveStackingUseCase;
    private ILiveCaptureProfileStore? _liveProfileStore;
    private IObservatoryAutomationUseCase? _observatoryAutomation;
    private bool _initializingLiveSettings;
    private LiveDisplayOutput? _pendingLiveRender;
    private int _liveRenderScheduled;
    private int _cameraControlsPushPending;
    private bool _updatingVideoProgressFromTelemetry;
    private bool _updatingPauseFromTelemetry;
    private long _expectedPauseRevision;
    private CancellationTokenSource? _serRecordingCts;

    public ObservableCollection<CameraDeviceInfo> AvailableCameras { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectedCameraLocalVideo))]
    [NotifyPropertyChangedFor(nameof(IsSelectedCameraHardware))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnectCamera))]
    private CameraDeviceInfo? _selectedCamera;
    [ObservableProperty] private bool _showSimulatedCameras = false;
    [ObservableProperty] private bool _liveAutoReconnectCamera = true;
    [ObservableProperty] private string _liveAlpacaHost = "127.0.0.1";
    [ObservableProperty] private int _liveAlpacaPort = 11111;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectCameraButtonText))]
    [NotifyPropertyChangedFor(nameof(CanStartLiveStacking))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnectCamera))]
    private bool _isLiveCameraConnected;

    public bool IsSelectedCameraLocalVideo => SelectedCamera?.IsLocalVideo == true;
    public bool IsSelectedCameraHardware => SelectedCamera is { IsSimulated: false, IsLocalVideo: false };

    // 0. Contrôles Source Vidéo Locale (façon SharpCap Test Camera)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveVideoFileName))]
    private string _liveVideoFilePath = string.Empty;

    public string LiveVideoFileName => string.IsNullOrWhiteSpace(LiveVideoFilePath)
        ? Loc.Get("LiveStacking.NoVideoSelected")
        : Path.GetFileName(LiveVideoFilePath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveVideoProgressText))]
    private int _liveVideoCurrentFrame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveVideoProgressText))]
    [NotifyPropertyChangedFor(nameof(LiveVideoMaxFrameIndex))]
    private int _liveVideoTotalFrames;

    public int LiveVideoMaxFrameIndex => Math.Max(0, LiveVideoTotalFrames - 1);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveVideoPauseButtonText))]
    private bool _liveVideoIsPaused;

    [ObservableProperty] private bool _liveVideoLoop = true;
    [ObservableProperty] private bool _liveVideoResetStackOnLoop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveVideoCustomFpsMode))]
    private int _liveVideoSpeedModeIndex; // 0: Native, 1: Custom, 2: Max

    [ObservableProperty] private int _liveVideoCustomFps = 30;
    [ObservableProperty] private int _liveVideoBayerOverrideIndex; // 0: Auto, 1: Mono, 2: RGGB, 3: BGGR, 4: GBRG, 5: GRBG

    public bool IsLiveVideoCustomFpsMode => LiveVideoSpeedModeIndex == 1;
    public string LiveVideoPauseButtonText => LiveVideoIsPaused
        ? Loc.Get("LiveStacking.VideoResume")
        : Loc.Get("LiveStacking.VideoPause");
    public string LiveVideoProgressText => LiveVideoTotalFrames > 0
        ? Loc.Format("LiveStacking.VideoProgress", Math.Clamp(LiveVideoCurrentFrame, 0, LiveVideoTotalFrames), LiveVideoTotalFrames)
        : "—";

    public event Action? RequestSelectLiveVideoFile;

    [RelayCommand]
    public void BrowseLiveVideoFile() => RequestSelectLiveVideoFile?.Invoke();

    [RelayCommand]
    public void ToggleLiveVideoPause()
    {
        LiveVideoIsPaused = !LiveVideoIsPaused;
    }

    public bool LoadLiveVideoFile(string filePath)
    {
        if (_liveStackingUseCase is null || string.IsNullOrWhiteSpace(filePath)) return false;

        // Sélectionner automatiquement la caméra vidéo locale si elle n'est pas active
        if (!IsSelectedCameraLocalVideo)
        {
            if (IsLiveStackingActive)
            {
                _liveStackingUseCase.StopSession();
                IsLiveStackingActive = false;
            }
            if (IsLiveCameraConnected)
            {
                _liveStackingUseCase.DisconnectCamera();
                IsLiveCameraConnected = false;
            }

            var localCam = AvailableCameras.FirstOrDefault(c => c.IsLocalVideo);
            if (localCam is null)
            {
                RefreshLiveCameras();
                localCam = AvailableCameras.FirstOrDefault(c => c.IsLocalVideo);
            }
            if (localCam is not null)
            {
                SelectedCamera = localCam;
            }
        }

        var lvc = _liveStackingUseCase.LocalVideoControl;
        if (lvc is null) return false;

        if (!lvc.LoadVideoFile(filePath, out string? error))
        {
            ShowError(new InvalidOperationException(error ?? Loc.Get("LiveStacking.UnableToLoadVideo")));
            return false;
        }

        var state = lvc.GetPlaybackState();
        LiveVideoFilePath = filePath;
        LiveVideoCurrentFrame = 0;
        LiveVideoTotalFrames = state.TotalFrames;
        _updatingPauseFromTelemetry = true;
        try { LiveVideoIsPaused = false; }
        finally { _updatingPauseFromTelemetry = false; }
        LiveVideoBayerOverrideIndex = 0; // Auto-détection Bayer pour chaque nouveau fichier
        lvc.SetPaused(false);
        _expectedPauseRevision = lvc.GetPlaybackState().PauseRevision;
        lvc.SetLoop(LiveVideoLoop, LiveVideoResetStackOnLoop);
        lvc.SetPlaybackSpeed((LocalVideoPlaybackMode)LiveVideoSpeedModeIndex, LiveVideoCustomFps);
        lvc.SetBayerOverride(LocalVideoBayerOverride.Auto);

        if (IsLiveStackingActive)
        {
            _liveStackingUseCase.ResetStack();
        }
        else if (!IsLiveCameraConnected && SelectedCamera is { IsLocalVideo: true })
        {
            ToggleConnectCamera();
        }

        ViewerStatusText = Loc.Format("LiveStacking.LocalVideoLoaded", Path.GetFileName(filePath), state.Width, state.Height, state.TotalFrames);
        return true;
    }

    partial void OnLiveVideoIsPausedChanged(bool value)
    {
        if (_updatingPauseFromTelemetry) return;
        if (_liveStackingUseCase?.LocalVideoControl is { } lvc)
        {
            lvc.SetPaused(value);
            _expectedPauseRevision = lvc.GetPlaybackState().PauseRevision;
        }
    }
    partial void OnLiveVideoLoopChanged(bool value) => _liveStackingUseCase?.LocalVideoControl?.SetLoop(value, LiveVideoResetStackOnLoop);
    partial void OnLiveVideoResetStackOnLoopChanged(bool value) => _liveStackingUseCase?.LocalVideoControl?.SetLoop(LiveVideoLoop, value);
    partial void OnLiveVideoSpeedModeIndexChanged(int value) => _liveStackingUseCase?.LocalVideoControl?.SetPlaybackSpeed((LocalVideoPlaybackMode)value, LiveVideoCustomFps);
    partial void OnLiveVideoCustomFpsChanged(int value) => _liveStackingUseCase?.LocalVideoControl?.SetPlaybackSpeed((LocalVideoPlaybackMode)LiveVideoSpeedModeIndex, value);
    partial void OnLiveVideoBayerOverrideIndexChanged(int value) => _liveStackingUseCase?.LocalVideoControl?.SetBayerOverride((LocalVideoBayerOverride)value);

    partial void OnLiveVideoCurrentFrameChanged(int value)
    {
        if (!_updatingVideoProgressFromTelemetry)
        {
            SeekLiveVideoFrame(value);
        }
    }

    public void SeekLiveVideoFrame(int frameIndex)
    {
        _liveStackingUseCase?.LocalVideoControl?.SeekFrame(frameIndex);
    }

    [RelayCommand]
    public void RewindLiveVideo() => _liveStackingUseCase?.LocalVideoControl?.Rewind();

    [RelayCommand]
    public void StepBackLiveVideo() => _liveStackingUseCase?.LocalVideoControl?.StepFrame(-1);

    [RelayCommand]
    public void StepForwardLiveVideo() => _liveStackingUseCase?.LocalVideoControl?.StepFrame(1);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartStopLiveStackingButtonText))]
    [NotifyPropertyChangedFor(nameof(CanSwitchWorkflowMode))]
    [NotifyPropertyChangedFor(nameof(CanImportExportSettings))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnectCamera))]
    [NotifyPropertyChangedFor(nameof(CanStartPlanetarySequence))]
    private bool _isLiveStackingActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveRecordSerButtonText))]
    private bool _isLiveRecordingSer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveRecordSerButtonText))]
    private int _liveRecordedSerFrames;

    // 1. Contrôles d'Acquisition Caméra
    [ObservableProperty] private double _liveExposureMs = 10.0;
    [ObservableProperty] private int _liveGain = 250;
    [ObservableProperty] private int _liveOffset = 10;
    [ObservableProperty] private int _liveSelectedRoiIndex = 0; // 0: 480x360, 1: 640x480, 2: 800x600, 3: 1024x768, 4: Max
    [ObservableProperty] private int _liveSelectedBitDepthIndex = 0; // 0: 8-bit, 1: 16-bit
    [ObservableProperty] private int _liveWhiteBalanceR = 52;
    [ObservableProperty] private int _liveWhiteBalanceB = 95;
    [ObservableProperty] private int _liveUsbBandwidth = 80;
    [ObservableProperty] private bool _liveHighSpeedMode = true;

    // 2. Paramètres du Buffer Glissant Top-K & Alignement
    [ObservableProperty] private int _liveRollingBufferSize = 200;
    [ObservableProperty] private bool _liveQualityWeighting = true;
    [ObservableProperty] private bool _liveNormalizeBackground;
    [ObservableProperty] private bool _liveEnableSigmaClipping;
    [ObservableProperty] private double _liveSigmaThreshold = 3.0;
    [ObservableProperty] private int _liveSelectedAlignmentMethodIndex = 0; // 0: AutoHybrid, 1: PlanetCog, 2: Surface
    [ObservableProperty] private int _liveMaxDriftPixels = 120;
    [ObservableProperty] private bool _liveRejectClipped;

    // 3. Filtrage Qualité & Rejet Turbulence / Nuages
    [ObservableProperty] private bool _liveEnableQualityGate = true;
    [ObservableProperty] private int _liveKeepBestPercent = 30;
    [ObservableProperty] private bool _liveEnableCloudFilter = true;
    [ObservableProperty] private int _liveMaxBrightnessDropPercent = 35;
    [ObservableProperty] private bool _liveRejectOverexposed;

    // 4. Ondelettes en Direct (À Trous B3-spline 6 couches) & ADC Numérique
    private bool _suppressLiveOptionsPush;

    [ObservableProperty] private int _liveSelectedViewModeIndex = (int)LiveViewDisplayMode.SplitRawLiveVsStacked;
    [ObservableProperty] private bool _liveEnableSharpening = true;
    [ObservableProperty] private int _liveWaveletSelectedPresetIndex = (int)LiveWaveletPreset.Planetary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL1Text))]
    private double _liveWaveletL1 = 2.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL2Text))]
    private double _liveWaveletL2 = 4.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL3Text))]
    private double _liveWaveletL3 = 3.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL4Text))]
    private double _liveWaveletL4 = 2.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL5Text))]
    private double _liveWaveletL5 = 1.2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWaveletL6Text))]
    private double _liveWaveletL6 = 1.0;

    [ObservableProperty] private int _liveWaveletFineDenoisePercent = 25;
    [ObservableProperty] private int _liveWaveletChromaDenoisePercent = 35;
    [ObservableProperty] private double _liveWaveletSaturation = 1.0;
    [ObservableProperty] private bool _liveWaveletLinked;
    [ObservableProperty] private bool _liveWaveletLuminanceOnly = true;
    [ObservableProperty] private bool _liveWaveletBypassCompare;

    public string LiveWaveletL1Text => $"{LiveWaveletL1:0.0}×";
    public string LiveWaveletL2Text => $"{LiveWaveletL2:0.0}×";
    public string LiveWaveletL3Text => $"{LiveWaveletL3:0.0}×";
    public string LiveWaveletL4Text => $"{LiveWaveletL4:0.0}×";
    public string LiveWaveletL5Text => $"{LiveWaveletL5:0.0}×";
    public string LiveWaveletL6Text => $"{LiveWaveletL6:0.0}×";

    [ObservableProperty] private int _liveSharpeningBlendPercent = 30;
    [ObservableProperty] private double _liveUnsharpRadius = 1.5;
    [ObservableProperty] private double _liveUnsharpAmount = 1.2;
    [ObservableProperty] private bool _liveEnableDigitalAdc = true;
    [ObservableProperty] private bool _liveAutoDigitalAdc = true;
    [ObservableProperty] private double _liveDisplayGamma = 1.0;
    [ObservableProperty] private int _liveDisplayBlackPoint;
    [ObservableProperty] private int _liveDisplayWhitePoint = 255;

    [RelayCommand]
    public void ResetLiveWavelets()
    {
        ApplyWaveletPreset(LiveWaveletPreset.Neutral);
    }

    [RelayCommand]
    public void ToggleLiveWaveletCompare()
    {
        LiveWaveletBypassCompare = !LiveWaveletBypassCompare;
    }

    private void ApplyWaveletPreset(LiveWaveletPreset preset)
    {
        var cfg = LiveWaveletSettings.CreatePreset(preset);
        _suppressLiveOptionsPush = true;
        try
        {
            LiveWaveletSelectedPresetIndex = (int)preset;
            LiveWaveletL1 = cfg.Layers[0].Sharpen;
            LiveWaveletL2 = cfg.Layers[1].Sharpen;
            LiveWaveletL3 = cfg.Layers[2].Sharpen;
            LiveWaveletL4 = cfg.Layers[3].Sharpen;
            LiveWaveletL5 = cfg.Layers[4].Sharpen;
            LiveWaveletL6 = cfg.Layers[5].Sharpen;
            LiveWaveletFineDenoisePercent = (int)Math.Round(cfg.FineDenoise * 100.0);
            LiveWaveletChromaDenoisePercent = (int)Math.Round(cfg.ChromaDenoise * 100.0);
            LiveWaveletSaturation = cfg.Saturation;
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
        PushLiveStackingOptionsToEngine();
    }

    // 5. Enregistrement & Instantanés (Snapshots & SER)
    [ObservableProperty] private string _liveOutputDirectory = string.Empty;
    [ObservableProperty] private string _liveFilePrefix = "Jupiter_Live";
    [ObservableProperty] private int _liveSelectedSnapshotFormatIndex = 0; // 0: FITS 16-bit, 1: TIFF 16-bit
    [ObservableProperty] private bool _liveExportSharpened16BitTiff;

    public event Action? RequestSelectLiveOutputFolder;

    [RelayCommand]
    public void BrowseLiveOutputFolder()
    {
        RequestSelectLiveOutputFolder?.Invoke();
    }

    // 6. Télémétrie HUD
    [ObservableProperty] private string _liveHudCaptureFpsText = "Capture : 0.0 fps";
    [ObservableProperty] private string _liveHudStackFpsText = "Stack : 0.0 fps";
    [ObservableProperty] private string _liveHudBufferText = "Buffer Top-K : 0 / 200";
    [ObservableProperty] private string _liveHudAcceptedRejectedText = "Retenues : 0 | Rejetées : 0";
    [ObservableProperty] private string _liveHudSeeingText = "Seeing : —";
    [ObservableProperty] private string _liveHudSensorTempText = "Capteur : —";

    // Sections d'accordéon Live Stacking & Navigation Studio (Gauche / Centre-Bas / Droite)
    [ObservableProperty] private bool _isLiveSection1Expanded = true;
    [ObservableProperty] private bool _isLiveSection2Expanded = false;
    [ObservableProperty] private bool _isLiveSection3Expanded = true;
    [ObservableProperty] private bool _isLiveSection4Expanded = false;
    [ObservableProperty] private bool _isLiveSectionHistogramExpanded = true;
    [ObservableProperty] private bool _isLiveSectionCalibrationExpanded = false;
    [ObservableProperty] private bool _isLiveSectionFocusSeeingExpanded = false;
    [ObservableProperty] private bool _isLiveSectionAdvancedEnhancementExpanded = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveLeftCameraTab), nameof(IsLiveLeftCalibrationTab), nameof(IsLiveLeftHardwareTab))]
    private int _liveLeftTabIndex;

    public bool IsLiveLeftCameraTab => LiveLeftTabIndex == 0;
    public bool IsLiveLeftCalibrationTab => LiveLeftTabIndex == 1;
    public bool IsLiveLeftHardwareTab => LiveLeftTabIndex == 2;

    [RelayCommand]
    public void SetLiveLeftTab(string index)
    {
        if (int.TryParse(index, out int idx))
        {
            LiveLeftTabIndex = Math.Clamp(idx, 0, 2);
            if (LiveLeftTabIndex == 2 && AvailableMounts.Count == 0 && AvailableFocusers.Count == 0 && AvailableFilterWheels.Count == 0)
            {
                _ = RefreshHardwareAsync();
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveRightStackingTab), nameof(IsLiveRightProcessingTab), nameof(IsLiveRightDisplayTab), nameof(IsLiveRightCaptureTab))]
    private int _liveRightTabIndex;

    public bool IsLiveRightStackingTab => LiveRightTabIndex == 0;
    public bool IsLiveRightProcessingTab => LiveRightTabIndex == 1;
    public bool IsLiveRightDisplayTab => LiveRightTabIndex == 2;
    public bool IsLiveRightCaptureTab => LiveRightTabIndex == 3;

    [RelayCommand]
    public void SetLiveRightTab(string index)
    {
        if (int.TryParse(index, out int idx))
        {
            LiveRightTabIndex = Math.Clamp(idx, 0, 3);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveAnalysisDockToggleIcon))]
    private bool _isLiveAnalysisDockExpanded = true;

    public string LiveAnalysisDockToggleIcon => IsLiveAnalysisDockExpanded ? "▾" : "▴";

    [RelayCommand]
    public void ToggleLiveAnalysisDock() => IsLiveAnalysisDockExpanded = !IsLiveAnalysisDockExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveDockHistogramTab), nameof(IsLiveDockFocusTab), nameof(IsLiveDockSeeingTab), nameof(IsLiveDockAdcTab), nameof(IsLiveDockDriftTab))]
    private int _liveAnalysisDockTabIndex;

    public bool IsLiveDockHistogramTab => LiveAnalysisDockTabIndex == 0;
    public bool IsLiveDockFocusTab => LiveAnalysisDockTabIndex == 1;
    public bool IsLiveDockSeeingTab => LiveAnalysisDockTabIndex == 2;
    public bool IsLiveDockAdcTab => LiveAnalysisDockTabIndex == 3;
    public bool IsLiveDockDriftTab => LiveAnalysisDockTabIndex == 4;

    [RelayCommand]
    public void SetLiveAnalysisDockTab(string index)
    {
        if (int.TryParse(index, out int idx))
        {
            LiveAnalysisDockTabIndex = Math.Clamp(idx, 0, 4);
            if (!IsLiveAnalysisDockExpanded)
            {
                IsLiveAnalysisDockExpanded = true;
            }
        }
    }

    // 12. Lot 2 : ROI souris & Auto-ROI Tracking, Pixel Readout, Réticules & Collimation, Display FX, Ghosted Image, Drift Graph
    [ObservableProperty] private string _hoverPixelReadoutText = string.Empty;

    public void UpdateHoverPixelReadout(PixelReadoutInfo info)
    {
        HoverPixelReadoutText = info.IsColor
            ? $"({info.X},{info.Y}) R:{info.R16 >> 8} G:{info.G16 >> 8} B:{info.B16 >> 8} ({info.Mean3x3Percent:F0}%)"
            : $"({info.X},{info.Y}) V:{info.R16 >> 8} ({info.Mean3x3Percent:F0}%)";
    }

    public void ClearHoverPixelReadout() => HoverPixelReadoutText = string.Empty;

    [ObservableProperty] private bool _isLiveRoiDrawMode;
    [ObservableProperty] private bool _liveRoiEnabled;
    [ObservableProperty] private bool _liveRoiAutoTrack;
    [ObservableProperty] private int _liveRoiX;
    [ObservableProperty] private int _liveRoiY;
    [ObservableProperty] private int _liveRoiWidth = 320;
    [ObservableProperty] private int _liveRoiHeight = 320;
    [ObservableProperty] private string _liveRoiStatusText = string.Empty;

    public void ApplyLiveMouseRoi(int x, int y, int w, int h)
    {
        _suppressLiveOptionsPush = true;
        try
        {
            LiveRoiX = Math.Max(0, x);
            LiveRoiY = Math.Max(0, y);
            LiveRoiWidth = Math.Max(32, w);
            LiveRoiHeight = Math.Max(32, h);
            LiveRoiEnabled = true;
            IsLiveRoiDrawMode = false;
            LiveRoiStatusText = $"{LiveRoiWidth}×{LiveRoiHeight} @ ({LiveRoiX},{LiveRoiY})";
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
        PushLiveStackingOptionsToEngine();
    }

    [RelayCommand]
    public void ClearLiveRoi()
    {
        _suppressLiveOptionsPush = true;
        try
        {
            LiveRoiEnabled = false;
            IsLiveRoiDrawMode = false;
            LiveRoiX = 0;
            LiveRoiY = 0;
            LiveRoiStatusText = string.Empty;
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
        PushLiveStackingOptionsToEngine();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveCollimationMode))]
    private int _liveReticuleModeIndex;

    public bool IsLiveCollimationMode => LiveReticuleModeIndex == (int)LiveReticuleMode.Collimation;

    [ObservableProperty] private LiveCollimationMeasurement? _liveCollimationMeasurement;
    [ObservableProperty] private string _liveCollimationStatusText = string.Empty;

    [ObservableProperty] private int _liveChannelModeIndex;
    [ObservableProperty] private bool _liveInvertNegative;
    [ObservableProperty] private bool _liveFlipHorizontal;
    [ObservableProperty] private bool _liveFlipVertical;
    [ObservableProperty] private int _liveDisplayRotationIndex;

    [ObservableProperty] private bool _liveEnableGhostOverlay;
    [ObservableProperty] private int _liveGhostOpacityPercent = 40;
    [ObservableProperty] private bool _liveHasGhostFrame;

    [RelayCommand]
    public void CaptureLiveGhostFrame()
    {
        if (_liveStackingUseCase is null) return;
        if (_liveStackingUseCase.CaptureCurrentAsGhostFrame())
        {
            LiveHasGhostFrame = true;
            LiveEnableGhostOverlay = true;
        }
    }

    [RelayCommand]
    public void ClearLiveGhostFrame()
    {
        _liveStackingUseCase?.ClearGhostFrame();
        LiveHasGhostFrame = false;
        LiveEnableGhostOverlay = false;
    }

    [ObservableProperty] private double[]? _liveDriftHistoryX;
    [ObservableProperty] private double[]? _liveDriftHistoryY;
    [ObservableProperty] private double _liveDriftCurrentX;
    [ObservableProperty] private double _liveDriftCurrentY;
    [ObservableProperty] private string _liveDriftStatsText = string.Empty;

    [RelayCommand]
    public void ResetLiveDriftGraph()
    {
        _liveStackingUseCase?.ResetDriftGraph();
        LiveDriftHistoryX = null;
        LiveDriftHistoryY = null;
        LiveDriftCurrentX = 0;
        LiveDriftCurrentY = 0;
        LiveDriftStatsText = string.Empty;
    }

    // 7. Lot 1 : Pause Stack, Histogramme & Balance des Blancs
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseResumeLiveStackButtonText))]
    private bool _isLiveStackingPaused;

    public string PauseResumeLiveStackButtonText => IsLiveStackingPaused
        ? Loc.Get("LiveStacking.ResumeStack")
        : Loc.Get("LiveStacking.PauseStack");

    [RelayCommand]
    public void ToggleLiveStackPause()
    {
        if (_liveStackingUseCase is null) return;
        IsLiveStackingPaused = !IsLiveStackingPaused;
        _liveStackingUseCase.SetStackingPaused(IsLiveStackingPaused);
    }

    [ObservableProperty] private LiveHistogramData? _liveHistogramData;
    [ObservableProperty] private bool _liveHistogramLogScale;
    [ObservableProperty] private bool _liveHighlightOverExposed;
    [ObservableProperty] private int _liveOverExposedThreshold = 254;
    [ObservableProperty] private string _liveHistogramSaturatedText = "Saturés : 0.00 %";
    [ObservableProperty] private double _liveWbGainR = 1.0;
    [ObservableProperty] private double _liveWbGainG = 1.0;
    [ObservableProperty] private double _liveWbGainB = 1.0;

    [RelayCommand]
    public void AutoStretchLive()
    {
        if (_liveStackingUseCase is null) return;
        var res = _liveStackingUseCase.ComputeAndApplyAutoStretch();
        _suppressLiveOptionsPush = true;
        try
        {
            LiveDisplayBlackPoint = res.BlackPoint8Bit;
            LiveDisplayWhitePoint = res.WhitePoint8Bit;
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
    }

    [RelayCommand]
    public void AutoWbGrayWorldLive() => ApplyAutoWb(AutoWhiteBalanceMode.GrayWorld);

    [RelayCommand]
    public void AutoWbPlanetaryLive() => ApplyAutoWb(AutoWhiteBalanceMode.Planetary);

    private void ApplyAutoWb(AutoWhiteBalanceMode mode)
    {
        if (_liveStackingUseCase is null) return;
        var res = _liveStackingUseCase.ComputeAndApplyAutoWhiteBalance(mode);
        _suppressLiveOptionsPush = true;
        try
        {
            LiveWbGainR = Math.Round(res.GainR, 2);
            LiveWbGainG = Math.Round(res.GainG, 2);
            LiveWbGainB = Math.Round(res.GainB, 2);
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
    }

    [RelayCommand]
    public void ResetLiveDisplayLevelsAndWb()
    {
        if (_liveStackingUseCase is null) return;
        _liveStackingUseCase.ResetDisplayHistogramAndWb();
        _suppressLiveOptionsPush = true;
        try
        {
            LiveDisplayBlackPoint = 0;
            LiveDisplayWhitePoint = 255;
            LiveDisplayGamma = 1.0;
            LiveWbGainR = 1.0;
            LiveWbGainG = 1.0;
            LiveWbGainB = 1.0;
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }
    }

    // 8. Lot 1 : Calibration Live (Dark, Flat, Pixels chauds/froids, Banding H/V)
    [ObservableProperty] private bool _liveEnableDarkSubtraction;
    [ObservableProperty] private bool _liveEnableFlatDivision;
    [ObservableProperty] private bool _liveRemoveHotPixels;
    [ObservableProperty] private bool _liveRemoveColdPixels;
    [ObservableProperty] private int _liveHotColdThresholdPercent = 15;
    [ObservableProperty] private bool _liveEnableHorizontalBanding;
    [ObservableProperty] private bool _liveEnableVerticalBanding;
    [ObservableProperty] private double _liveBandingStrength = 1.0;
    [ObservableProperty] private int _liveCalibrationFrameCount = 16;
    [ObservableProperty] private bool _liveHasMasterDark;
    [ObservableProperty] private bool _liveHasMasterFlat;
    [ObservableProperty] private bool _liveIsCapturingCalibration;
    [ObservableProperty] private string _liveCalibrationStatusText = string.Empty;

    [RelayCommand]
    public async Task CaptureLiveDarkAsync()
    {
        if (_liveStackingUseCase is null || !IsLiveStackingActive) return;
        await _liveStackingUseCase.StartLiveDarkCaptureAsync(Math.Clamp(LiveCalibrationFrameCount, 1, 512));
    }

    [RelayCommand]
    public async Task CaptureLiveFlatAsync()
    {
        if (_liveStackingUseCase is null || !IsLiveStackingActive) return;
        await _liveStackingUseCase.StartLiveFlatCaptureAsync(Math.Clamp(LiveCalibrationFrameCount, 1, 512));
    }

    [RelayCommand]
    public void CancelLiveCalibrationCapture() => _liveStackingUseCase?.CancelLiveCalibrationCapture();

    [RelayCommand]
    public void ClearLiveMasterDark()
    {
        _liveStackingUseCase?.ClearLiveMasterDark();
        LiveHasMasterDark = false;
    }

    [RelayCommand]
    public void ClearLiveMasterFlat()
    {
        _liveStackingUseCase?.ClearLiveMasterFlat();
        LiveHasMasterFlat = false;
    }

    // 9. Lot 1 : Améliorations Visuelles Non-Destructives (Bilatéral, Déconvolution, H-Alpha)
    [ObservableProperty] private bool _liveEnableBilateralFilter;
    [ObservableProperty] private double _liveBilateralStrength = 0.5;
    [ObservableProperty] private int _liveBilateralRadius = 2;
    [ObservableProperty] private int _liveDeconvolutionModeIndex;
    [ObservableProperty] private int _liveDeconvolutionIterations = 5;
    [ObservableProperty] private double _liveDeconvolutionStrength = 0.5;
    [ObservableProperty] private bool _liveEnableSolarHAlpha;
    [ObservableProperty] private double _liveHAlphaContrast = 1.0;

    // 10. Lot 1 : Focus Assistant, Seeing Monitor & Indicateur ADC
    [ObservableProperty] private bool _liveFocusAssistantEnabled;
    [ObservableProperty] private int _liveFocusStrategyIndex;
    [ObservableProperty] private double[]? _liveFocusHistory;
    [ObservableProperty] private double _liveFocusScore;
    [ObservableProperty] private double _liveFocusPeak;
    [ObservableProperty] private string _liveFocusScoreText = "Score : 0.0";
    [ObservableProperty] private string _liveFocusPeakText = "Pic : 0.0";

    [RelayCommand]
    public void ResetLiveFocusPeak()
    {
        _liveStackingUseCase?.ResetFocusAssistantPeak();
        LiveFocusPeak = 0.0;
        LiveFocusPeakText = Loc.Format("LiveStacking.FocusPeak", 0.0);
    }

    [ObservableProperty] private bool _liveSeeingMonitorEnabled;
    [ObservableProperty] private bool _liveSeeingAutoThreshold = true;
    [ObservableProperty] private double _liveSeeingManualThreshold;
    [ObservableProperty] private double _liveSeeingPercentThreshold = 60.0;
    [ObservableProperty] private double[]? _liveSeeingHistory;
    [ObservableProperty] private double _liveSeeingScore;
    [ObservableProperty] private double _liveSeeingThreshold;
    [ObservableProperty] private bool _liveSeeingTriggerActive;
    [ObservableProperty] private string _liveSeeingStatusText = string.Empty;

    [RelayCommand]
    public void ResetLiveSeeingMonitor()
    {
        _liveStackingUseCase?.ResetSeeingMonitor();
        LiveSeeingHistory = null;
        LiveSeeingScore = 0.0;
        LiveSeeingThreshold = 0.0;
    }

    [ObservableProperty]
    private AtmosphericDispersionCorrector.AdcAlignmentMeasurement _liveAdcMeasurement =
        new(0, 0, 0, 0, 0, 0, true);
    [ObservableProperty] private string _liveAdcStatusText = string.Empty;
    [ObservableProperty] private string _liveAdcDetailsText = string.Empty;

    // 11. Lot 1 : Capture SER Avancée (Limites, Séquences, WinJUPOS, Sidecar, Seeing Trigger)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveSerFrameLimited))]
    [NotifyPropertyChangedFor(nameof(IsLiveSerTimeLimited))]
    private int _liveSerLimitModeIndex;

    public bool IsLiveSerFrameLimited => LiveSerLimitModeIndex == (int)SerCaptureLimitMode.FrameLimited;
    public bool IsLiveSerTimeLimited => LiveSerLimitModeIndex == (int)SerCaptureLimitMode.TimeLimited;

    [ObservableProperty] private int _liveSerMaxFrames = 1000;
    [ObservableProperty] private double _liveSerDurationSeconds = 60.0;
    [ObservableProperty] private int _liveSerSequenceCount = 1;
    [ObservableProperty] private double _liveSerSequencePauseSeconds;
    [ObservableProperty] private bool _liveSerUseWinJuposNaming;
    [ObservableProperty] private string _liveSerWinJuposTarget = "Jupiter";
    [ObservableProperty] private bool _liveSerWriteSidecar = true;
    [ObservableProperty] private bool _liveSerUseSeeingTrigger;
    [ObservableProperty] private bool _isLiveSerPausedBySeeing;
    [ObservableProperty] private string _liveSerStatusSummaryText = string.Empty;

    public bool IsWorkflowLiveStacking => WorkflowMode == StackingWorkflowMode.LiveStacking;
    public bool IsFileWorkflowMode => WorkflowMode != StackingWorkflowMode.LiveStacking;
    public bool CanStartLiveStacking => IsLiveCameraConnected;

    public string ConnectCameraButtonText => IsLiveCameraConnected
        ? Loc.Get("LiveStacking.Disconnect")
        : Loc.Get("LiveStacking.Connect");

    public string StartStopLiveStackingButtonText => IsLiveStackingActive
        ? Loc.Get("LiveStacking.StopLive")
        : Loc.Get("LiveStacking.StartLive");

    public string LiveRecordSerButtonText => IsLiveRecordingSer
        ? Loc.Format("LiveStacking.StopSerRecord", LiveRecordedSerFrames)
        : Loc.Get("LiveStacking.StartSerRecord");

    // 13. Lot 3 : Gestion Thermique TEC, Profils de Capture & Reconnexion USB
    public ObservableCollection<LiveCaptureProfile> AvailableLiveProfiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeleteSelectedLiveProfile))]
    private LiveCaptureProfile? _selectedLiveProfile;

    public bool CanDeleteSelectedLiveProfile => SelectedLiveProfile is { IsBuiltIn: false };

    [ObservableProperty] private string _newLiveProfileName = string.Empty;
    [ObservableProperty] private bool _isLiveCameraCoolerSupported;
    [ObservableProperty] private bool _liveCoolerEnabled;
    [ObservableProperty] private double _liveTargetTempC = -10.0;
    [ObservableProperty] private string _liveCoolerPowerText = "0 %";
    [ObservableProperty] private string _liveThermalStatusText = string.Empty;
    [ObservableProperty] private bool _liveFanEnabled = true;
    [ObservableProperty] private int _liveDewHeaterPercent;
    [ObservableProperty] private bool _isLiveCameraReconnecting;
    [ObservableProperty] private string _liveReconnectStatusText = string.Empty;
    private bool _updatingThermalFromTelemetry;

    [RelayCommand]
    public void RefreshLiveProfiles()
    {
        if (_liveProfileStore is null) return;
        string? prev = SelectedLiveProfile?.Name;
        AvailableLiveProfiles.Clear();
        foreach (var p in _liveProfileStore.ListProfiles())
        {
            AvailableLiveProfiles.Add(p);
        }
        SelectedLiveProfile = AvailableLiveProfiles.FirstOrDefault(p => p.Name == prev)
                           ?? AvailableLiveProfiles.FirstOrDefault();
    }

    [RelayCommand]
    public void ApplySelectedLiveProfile()
    {
        if (SelectedLiveProfile is not { } prof) return;

        _suppressLiveOptionsPush = true;
        try
        {
            LiveExposureMs = prof.StreamConfig.ExposureMs;
            LiveGain = prof.StreamConfig.Gain;
            LiveOffset = prof.StreamConfig.Offset;
            LiveHighSpeedMode = prof.StreamConfig.HighSpeedMode;

            LiveRollingBufferSize = prof.StackingOptions.RollingBufferSize;
            LiveSelectedAlignmentMethodIndex = prof.StackingOptions.AlignmentMethod switch
            {
                LiveAlignmentMethod.PlanetCog => 1,
                LiveAlignmentMethod.SurfacePhaseCorrelation => 2,
                _ => 0
            };
            LiveKeepBestPercent = (int)Math.Round(prof.StackingOptions.KeepBestPercent);
            LiveEnableDigitalAdc = prof.StackingOptions.EnableDigitalAdc;
            LiveAutoDigitalAdc = prof.StackingOptions.AutoDigitalAdc;
            LiveEnableSolarHAlpha = prof.StackingOptions.Enhancements.EnableSolarHAlphaColorize;
            LiveHAlphaContrast = prof.StackingOptions.Enhancements.HAlphaContrast;

            LiveSerLimitModeIndex = (int)prof.SerOptions.LimitMode;
            LiveSerMaxFrames = prof.SerOptions.MaxFrames;
            LiveSerDurationSeconds = prof.SerOptions.DurationSeconds;
            LiveSerUseWinJuposNaming = prof.SerOptions.UseWinJuposNaming;
            if (!string.IsNullOrWhiteSpace(prof.SerOptions.WinJuposTargetName))
            {
                LiveSerWinJuposTarget = prof.SerOptions.WinJuposTargetName;
            }
        }
        finally
        {
            _suppressLiveOptionsPush = false;
        }

        if (prof.StackingOptions.Wavelets is { } wv)
        {
            ApplyWaveletPreset(wv.Preset);
        }
        PushLiveCameraControlsToDriver();
        PushLiveStackingOptionsToEngine();
        ViewerStatusText = Loc.Format("LiveStacking.ProfileApplied", prof.Name);
    }

    [RelayCommand]
    public void SaveCurrentLiveProfile()
    {
        if (_liveProfileStore is null) return;
        string name = string.IsNullOrWhiteSpace(NewLiveProfileName)
            ? $"{(string.IsNullOrWhiteSpace(LiveSerWinJuposTarget) ? "Custom" : LiveSerWinJuposTarget)}_{DateTime.Now:HHmm}"
            : NewLiveProfileName.Trim();

        var profile = new LiveCaptureProfile
        {
            Name = name,
            TargetName = LiveSerWinJuposTarget,
            CameraId = SelectedCamera?.Id,
            StreamConfig = BuildCameraStreamConfig(),
            StackingOptions = BuildLiveStackingOptions(),
            SerOptions = new SerCaptureOptions
            {
                LimitMode = (SerCaptureLimitMode)Math.Clamp(LiveSerLimitModeIndex, 0, 2),
                MaxFrames = LiveSerMaxFrames,
                DurationSeconds = LiveSerDurationSeconds,
                UseWinJuposNaming = LiveSerUseWinJuposNaming,
                WinJuposTargetName = LiveSerWinJuposTarget
            }
        };
        _liveProfileStore.SaveProfile(profile);
        NewLiveProfileName = string.Empty;
        RefreshLiveProfiles();
        SelectedLiveProfile = AvailableLiveProfiles.FirstOrDefault(p => p.Name == name);
    }

    [RelayCommand]
    public void DeleteSelectedLiveProfile()
    {
        if (_liveProfileStore is null || SelectedLiveProfile is not { IsBuiltIn: false } prof) return;
        if (_liveProfileStore.DeleteProfile(prof.Name))
        {
            RefreshLiveProfiles();
        }
    }

    partial void OnLiveCoolerEnabledChanged(bool value)
    {
        if (_updatingThermalFromTelemetry) return;
        _liveStackingUseCase?.ThermalControl?.SetCoolerEnabled(value);
    }

    partial void OnLiveTargetTempCChanged(double value)
    {
        if (_updatingThermalFromTelemetry) return;
        _liveStackingUseCase?.ThermalControl?.SetTargetTemperatureCelsius(value);
    }

    partial void OnLiveFanEnabledChanged(bool value)
    {
        if (_updatingThermalFromTelemetry) return;
        _liveStackingUseCase?.ThermalControl?.SetFanEnabled(value);
    }

    partial void OnLiveDewHeaterPercentChanged(int value)
    {
        if (_updatingThermalFromTelemetry) return;
        _liveStackingUseCase?.ThermalControl?.SetDewHeaterPercent(value);
    }

    internal void InitializeLiveStacking(
        ILiveStackingUseCase? liveStackingUseCase,
        ILiveCaptureProfileStore? profileStore = null,
        IObservatoryAutomationUseCase? observatoryAutomation = null)
    {
        _liveStackingUseCase = liveStackingUseCase;
        _liveProfileStore = profileStore ?? new JsonLiveCaptureProfileStore();
        _observatoryAutomation = observatoryAutomation;

        _initializingLiveSettings = true;
        try
        {
            ShowSimulatedCameras = _userSettings.Current.ShowSimulatedCameras;
            LiveAutoReconnectCamera = _userSettings.Current.AutoReconnectLiveCamera;
            LiveAlpacaHost = _userSettings.Current.AlpacaHost;
            LiveAlpacaPort = _userSettings.Current.AlpacaPort;
        }
        finally
        {
            _initializingLiveSettings = false;
        }

        RefreshLiveProfiles();
        LiveHudCaptureFpsText = Loc.Format("LiveStacking.HudCaptureFps", 0.0);
        LiveHudStackFpsText = Loc.Format("LiveStacking.HudStackFps", 0.0);
        LiveHudBufferText = Loc.Format("LiveStacking.HudBuffer", 0, 200);
        LiveHudAcceptedRejectedText = Loc.Format("LiveStacking.HudAcceptedRejected", 0, 0);
        LiveHudSeeingText = Loc.Get("LiveStacking.SeeingIdle");
        LiveHudSensorTempText = Loc.Format("LiveStacking.HudSensorTemp", 20.0);
        LiveHistogramSaturatedText = Loc.Format("LiveStacking.HistogramSaturated", 0.0);
        LiveFocusScoreText = Loc.Format("LiveStacking.FocusScore", 0.0);
        LiveFocusPeakText = Loc.Format("LiveStacking.FocusPeak", 0.0);
        LiveMountStatusText = Loc.Get("LiveStacking.HardwareNotConnected");
        LiveFilterWheelStatusText = Loc.Get("LiveStacking.HardwareNotConnected");

        if (_liveStackingUseCase is not null)
        {
            _liveStackingUseCase.DisplayUpdated += OnLiveDisplayUpdated;
            _liveStackingUseCase.SessionError += OnLiveSessionError;
            _liveStackingUseCase.SerStatusChanged += OnLiveSerStatusChanged;
            _liveStackingUseCase.CalibrationProgressChanged += OnLiveCalibrationProgressChanged;
            RefreshLiveCameras();
        }
    }

    private void OnLiveSerStatusChanged(SerRecordingStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsLiveRecordingSer = status.IsRecording;
            LiveRecordedSerFrames = (int)Math.Min(int.MaxValue, status.FramesRecorded);
            IsLiveSerPausedBySeeing = status.IsPausedBySeeing;

            if (status.IsRecording)
            {
                string seq = status.SequenceTotal > 1
                    ? $"{Loc.Format("LiveStacking.SerSequenceProgress", status.SequenceIndex, status.SequenceTotal)} • "
                    : string.Empty;
                string seeingState = status.IsPausedBySeeing
                    ? $" ({Loc.Get("LiveStacking.SerPausedBySeeing")})"
                    : string.Empty;
                LiveSerStatusSummaryText = $"{seq}{status.FramesRecorded} f • {status.ElapsedSeconds:F1} s{seeingState}";
            }
            else if (status.Completed && !string.IsNullOrEmpty(status.LastCompletedFilePath))
            {
                LiveSerStatusSummaryText = string.Empty;
                ViewerStatusText = Loc.Format("LiveStacking.SerRecordingStopped", Path.GetFileName(status.LastCompletedFilePath), status.FramesRecorded);
            }
        });
    }

    private void OnLiveCalibrationProgressChanged(LiveCalibrationProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            LiveHasMasterDark = progress.HasMasterDark;
            LiveHasMasterFlat = progress.HasMasterFlat;
            LiveIsCapturingCalibration = progress.Mode != LiveCalibrationMode.None && !progress.IsCompleted;

            if (LiveIsCapturingCalibration)
            {
                LiveCalibrationStatusText = Loc.Format("LiveStacking.CalibrationProgress", progress.CapturedFrames, progress.TargetFrames);
            }
            else if (progress.HasMasterDark || progress.HasMasterFlat)
            {
                var parts = new List<string>(2);
                if (progress.HasMasterDark) parts.Add(Loc.Get("LiveStacking.MasterDarkLoaded"));
                if (progress.HasMasterFlat) parts.Add(Loc.Get("LiveStacking.MasterFlatLoaded"));
                LiveCalibrationStatusText = string.Join(" • ", parts);
            }
            else
            {
                LiveCalibrationStatusText = string.Empty;
            }
        });
    }

    private void OnLiveSessionError(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsLiveStackingActive = false;
            IsLiveRecordingSer = false;
            ShowError(new InvalidOperationException(message));
        });
    }

    private IReadOnlyList<CameraDeviceInfo> _discoveredCameras = Array.Empty<CameraDeviceInfo>();
    private int _cameraDiscoveryVersion;

    partial void OnShowSimulatedCamerasChanged(bool value)
    {
        if (!_initializingLiveSettings)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _userSettings.UpdateLiveCameraSettings(value, LiveAutoReconnectCamera, LiveAlpacaHost, LiveAlpacaPort);
                }
                catch
                {
                    // Ignore transient settings write error
                }
            });
        }

        if (!IsLiveCameraConnected)
        {
            if (_discoveredCameras.Count == 0)
            {
                RefreshLiveCameras();
            }
            else
            {
                ApplyCameraFilter();
            }
        }

        _ = RefreshHardwareAsync();
    }

    partial void OnLiveAutoReconnectCameraChanged(bool value)
    {
        if (!_initializingLiveSettings)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _userSettings.UpdateLiveCameraSettings(ShowSimulatedCameras, value, LiveAlpacaHost, LiveAlpacaPort);
                }
                catch { }
            });
        }
        PushLiveStackingOptionsToEngine();
    }

    partial void OnLiveAlpacaHostChanged(string value)
    {
        if (!_initializingLiveSettings)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _userSettings.UpdateLiveCameraSettings(ShowSimulatedCameras, LiveAutoReconnectCamera, value, LiveAlpacaPort);
                }
                catch { }
            });
        }
    }

    partial void OnLiveAlpacaPortChanged(int value)
    {
        if (!_initializingLiveSettings)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _userSettings.UpdateLiveCameraSettings(ShowSimulatedCameras, LiveAutoReconnectCamera, LiveAlpacaHost, value);
                }
                catch { }
            });
        }
    }

    private void ApplyCameraFilter()
    {
        var filtered = ShowSimulatedCameras
            ? _discoveredCameras
            : _discoveredCameras.Where(c => !c.IsSimulated || c.IsLocalVideo).ToList();

        string? prevId = SelectedCamera?.Id;

        AvailableCameras.Clear();
        foreach (var cam in filtered)
        {
            AvailableCameras.Add(cam);
        }

        SelectedCamera = AvailableCameras.FirstOrDefault(c => c.Id == prevId)
                      ?? AvailableCameras.FirstOrDefault();
    }

    [RelayCommand]
    public void RefreshLiveCameras()
    {
        if (_liveStackingUseCase is null) return;

        int version = Interlocked.Increment(ref _cameraDiscoveryVersion);
        var useCase = _liveStackingUseCase;

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _cameraDiscoveryVersion) != version) return;
            IReadOnlyList<CameraDeviceInfo> discovered;
            try
            {
                discovered = useCase.DiscoverCameras();
            }
            catch
            {
                return;
            }
            if (Volatile.Read(ref _cameraDiscoveryVersion) != version) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _cameraDiscoveryVersion) != version) return;
                _discoveredCameras = discovered;
                ApplyCameraFilter();
            });
        });
    }

    [RelayCommand]
    public void ToggleConnectCamera()
    {
        if (_liveStackingUseCase is null) return;

        if (IsLiveCameraConnected)
        {
            _liveStackingUseCase.DisconnectCamera();
            IsLiveStackingActive = false;
            IsLiveRecordingSer = false;
            IsLiveCameraConnected = false;
            LiveViewerTitle = string.Empty;
            LiveFrameDimensionsText = "—";
            ViewerStatusText = Loc.Get("LiveStacking.StatusDisconnected");
            return;
        }

        if (SelectedCamera is null)
        {
            RefreshLiveCameras();
        }

        if (SelectedCamera is { } cam)
        {
            if (_liveStackingUseCase.ConnectCamera(cam.Id))
            {
                IsLiveCameraConnected = true;
                IsLiveCameraCoolerSupported = cam.IsCoolerCam;
                LiveViewerTitle = cam.Name;
                ViewerStatusText = Loc.Format("LiveStacking.StatusConnected", cam.Name);
            }
            else
            {
                ShowError(new InvalidOperationException(Loc.Format("LiveStacking.StatusConnectFailed", cam.Name)));
            }
        }
    }

    [RelayCommand]
    public void ToggleStartLiveStacking()
    {
        if (_liveStackingUseCase is null) return;

        if (IsLiveStackingActive)
        {
            _liveStackingUseCase.StopSession();
            IsLiveStackingActive = false;
            IsLiveRecordingSer = false;
            return;
        }

        if (!IsLiveCameraConnected)
        {
            ToggleConnectCamera();
            if (!IsLiveCameraConnected) return;
        }

        var streamCfg = BuildCameraStreamConfig();
        var stackOpts = BuildLiveStackingOptions();

        _liveStackingUseCase.StartSession(streamCfg, stackOpts);
        IsLiveStackingActive = true;
    }

    [RelayCommand]
    public void ResetLiveStack()
    {
        _liveStackingUseCase?.ResetStack();
    }

    [RelayCommand]
    public async Task TakeLiveSnapshot()
    {
        if (_liveStackingUseCase is null) return;

        string outDir = GetEffectiveLiveOutputDirectory();
        bool preferFits = LiveSelectedSnapshotFormatIndex == 0;
        bool exportSharpened16Bit = LiveExportSharpened16BitTiff;
        var res = await Task.Run(() => _liveStackingUseCase.TakeSnapshot(outDir, LiveFilePrefix, preferFits, exportSharpened16Bit));

        if (res.Success)
        {
            string fileName = string.IsNullOrEmpty(res.Sharpened16BitPath)
                ? Path.GetFileName(res.RawFitsOrTiffPath)
                : $"{Path.GetFileName(res.RawFitsOrTiffPath)} + {Path.GetFileName(res.Sharpened16BitPath)}";
            ViewerStatusText = Loc.Format("LiveStacking.SnapshotSaved", fileName);
            ConsoleLogText += $"{Environment.NewLine}{ViewerStatusText}";
        }
        else if (!string.IsNullOrEmpty(res.ErrorMessage))
        {
            ViewerStatusText = res.ErrorMessage;
        }
    }

    [RelayCommand]
    public void ToggleLiveSerRecording()
    {
        if (_liveStackingUseCase is null || !IsLiveStackingActive) return;

        if (IsLiveRecordingSer)
        {
            _serRecordingCts?.Cancel();
            _serRecordingCts?.Dispose();
            _serRecordingCts = null;

            string? path = _liveStackingUseCase.StopBackgroundSerRecording();
            IsLiveRecordingSer = false;
            IsLiveSerPausedBySeeing = false;
            LiveSerStatusSummaryText = string.Empty;
            if (!string.IsNullOrEmpty(path))
            {
                ViewerStatusText = Loc.Format("LiveStacking.SerRecordingStopped", Path.GetFileName(path), LiveRecordedSerFrames);
            }
        }
        else
        {
            string outDir = GetEffectiveLiveOutputDirectory();
            var serOpts = new SerCaptureOptions
            {
                LimitMode = (SerCaptureLimitMode)Math.Clamp(LiveSerLimitModeIndex, 0, 2),
                MaxFrames = Math.Clamp(LiveSerMaxFrames, 1, 10_000_000),
                DurationSeconds = Math.Clamp(LiveSerDurationSeconds, 1.0, 86400.0),
                SequenceCount = Math.Clamp(LiveSerSequenceCount, 1, 100),
                InterCapturePauseSeconds = Math.Clamp(LiveSerSequencePauseSeconds, 0.0, 3600.0),
                UseWinJuposNaming = LiveSerUseWinJuposNaming,
                WinJuposTargetName = LiveSerWinJuposTarget,
                WriteCameraSettingsSidecar = LiveSerWriteSidecar,
                UseSeeingMonitorTrigger = LiveSerUseSeeingTrigger,
                OutputDirectory = outDir,
                FilePrefix = LiveFilePrefix
            };

            _serRecordingCts?.Cancel();
            _serRecordingCts?.Dispose();
            var cts = new CancellationTokenSource();
            _serRecordingCts = cts;

            LiveRecordedSerFrames = 0;
            IsLiveRecordingSer = true;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _liveStackingUseCase.StartAdvancedSerRecordingAsync(serOpts, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() => ViewerStatusText = ex.Message);
                }
                finally
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        IsLiveRecordingSer = _liveStackingUseCase?.IsRecordingSer ?? false;
                    });
                }
            });
        }
    }

    private string GetEffectiveLiveOutputDirectory()
    {
        if (!string.IsNullOrWhiteSpace(LiveOutputDirectory) && Directory.Exists(LiveOutputDirectory))
        {
            return LiveOutputDirectory;
        }

        if (!string.IsNullOrWhiteSpace(LiveOutputDirectory))
        {
            try
            {
                Directory.CreateDirectory(LiveOutputDirectory);
                return LiveOutputDirectory;
            }
            catch
            {
                // Fallback si dossier invalide
            }
        }

        if (!string.IsNullOrWhiteSpace(CustomOutputDirectory))
        {
            return CustomOutputDirectory;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "CassiniFlow_Live");
    }

    private CameraStreamConfig BuildCameraStreamConfig()
    {
        (int w, int h) = LiveSelectedRoiIndex switch
        {
            0 => (480, 360),
            1 => (640, 480),
            2 => (800, 600),
            3 => (1024, 768),
            _ => (SelectedCamera?.MaxWidth ?? 1280, SelectedCamera?.MaxHeight ?? 960)
        };

        return new CameraStreamConfig
        {
            Width = w,
            Height = h,
            BitDepth = LiveSelectedBitDepthIndex == 1 ? 16 : 8,
            ExposureMs = Math.Clamp(LiveExposureMs, 0.2, 2000.0),
            Gain = Math.Clamp(LiveGain, 0, 600),
            Offset = Math.Clamp(LiveOffset, 0, 255),
            WhiteBalanceR = Math.Clamp(LiveWhiteBalanceR, 1, 100),
            WhiteBalanceB = Math.Clamp(LiveWhiteBalanceB, 1, 100),
            UsbBandwidth = Math.Clamp(LiveUsbBandwidth, 40, 100),
            HighSpeedMode = LiveHighSpeedMode,
            DebayerInLive = true
        };
    }

    public LiveStackingOptions BuildLiveStackingOptions()
    {
        return new LiveStackingOptions
        {
            RollingBufferSize = Math.Clamp(LiveRollingBufferSize, 5, 1000),
            EnableQualityWeighting = LiveQualityWeighting,
            NormalizeBackground = LiveNormalizeBackground,
            EnableSigmaClipping = LiveEnableSigmaClipping,
            SigmaThreshold = Math.Clamp(LiveSigmaThreshold, 1.5, 8.0),
            AlignmentMethod = LiveSelectedAlignmentMethodIndex switch
            {
                1 => LiveAlignmentMethod.PlanetCog,
                2 => LiveAlignmentMethod.SurfacePhaseCorrelation,
                _ => LiveAlignmentMethod.AutoHybrid
            },
            MaxDriftPixels = Math.Clamp(LiveMaxDriftPixels, 10, 500),
            RejectEdgeClippedFrames = LiveRejectClipped,
            EnableQualityGate = LiveEnableQualityGate,
            KeepBestPercent = Math.Clamp(LiveKeepBestPercent, 5, 100),
            EnableCloudBrightnessFilter = LiveEnableCloudFilter,
            MaxBrightnessDropPercent = Math.Clamp(LiveMaxBrightnessDropPercent, 5, 95),
            RejectOverexposed = LiveRejectOverexposed,
            ViewMode = (LiveViewDisplayMode)Math.Clamp(LiveSelectedViewModeIndex, 0, 5),
            EnableLiveSharpening = LiveEnableSharpening,
            Wavelets = new LiveWaveletSettings
            {
                Enabled = LiveEnableSharpening,
                BypassForCompare = LiveWaveletBypassCompare,
                LinkedWavelets = LiveWaveletLinked,
                LuminanceOnly = LiveWaveletLuminanceOnly,
                FineDenoise = Math.Clamp(LiveWaveletFineDenoisePercent / 100.0, 0.0, 1.0),
                ChromaDenoise = Math.Clamp(LiveWaveletChromaDenoisePercent / 100.0, 0.0, 1.0),
                Saturation = Math.Clamp(LiveWaveletSaturation, 0.2, 2.5),
                Preset = (LiveWaveletPreset)Math.Clamp(LiveWaveletSelectedPresetIndex, 0, 5),
                Layers =
                [
                    new() { Sharpen = Math.Clamp(LiveWaveletL1, 0.0, 12.0) },
                    new() { Sharpen = Math.Clamp(LiveWaveletL2, 0.0, 12.0) },
                    new() { Sharpen = Math.Clamp(LiveWaveletL3, 0.0, 12.0) },
                    new() { Sharpen = Math.Clamp(LiveWaveletL4, 0.0, 12.0) },
                    new() { Sharpen = Math.Clamp(LiveWaveletL5, 0.0, 12.0) },
                    new() { Sharpen = Math.Clamp(LiveWaveletL6, 0.0, 12.0) }
                ]
            },
            SharpeningBlendPercent = Math.Clamp(LiveSharpeningBlendPercent, 0, 100),
            UnsharpRadius = Math.Clamp(LiveUnsharpRadius, 0.5, 4.0),
            UnsharpAmount = Math.Clamp(LiveUnsharpAmount, 0.0, 4.0),
            EnableDigitalAdc = LiveEnableDigitalAdc,
            AutoDigitalAdc = LiveAutoDigitalAdc,
            DisplayGamma = Math.Clamp(LiveDisplayGamma, 0.2, 3.0),
            DisplayBlackPoint8Bit = Math.Clamp(LiveDisplayBlackPoint, 0, 240),
            DisplayWhitePoint8Bit = Math.Clamp(LiveDisplayWhitePoint, Math.Max(15, Math.Clamp(LiveDisplayBlackPoint, 0, 240) + 5), 255),
            IsStackingPaused = IsLiveStackingPaused,
            WhiteBalanceGainR = Math.Clamp(LiveWbGainR, 0.2, 4.0),
            WhiteBalanceGainG = Math.Clamp(LiveWbGainG, 0.2, 4.0),
            WhiteBalanceGainB = Math.Clamp(LiveWbGainB, 0.2, 4.0),
            HighlightOverExposed = LiveHighlightOverExposed,
            OverExposedThreshold8Bit = Math.Clamp(LiveOverExposedThreshold, 200, 255),
            HistogramLogScale = LiveHistogramLogScale,
            FocusAssistantEnabled = LiveFocusAssistantEnabled,
            FocusStrategy = (LiveFocusMetricStrategy)Math.Clamp(LiveFocusStrategyIndex, 0, 4),
            SeeingMonitorEnabled = LiveSeeingMonitorEnabled,
            SeeingAutoThreshold = LiveSeeingAutoThreshold,
            SeeingManualThreshold = Math.Max(0.0, LiveSeeingManualThreshold),
            SeeingPercentThreshold = Math.Clamp(LiveSeeingPercentThreshold, 5.0, 95.0),
            Calibration = new LiveCalibrationOptions
            {
                EnableDarkSubtraction = LiveEnableDarkSubtraction,
                EnableFlatDivision = LiveEnableFlatDivision,
                RemoveHotPixels = LiveRemoveHotPixels,
                RemoveColdPixels = LiveRemoveColdPixels,
                HotColdThresholdPercent = Math.Clamp(LiveHotColdThresholdPercent, 1, 90),
                EnableHorizontalBandingSuppression = LiveEnableHorizontalBanding,
                EnableVerticalBandingSuppression = LiveEnableVerticalBanding,
                BandingStrength = Math.Clamp(LiveBandingStrength, 0.0, 2.0),
                CalibrationCaptureFrameCount = Math.Clamp(LiveCalibrationFrameCount, 1, 512)
            },
            Enhancements = new LiveEnhancementSettings
            {
                EnableBilateralFilter = LiveEnableBilateralFilter,
                BilateralStrength = Math.Clamp(LiveBilateralStrength, 0.0, 1.0),
                BilateralSpatialRadius = Math.Clamp(LiveBilateralRadius, 1, 4),
                DeconvolutionMode = (LiveDeconvolutionMode)Math.Clamp(LiveDeconvolutionModeIndex, 0, 2),
                DeconvolutionIterations = Math.Clamp(LiveDeconvolutionIterations, 1, 20),
                DeconvolutionStrength = Math.Clamp(LiveDeconvolutionStrength, 0.0, 1.5),
                EnableSolarHAlphaColorize = LiveEnableSolarHAlpha,
                HAlphaContrast = Math.Clamp(LiveHAlphaContrast, 0.4, 2.5)
            },
            Roi = new LiveRoiSettings
            {
                Enabled = LiveRoiEnabled,
                X = Math.Max(0, LiveRoiX),
                Y = Math.Max(0, LiveRoiY),
                Width = Math.Clamp(LiveRoiWidth, 32, 4096),
                Height = Math.Clamp(LiveRoiHeight, 32, 4096),
                AutoTrack = LiveRoiAutoTrack
            },
            DisplayFx = new LiveDisplayFxSettings
            {
                ChannelMode = (LiveChannelDisplayMode)Math.Clamp(LiveChannelModeIndex, 0, 6),
                InvertNegative = LiveInvertNegative,
                FlipHorizontal = LiveFlipHorizontal,
                FlipVertical = LiveFlipVertical,
                Rotation = (LiveDisplayRotation)Math.Clamp(LiveDisplayRotationIndex, 0, 3),
                EnableGhostOverlay = LiveEnableGhostOverlay,
                GhostOpacityPercent = Math.Clamp(LiveGhostOpacityPercent, 0, 100)
            },
            ReticuleMode = (LiveReticuleMode)Math.Clamp(LiveReticuleModeIndex, 0, 4),
            EnableDriftGraph = true,
            AutoReconnectCamera = LiveAutoReconnectCamera
        };
    }

    private void PushLiveStackingOptionsToEngine()
    {
        if (_suppressLiveOptionsPush) return;
        _liveStackingUseCase?.UpdateStackingOptions(BuildLiveStackingOptions());
    }

    partial void OnLiveWaveletSelectedPresetIndexChanged(int value)
    {
        if (_suppressLiveOptionsPush) return;
        if (value >= 0 && value < (int)LiveWaveletPreset.Custom)
        {
            ApplyWaveletPreset((LiveWaveletPreset)value);
        }
    }

    private void OnWaveletLayerSliderChanged()
    {
        if (!_suppressLiveOptionsPush && LiveWaveletSelectedPresetIndex != (int)LiveWaveletPreset.Custom)
        {
            _suppressLiveOptionsPush = true;
            LiveWaveletSelectedPresetIndex = (int)LiveWaveletPreset.Custom;
            _suppressLiveOptionsPush = false;
        }
        PushLiveStackingOptionsToEngine();
    }

    partial void OnLiveWaveletL1Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletL2Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletL3Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletL4Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletL5Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletL6Changed(double value) => OnWaveletLayerSliderChanged();
    partial void OnLiveWaveletFineDenoisePercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWaveletChromaDenoisePercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWaveletSaturationChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWaveletLinkedChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWaveletLuminanceOnlyChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWaveletBypassCompareChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSelectedViewModeIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableSigmaClippingChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSigmaThresholdChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRejectOverexposedChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDisplayBlackPointChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDisplayWhitePointChanged(int value) => PushLiveStackingOptionsToEngine();

    private void PushLiveCameraControlsToDriver()
    {
        if (_liveStackingUseCase is null) return;
        if (Interlocked.Exchange(ref _cameraControlsPushPending, 1) == 1) return;

        Task.Run(async () =>
        {
            await Task.Delay(35).ConfigureAwait(false);
            Interlocked.Exchange(ref _cameraControlsPushPending, 0);
            _liveStackingUseCase?.UpdateCameraControls(
                LiveExposureMs,
                LiveGain,
                LiveOffset,
                LiveWhiteBalanceR,
                LiveWhiteBalanceB);
        });
    }

    partial void OnLiveExposureMsChanged(double value) => PushLiveCameraControlsToDriver();
    partial void OnLiveGainChanged(int value) => PushLiveCameraControlsToDriver();
    partial void OnLiveOffsetChanged(int value) => PushLiveCameraControlsToDriver();
    partial void OnLiveWhiteBalanceRChanged(int value) => PushLiveCameraControlsToDriver();
    partial void OnLiveWhiteBalanceBChanged(int value) => PushLiveCameraControlsToDriver();

    partial void OnLiveRollingBufferSizeChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveQualityWeightingChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveNormalizeBackgroundChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSelectedAlignmentMethodIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveMaxDriftPixelsChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRejectClippedChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableQualityGateChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveKeepBestPercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableCloudFilterChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveMaxBrightnessDropPercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableSharpeningChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSharpeningBlendPercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveUnsharpRadiusChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveUnsharpAmountChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableDigitalAdcChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveAutoDigitalAdcChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDisplayGammaChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveHighlightOverExposedChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveOverExposedThresholdChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveHistogramLogScaleChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWbGainRChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWbGainGChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveWbGainBChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableDarkSubtractionChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableFlatDivisionChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRemoveHotPixelsChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRemoveColdPixelsChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveHotColdThresholdPercentChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableHorizontalBandingChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableVerticalBandingChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveBandingStrengthChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableBilateralFilterChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveBilateralStrengthChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveBilateralRadiusChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDeconvolutionModeIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDeconvolutionIterationsChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDeconvolutionStrengthChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableSolarHAlphaChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveHAlphaContrastChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveFocusAssistantEnabledChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveFocusStrategyIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSeeingMonitorEnabledChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSeeingAutoThresholdChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSeeingManualThresholdChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveSeeingPercentThresholdChanged(double value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRoiEnabledChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRoiAutoTrackChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRoiWidthChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveRoiHeightChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveReticuleModeIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveChannelModeIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveInvertNegativeChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveFlipHorizontalChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveFlipVerticalChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveDisplayRotationIndexChanged(int value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveEnableGhostOverlayChanged(bool value) => PushLiveStackingOptionsToEngine();
    partial void OnLiveGhostOpacityPercentChanged(int value) => PushLiveStackingOptionsToEngine();

    private void OnLiveDisplayUpdated(LiveDisplayOutput output)
    {
        // Coalescing atomique mono-slot : si l'UI n'a pas encore consommé l'image précédente, on la remplace sans empiler
        Interlocked.Exchange(ref _pendingLiveRender, output);
        if (Interlocked.Exchange(ref _liveRenderScheduled, 1) == 1)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _liveRenderScheduled, 0);
            var latest = Interlocked.Exchange(ref _pendingLiveRender, null);
            if (latest is null || !IsWorkflowLiveStacking) return;

            var frame = latest.PrimaryFrame;
            var tel = latest.Telemetry;

            LiveFrameDimensionsText = $"{frame.Width}×{frame.Height} ({(frame.Channels == 3 ? "RGB" : "Mono")})";
            LiveHudCaptureFpsText = Loc.Format("LiveStacking.HudCaptureFps", tel.CaptureFps);
            LiveHudStackFpsText = Loc.Format("LiveStacking.HudStackFps", tel.StackingFps);
            LiveHudBufferText = Loc.Format("LiveStacking.HudBuffer", tel.CurrentBufferCount, tel.MaxBufferCapacity);
            int totalRejected = tel.FramesRejectedQuality + tel.FramesRejectedDriftOrCloud;
            LiveHudAcceptedRejectedText = string.IsNullOrEmpty(tel.LastRejectReason)
                ? $"{Loc.Format("LiveStacking.HudAcceptedRejected", tel.FramesAccepted, totalRejected)} • {tel.ActiveAlignmentMode}"
                : $"{Loc.Format("LiveStacking.HudAcceptedRejected", tel.FramesAccepted, totalRejected)} • {tel.LastRejectReason}";
            LiveHudSeeingText = Loc.Format("LiveStacking.HudSeeing", tel.CurrentQualityScore, tel.BestQualityScore);
            LiveHudSensorTempText = tel.DroppedFrames > 0
                ? $"{Loc.Format("LiveStacking.HudSensorTemp", tel.SensorTemperatureC)} • {Loc.Format("LiveStacking.HudDroppedFrames", tel.DroppedFrames)}"
                : Loc.Format("LiveStacking.HudSensorTemp", tel.SensorTemperatureC);

            IsLiveRecordingSer = tel.IsRecordingSer;
            LiveRecordedSerFrames = tel.RecordedSerFrames;
            IsLiveStackingPaused = tel.IsStackingPaused;
            LiveHasMasterDark = tel.HasMasterDark;
            LiveHasMasterFlat = tel.HasMasterFlat;
            LiveIsCapturingCalibration = tel.IsCapturingCalibration;
            IsLiveSerPausedBySeeing = tel.IsSerPausedBySeeing;

            if ((latest.Histogram ?? tel.Histogram) is { } hist)
            {
                LiveHistogramData = hist;
                LiveHistogramSaturatedText = Loc.Format("LiveStacking.HistogramSaturated", hist.SaturatedPercent);
            }

            if (tel.FocusSnapshot is { } focus)
            {
                LiveFocusHistory = focus.History;
                LiveFocusScore = focus.CurrentScore;
                LiveFocusPeak = focus.PeakScore;
                LiveFocusScoreText = Loc.Format("LiveStacking.FocusScore", focus.CurrentScore);
                LiveFocusPeakText = Loc.Format("LiveStacking.FocusPeak", focus.PeakScore);
            }

            if (LiveFeatureTrackingEnabled && IsLiveMountConnected && _observatoryAutomation is not null)
            {
                DispatchFeatureTrackingShift(tel.CurrentShiftX, tel.CurrentShiftY);
            }

            if (tel.SeeingSnapshot is { } seeing)
            {
                LiveSeeingHistory = seeing.History;
                LiveSeeingScore = seeing.CurrentScore;
                LiveSeeingThreshold = seeing.Threshold;
                LiveSeeingTriggerActive = seeing.ShouldRecordFrame;
                LiveSeeingStatusText = seeing.ShouldRecordFrame
                    ? Loc.Get("LiveStacking.SeeingRecordingActive")
                    : Loc.Get("LiveStacking.SeeingRecordingPaused");
            }

            if (tel.AdcMeasurement is { } adc)
            {
                LiveAdcMeasurement = adc;
                LiveAdcStatusText = adc.IsAligned
                    ? Loc.Get("LiveStacking.AdcAligned")
                    : Loc.Get("LiveStacking.AdcMisaligned");
                LiveAdcDetailsText = $"{Loc.Format("LiveStacking.AdcMagnitude", adc.MagnitudePx)} • {Loc.Format("LiveStacking.AdcAngle", adc.AngleDeg)}";
            }

            LiveHasGhostFrame = tel.HasGhostFrame;
            if (LiveRoiEnabled && tel.ActiveRoiWidth > 0)
            {
                LiveRoiStatusText = $"{tel.ActiveRoiWidth}×{tel.ActiveRoiHeight} @ ({tel.ActiveRoiX},{tel.ActiveRoiY})";
            }

            if (tel.DriftSnapshot is { SampleCount: > 0 } drift)
            {
                LiveDriftHistoryX = drift.HistoryX;
                LiveDriftHistoryY = drift.HistoryY;
                LiveDriftCurrentX = drift.CurrentDx;
                LiveDriftCurrentY = drift.CurrentDy;
                LiveDriftStatsText = Loc.Format("LiveStacking.DriftStats", drift.MaxDriftPx, drift.DriftRatePxPerMin);
            }

            if (tel.CollimationMeasurement is { } col)
            {
                LiveCollimationMeasurement = col;
                LiveCollimationStatusText = col.IsValid
                    ? Loc.Format("LiveStacking.CollimationScore", col.ScorePercent, col.ConcentricityErrorPx)
                    : Loc.Get("LiveStacking.CollimationNoTarget");
            }

            IsLiveCameraReconnecting = tel.IsReconnectingCamera;
            LiveReconnectStatusText = tel.IsReconnectingCamera
                ? Loc.Format("LiveStacking.ReconnectingAttempt", tel.ReconnectAttempt)
                : string.Empty;

            if (tel.ThermalState is { IsSupported: true } therm)
            {
                IsLiveCameraCoolerSupported = true;
                _updatingThermalFromTelemetry = true;
                try
                {
                    LiveCoolerEnabled = therm.CoolerEnabled;
                    LiveTargetTempC = therm.TargetTemperatureC;
                    LiveFanEnabled = therm.FanEnabled;
                    LiveDewHeaterPercent = therm.DewHeaterPercent;
                }
                finally
                {
                    _updatingThermalFromTelemetry = false;
                }
                LiveCoolerPowerText = $"{therm.CoolerPowerPercent:F0} %";
                LiveThermalStatusText = therm.CoolerEnabled
                    ? $"{therm.CurrentTemperatureC:F1} °C → {therm.TargetTemperatureC:F1} °C ({(therm.IsStabilized ? "OK" : "...")})"
                    : $"{therm.CurrentTemperatureC:F1} °C";
            }

            if (tel.LocalVideoState is { IsLoaded: true } lvs)
            {
                _updatingVideoProgressFromTelemetry = true;
                try
                {
                    LiveVideoCurrentFrame = lvs.CurrentFrameIndex;
                    LiveVideoTotalFrames = lvs.TotalFrames;
                }
                finally
                {
                    _updatingVideoProgressFromTelemetry = false;
                }
                if (lvs.PauseRevision >= _expectedPauseRevision && LiveVideoIsPaused != lvs.IsPaused)
                {
                    _updatingPauseFromTelemetry = true;
                    try { LiveVideoIsPaused = lvs.IsPaused; }
                    finally { _updatingPauseFromTelemetry = false; }
                }
            }

            RaiseLiveSplitPreview(frame, latest.ComparisonBeforeFrame, latest.LeftLabel, latest.RightLabel);
        }, DispatcherPriority.Background);
    }

    internal void StopLiveSessionIfActive()
    {
        if (_liveStackingUseCase is null) return;
        _serRecordingCts?.Cancel();
        _serRecordingCts?.Dispose();
        _serRecordingCts = null;
        if (IsLiveStackingActive)
        {
            _liveStackingUseCase.EmergencySave();
            _liveStackingUseCase.StopSession();
            IsLiveStackingActive = false;
            IsLiveRecordingSer = false;
        }
    }

    internal void DisposeLiveStacking()
    {
        _serRecordingCts?.Cancel();
        _serRecordingCts?.Dispose();
        _serRecordingCts = null;
        Interlocked.Increment(ref _cameraDiscoveryVersion);
        _sequenceCts?.Cancel();
        _sequenceCts?.Dispose();
        _sequenceCts = null;
        _autofocusCts?.Cancel();
        _autofocusCts?.Dispose();
        _autofocusCts = null;
        if (_liveStackingUseCase is not null)
        {
            _liveStackingUseCase.DisplayUpdated -= OnLiveDisplayUpdated;
            _liveStackingUseCase.SessionError -= OnLiveSessionError;
            _liveStackingUseCase.SerStatusChanged -= OnLiveSerStatusChanged;
            _liveStackingUseCase.CalibrationProgressChanged -= OnLiveCalibrationProgressChanged;
            _liveStackingUseCase.EmergencySave();
            _liveStackingUseCase.StopSession();
            _liveStackingUseCase.DisconnectCamera();
        }
        if (_observatoryAutomation is { } automation)
        {
            _ = Task.Run(async () =>
            {
                try { await automation.DisconnectMountAsync().ConfigureAwait(false); } catch { }
                try { await automation.DisconnectFocuserAsync().ConfigureAwait(false); } catch { }
                try { await automation.DisconnectFilterWheelAsync().ConfigureAwait(false); } catch { }
            });
        }
        IsLiveStackingActive = false;
        IsLiveRecordingSer = false;
        IsLiveCameraConnected = false;
        IsLiveMountConnected = false;
        IsLiveFocuserConnected = false;
        IsLiveFilterWheelConnected = false;
    }

    // -----------------------------------------------------------------------
    // Lot 4 : Matériel d'observatoire (Monture, Focuser, Roue à filtres) & Automatisation
    // -----------------------------------------------------------------------

    private CancellationTokenSource? _sequenceCts;
    private CancellationTokenSource? _autofocusCts;
    private int _featureTrackingInFlight;
    private bool _updatingFilterFromHardware;

    public ObservableCollection<MountDescriptor> AvailableMounts { get; } = new();
    public ObservableCollection<FocuserDescriptor> AvailableFocusers { get; } = new();
    public ObservableCollection<FilterWheelDescriptor> AvailableFilterWheels { get; } = new();
    public ObservableCollection<string> AvailableFilterNames { get; } = new();
    public ObservableCollection<MosaicPanel> MosaicPanels { get; } = new();

    [ObservableProperty] private MountDescriptor? _selectedMount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectMountButtonText))]
    private bool _isLiveMountConnected;
    [ObservableProperty] private string _liveMountStatusText = string.Empty;

    public string ConnectMountButtonText => IsLiveMountConnected
        ? Loc.Get("LiveStacking.HardwareDisconnect")
        : Loc.Get("LiveStacking.HardwareConnect");

    [ObservableProperty] private bool _liveFeatureTrackingEnabled;
    [ObservableProperty] private double _liveFeatureTrackingDeadbandPx = 1.5;
    [ObservableProperty] private double _liveFeatureTrackingAggressiveness = 0.7;
    [ObservableProperty] private string _liveFeatureTrackingStatusText = string.Empty;

    [ObservableProperty] private FocuserDescriptor? _selectedFocuser;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectFocuserButtonText), nameof(LiveFocuserPositionText), nameof(CanRunAutofocus))]
    private bool _isLiveFocuserConnected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveFocuserPositionText))]
    private int _liveFocuserPosition = 12500;
    [ObservableProperty] private int _liveFocuserTargetPosition = 12500;
    [ObservableProperty] private int _liveAutofocusStepRange = 300;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunAutofocus))]
    private bool _isLiveAutofocusRunning;
    [ObservableProperty] private string _liveAutofocusStatusText = string.Empty;

    public string ConnectFocuserButtonText => IsLiveFocuserConnected
        ? Loc.Get("LiveStacking.HardwareDisconnect")
        : Loc.Get("LiveStacking.HardwareConnect");

    public string LiveFocuserPositionText => IsLiveFocuserConnected
        ? Loc.Format("LiveStacking.FocuserStepPosition", LiveFocuserPosition)
        : Loc.Get("LiveStacking.HardwareNotConnected");

    public bool CanRunAutofocus => IsLiveFocuserConnected && !IsLiveAutofocusRunning;

    [ObservableProperty] private FilterWheelDescriptor? _selectedFilterWheel;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectFilterWheelButtonText))]
    private bool _isLiveFilterWheelConnected;
    [ObservableProperty] private int _selectedFilterSlotIndex;
    [ObservableProperty] private string _liveFilterWheelStatusText = string.Empty;

    public string ConnectFilterWheelButtonText => IsLiveFilterWheelConnected
        ? Loc.Get("LiveStacking.HardwareDisconnect")
        : Loc.Get("LiveStacking.HardwareConnect");

    [ObservableProperty] private string _liveSequenceSpecText = "L:30, R:30, G:30, B:30";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartPlanetarySequence))]
    private bool _isLiveSequenceRunning;
    [ObservableProperty] private string _liveSequenceStatusText = string.Empty;

    public bool CanStartPlanetarySequence => IsLiveStackingActive && !IsLiveSequenceRunning;

    [ObservableProperty] private int _liveMosaicColumns = 2;
    [ObservableProperty] private int _liveMosaicRows = 2;
    [ObservableProperty] private double _liveMosaicOverlapPercent = 20.0;
    [ObservableProperty] private int _liveMosaicCurrentIndex;
    [ObservableProperty] private string _liveMosaicStatusText = string.Empty;

    private void DispatchFeatureTrackingShift(double shiftX, double shiftY)
    {
        if (_observatoryAutomation is null || Interlocked.Exchange(ref _featureTrackingInFlight, 1) == 1)
        {
            return;
        }

        var cfg = new FeatureTrackingConfig(
            IsEnabled: true,
            DeadbandPixels: LiveFeatureTrackingDeadbandPx,
            Aggressiveness: LiveFeatureTrackingAggressiveness);

        _ = Task.Run(async () =>
        {
            try
            {
                FeatureTrackingPulse? pulse = await _observatoryAutomation
                    .ProcessFeatureTrackingShiftAsync(shiftX, shiftY, cfg)
                    .ConfigureAwait(false);
                if (pulse is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        LiveFeatureTrackingStatusText =
                            $"Δ({pulse.ShiftX:F1},{pulse.ShiftY:F1}) → RA:{pulse.RaDurationMs}ms Dec:{pulse.DecDurationMs}ms";
                    });
                }
            }
            catch
            {
                // Ignore transient mount communication errors during live tracking
            }
            finally
            {
                Interlocked.Exchange(ref _featureTrackingInFlight, 0);
            }
        });
    }

    [RelayCommand]
    public async Task RefreshHardwareAsync()
    {
        if (_observatoryAutomation is null) return;

        try
        {
            bool includeSim = ShowSimulatedCameras;
            var mountsTask = _observatoryAutomation.DiscoverMountsAsync(includeSim);
            var focusersTask = _observatoryAutomation.DiscoverFocusersAsync(includeSim);
            var wheelsTask = _observatoryAutomation.DiscoverFilterWheelsAsync(includeSim);

            await Task.WhenAll(mountsTask, focusersTask, wheelsTask).ConfigureAwait(false);

            var mounts = mountsTask.Result;
            var focusers = focusersTask.Result;
            var wheels = wheelsTask.Result;

            Dispatcher.UIThread.Post(() =>
            {
                string? prevMountId = SelectedMount?.Id;
                AvailableMounts.Clear();
                foreach (var m in mounts) AvailableMounts.Add(m);
                SelectedMount = AvailableMounts.FirstOrDefault(m => string.Equals(m.Id, prevMountId, StringComparison.OrdinalIgnoreCase))
                             ?? AvailableMounts.FirstOrDefault();

                string? prevFocuserId = SelectedFocuser?.Id;
                AvailableFocusers.Clear();
                foreach (var f in focusers) AvailableFocusers.Add(f);
                SelectedFocuser = AvailableFocusers.FirstOrDefault(f => string.Equals(f.Id, prevFocuserId, StringComparison.OrdinalIgnoreCase))
                               ?? AvailableFocusers.FirstOrDefault();

                string? prevWheelId = SelectedFilterWheel?.Id;
                AvailableFilterWheels.Clear();
                foreach (var w in wheels) AvailableFilterWheels.Add(w);
                SelectedFilterWheel = AvailableFilterWheels.FirstOrDefault(w => string.Equals(w.Id, prevWheelId, StringComparison.OrdinalIgnoreCase))
                                   ?? AvailableFilterWheels.FirstOrDefault();
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowError(ex));
        }
    }

    [RelayCommand]
    public async Task ToggleMountConnectionAsync()
    {
        if (_observatoryAutomation is null) return;
        try
        {
            if (IsLiveMountConnected)
            {
                await _observatoryAutomation.DisconnectMountAsync().ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    IsLiveMountConnected = false;
                    LiveMountStatusText = Loc.Get("LiveStacking.HardwareNotConnected");
                });
                return;
            }

            if (SelectedMount is null) return;
            MountStatus status = await _observatoryAutomation.ConnectMountAsync(SelectedMount.Id).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                IsLiveMountConnected = status.IsConnected;
                LiveMountStatusText = status.IsConnected
                    ? $"RA {status.RightAscensionHours:F2}h • Dec {status.DeclinationDegrees:F2}°"
                    : (status.Message ?? Loc.Get("LiveStacking.HardwareNotConnected"));
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsLiveMountConnected = false;
                LiveMountStatusText = ex.Message;
            });
        }
    }

    [RelayCommand]
    public async Task ToggleFocuserConnectionAsync()
    {
        if (_observatoryAutomation is null) return;
        try
        {
            if (IsLiveFocuserConnected)
            {
                await _observatoryAutomation.DisconnectFocuserAsync().ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => IsLiveFocuserConnected = false);
                return;
            }

            if (SelectedFocuser is null) return;
            FocuserStatus status = await _observatoryAutomation.ConnectFocuserAsync(SelectedFocuser.Id).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                IsLiveFocuserConnected = status.IsConnected;
                if (status.IsConnected)
                {
                    LiveFocuserPosition = status.Position;
                    LiveFocuserTargetPosition = status.Position;
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsLiveFocuserConnected = false;
                LiveAutofocusStatusText = ex.Message;
            });
        }
    }

    [RelayCommand]
    public async Task MoveFocuserAsync()
    {
        if (_observatoryAutomation is null || !IsLiveFocuserConnected) return;
        try
        {
            FocuserStatus status = await _observatoryAutomation.MoveFocuserToAsync(LiveFocuserTargetPosition).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => LiveFocuserPosition = status.Position);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => LiveAutofocusStatusText = ex.Message);
        }
    }

    [RelayCommand]
    public async Task RunAutofocusVCurveAsync()
    {
        if (_observatoryAutomation is null || !IsLiveFocuserConnected || IsLiveAutofocusRunning) return;

        _autofocusCts?.Cancel();
        _autofocusCts?.Dispose();
        _autofocusCts = new CancellationTokenSource();

        IsLiveAutofocusRunning = true;
        try
        {
            var cfg = new AutofocusConfig(StepRange: LiveAutofocusStepRange, StepCount: 7, SettleMs: 120, SamplesPerStep: 1);
            AutofocusResult result = await _observatoryAutomation.RunAutofocusVCurveAsync(
                cfg,
                _ => Task.FromResult(LiveFocusScore),
                new Progress<AutofocusSample>(s => Dispatcher.UIThread.Post(() =>
                {
                    LiveFocuserPosition = s.Position;
                    LiveAutofocusStatusText = Loc.Format("LiveStacking.AutofocusStepProgress", s.Position, s.FocusScore);
                })),
                _autofocusCts.Token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                if (result.Success)
                {
                    LiveFocuserPosition = result.BestPosition;
                    LiveFocuserTargetPosition = result.BestPosition;
                }
                LiveAutofocusStatusText = result.Message;
            });
        }
        catch (OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => LiveAutofocusStatusText = Loc.Get("LiveStacking.SequenceCancelled"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => LiveAutofocusStatusText = ex.Message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLiveAutofocusRunning = false);
        }
    }

    [RelayCommand]
    public async Task ToggleFilterWheelConnectionAsync()
    {
        if (_observatoryAutomation is null) return;
        try
        {
            if (IsLiveFilterWheelConnected)
            {
                await _observatoryAutomation.DisconnectFilterWheelAsync().ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    IsLiveFilterWheelConnected = false;
                    LiveFilterWheelStatusText = Loc.Get("LiveStacking.HardwareNotConnected");
                });
                return;
            }

            if (SelectedFilterWheel is null) return;
            FilterWheelStatus status = await _observatoryAutomation.ConnectFilterWheelAsync(SelectedFilterWheel.Id).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                _updatingFilterFromHardware = true;
                try
                {
                    IsLiveFilterWheelConnected = status.IsConnected;
                    AvailableFilterNames.Clear();
                    foreach (string name in status.FilterNames) AvailableFilterNames.Add(name);
                    SelectedFilterSlotIndex = status.CurrentSlot;
                    LiveFilterWheelStatusText = status.IsConnected
                        ? status.CurrentFilterName
                        : Loc.Get("LiveStacking.HardwareNotConnected");
                }
                finally
                {
                    _updatingFilterFromHardware = false;
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsLiveFilterWheelConnected = false;
                LiveFilterWheelStatusText = ex.Message;
            });
        }
    }

    partial void OnSelectedFilterSlotIndexChanged(int value)
    {
        if (_updatingFilterFromHardware || _observatoryAutomation is null || !IsLiveFilterWheelConnected || value < 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                FilterWheelStatus status = await _observatoryAutomation.SelectFilterSlotAsync(value).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => LiveFilterWheelStatusText = status.CurrentFilterName);
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => LiveFilterWheelStatusText = ex.Message);
            }
        });
    }

    [RelayCommand]
    public async Task StartPlanetarySequenceAsync()
    {
        if (_observatoryAutomation is null || !IsLiveStackingActive || IsLiveSequenceRunning) return;

        var steps = ParsePlanetarySequenceSpec(LiveSequenceSpecText, AvailableFilterNames);
        if (steps.Count == 0) return;

        _sequenceCts?.Cancel();
        _sequenceCts?.Dispose();
        _sequenceCts = new CancellationTokenSource();
        IsLiveSequenceRunning = true;

        try
        {
            var baseOpts = new SerCaptureOptions
            {
                LimitMode = SerCaptureLimitMode.TimeLimited,
                MaxFrames = LiveSerMaxFrames,
                DurationSeconds = LiveSerDurationSeconds,
                SequenceCount = 1,
                InterCapturePauseSeconds = LiveSerSequencePauseSeconds,
                UseWinJuposNaming = LiveSerUseWinJuposNaming,
                WinJuposTargetName = LiveSerWinJuposTarget,
                WriteCameraSettingsSidecar = LiveSerWriteSidecar,
                OutputDirectory = GetEffectiveLiveOutputDirectory(),
                FilePrefix = string.IsNullOrWhiteSpace(LiveFilePrefix) ? "CassiniSeq" : LiveFilePrefix
            };

            await _observatoryAutomation.RunPlanetarySequenceAsync(
                steps,
                baseOpts,
                new Progress<PlanetarySequenceProgress>(p => Dispatcher.UIThread.Post(() =>
                {
                    LiveSequenceStatusText = p.StatusMessage;
                })),
                _sequenceCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() => LiveSequenceStatusText = Loc.Get("LiveStacking.SequenceCancelled"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => LiveSequenceStatusText = ex.Message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsLiveSequenceRunning = false);
        }
    }

    [RelayCommand]
    public void StopPlanetarySequence()
    {
        _sequenceCts?.Cancel();
    }

    [RelayCommand]
    public void BuildMosaicGrid()
    {
        if (_observatoryAutomation is null) return;
        var cfg = new MosaicGridConfig(
            CenterRaHours: 12.5,
            CenterDecDegrees: 15.0,
            Columns: LiveMosaicColumns,
            Rows: LiveMosaicRows,
            OverlapPercent: LiveMosaicOverlapPercent);
        IReadOnlyList<MosaicPanel> grid = _observatoryAutomation.BuildMosaicGrid(cfg);
        MosaicPanels.Clear();
        foreach (MosaicPanel p in grid) MosaicPanels.Add(p);
        LiveMosaicCurrentIndex = 0;
        LiveMosaicStatusText = Loc.Format("LiveStacking.MosaicGridBuilt", grid.Count, LiveMosaicColumns, LiveMosaicRows);
    }

    [RelayCommand]
    public async Task SlewNextMosaicPanelAsync()
    {
        if (_observatoryAutomation is null || MosaicPanels.Count == 0) return;
        if (LiveMosaicCurrentIndex >= MosaicPanels.Count) LiveMosaicCurrentIndex = 0;

        try
        {
            MosaicPanel panel = MosaicPanels[LiveMosaicCurrentIndex];
            await _observatoryAutomation.SlewToMosaicPanelAsync(panel).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                LiveMosaicStatusText = Loc.Format("LiveStacking.MosaicPanelProgress", panel.Index + 1, MosaicPanels.Count, panel.Row + 1, panel.Column + 1);
                LiveMosaicCurrentIndex++;
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => LiveMosaicStatusText = ex.Message);
        }
    }

    private static IReadOnlyList<PlanetarySequenceStep> ParsePlanetarySequenceSpec(string spec, IReadOnlyList<string> wheelFilters)
    {
        var steps = new List<PlanetarySequenceStep>();
        if (string.IsNullOrWhiteSpace(spec)) return steps;

        foreach (string token in spec.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = token.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string filterName = parts[0];
            int durationSec = parts.Length > 1 && int.TryParse(parts[1], out int parsed) ? Math.Clamp(parsed, 1, 3600) : 30;
            int slot = 0;
            for (int i = 0; i < wheelFilters.Count; i++)
            {
                if (string.Equals(wheelFilters[i], filterName, StringComparison.OrdinalIgnoreCase))
                {
                    slot = i;
                    break;
                }
            }

            steps.Add(new PlanetarySequenceStep(slot, filterName, durationSec));
        }

        return steps;
    }
}
