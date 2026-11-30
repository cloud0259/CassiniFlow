using CassiniFlow.Domain.Services;

namespace CassiniFlow.Domain.Models;

/// <summary>
/// Informations descriptives d'une caméra astronomique détectée (physique USB, vidéo locale ou simulateur).
/// </summary>
public sealed record CameraDeviceInfo(
    string Id,
    string Name,
    int CameraIndex,
    int MaxWidth,
    int MaxHeight,
    bool IsColor,
    BayerPattern BayerPattern,
    int MaxBitDepth,
    double PixelSizeMicrons,
    bool IsUsb3,
    bool IsCoolerCam,
    bool IsSimulated = false,
    bool IsLocalVideo = false);

/// <summary>
/// Mode de cadence de lecture pour la caméra virtuelle sur vidéo locale.
/// </summary>
public enum LocalVideoPlaybackMode
{
    NativeFps = 0,
    CustomFps = 1,
    MaxSpeed = 2
}

/// <summary>
/// Surcharge manuelle du motif Bayer pour les vidéos locales brutes (ex: AVI RAW 8-bit).
/// </summary>
public enum LocalVideoBayerOverride
{
    Auto = 0,
    Mono = 1,
    Rggb = 2,
    Bggr = 3,
    Gbrg = 4,
    Grbg = 5
}

/// <summary>
/// État instantané de lecture de la caméra virtuelle sur vidéo locale.
/// </summary>
public sealed record LocalVideoPlaybackState(
    string? FilePath,
    bool IsLoaded,
    int CurrentFrameIndex,
    int TotalFrames,
    double NativeFps,
    double TargetFps,
    LocalVideoPlaybackMode PlaybackMode,
    bool Loop,
    bool ResetStackOnLoop,
    bool IsPaused,
    LocalVideoBayerOverride BayerOverride,
    int Width,
    int Height,
    int BitDepth,
    bool IsColor,
    long PauseRevision = 0);

/// <summary>
/// Mode d'affichage de la visionneuse pendant le Live Stacking (incluant les vues scindées Avant/Après).
/// </summary>
public enum LiveViewDisplayMode
{
    StackedProcessed = 0,
    SplitRawLiveVsStacked = 1,
    SplitRawStackVsProcessed = 2,
    RawLive = 3,
    RawStack = 4,
    SplitRawLiveVsRawStack = 5
}

/// <summary>
/// Mode de balance des blancs automatique à l'affichage Live.
/// </summary>
public enum AutoWhiteBalanceMode
{
    None = 0,
    GrayWorld = 1,
    Planetary = 2
}

/// <summary>
/// Stratégie de calcul de netteté pour l'assistant de mise au point en direct (Focus Assistant).
/// </summary>
public enum LiveFocusMetricStrategy
{
    ContrastEdge = 0,
    FourierDetail = 1,
    HistogramRange = 2,
    MultiStarFwhm = 3,
    Bahtinov = 4
}

/// <summary>
/// État de capture d'une série de calibration en direct (Master Dark / Master Flat).
/// </summary>
public enum LiveCalibrationMode
{
    None = 0,
    CapturingDark = 1,
    CapturingFlat = 2
}

/// <summary>
/// Algorithme de déconvolution non destructive appliqué à l'affichage sur la luminance.
/// </summary>
public enum LiveDeconvolutionMode
{
    None = 0,
    RichardsonLucy = 1,
    Wiener = 2
}

/// <summary>
/// Mode de limitation de la capture SER en direct.
/// </summary>
public enum SerCaptureLimitMode
{
    Unlimited = 0,
    FrameLimited = 1,
    TimeLimited = 2
}

/// <summary>
/// Options de calibration temps réel (Dark, Flat, pixels chauds/froids, suppression de banding).
/// </summary>
public sealed class LiveCalibrationOptions
{
    public bool EnableDarkSubtraction { get; set; }
    public bool EnableFlatDivision { get; set; }
    public bool RemoveHotPixels { get; set; }
    public bool RemoveColdPixels { get; set; }
    public int HotColdThresholdPercent { get; set; } = 15;
    public bool EnableHorizontalBandingSuppression { get; set; }
    public bool EnableVerticalBandingSuppression { get; set; }
    public double BandingStrength { get; set; } = 1.0;
    public int CalibrationCaptureFrameCount { get; set; } = 16;

    public LiveCalibrationOptions Clone() => new()
    {
        EnableDarkSubtraction = EnableDarkSubtraction,
        EnableFlatDivision = EnableFlatDivision,
        RemoveHotPixels = RemoveHotPixels,
        RemoveColdPixels = RemoveColdPixels,
        HotColdThresholdPercent = HotColdThresholdPercent,
        EnableHorizontalBandingSuppression = EnableHorizontalBandingSuppression,
        EnableVerticalBandingSuppression = EnableVerticalBandingSuppression,
        BandingStrength = BandingStrength,
        CalibrationCaptureFrameCount = CalibrationCaptureFrameCount
    };
}

/// <summary>
/// Paramètres des améliorations visuelles non destructives (Filtre Bilatéral, Déconvolution, H-Alpha Solaire).
/// </summary>
public sealed class LiveEnhancementSettings
{
    public bool EnableBilateralFilter { get; set; }
    public double BilateralStrength { get; set; } = 0.5;
    public int BilateralSpatialRadius { get; set; } = 2;
    public LiveDeconvolutionMode DeconvolutionMode { get; set; } = LiveDeconvolutionMode.None;
    public int DeconvolutionIterations { get; set; } = 5;
    public double DeconvolutionStrength { get; set; } = 0.5;
    public double DeconvolutionPsfSigma { get; set; } = 1.2;
    public bool EnableSolarHAlphaColorize { get; set; }
    public double HAlphaContrast { get; set; } = 1.0;

    public LiveEnhancementSettings Clone() => new()
    {
        EnableBilateralFilter = EnableBilateralFilter,
        BilateralStrength = BilateralStrength,
        BilateralSpatialRadius = BilateralSpatialRadius,
        DeconvolutionMode = DeconvolutionMode,
        DeconvolutionIterations = DeconvolutionIterations,
        DeconvolutionStrength = DeconvolutionStrength,
        DeconvolutionPsfSigma = DeconvolutionPsfSigma,
        EnableSolarHAlphaColorize = EnableSolarHAlphaColorize,
        HAlphaContrast = HAlphaContrast
    };
}

/// <summary>
/// Configuration du moniteur de seeing temps réel et du déclenchement d'enregistrement SER.
/// </summary>
public sealed class LiveSeeingSettings
{
    public bool Enabled { get; set; }
    public bool AutoThreshold { get; set; } = true;
    public double ManualThreshold { get; set; }
    public double PercentThreshold { get; set; } = 60.0;
    public int HistoryCapacity { get; set; } = 120;
    public int SmoothingWindow { get; set; } = 8;

    public LiveSeeingSettings Clone() => new()
    {
        Enabled = Enabled,
        AutoThreshold = AutoThreshold,
        ManualThreshold = ManualThreshold,
        PercentThreshold = PercentThreshold,
        HistoryCapacity = HistoryCapacity,
        SmoothingWindow = SmoothingWindow
    };
}

/// <summary>
/// Configuration avancée de capture SER (limites, multi-séquences, nommage WinJUPOS, sidecar, seeing trigger).
/// </summary>
public sealed class SerCaptureOptions
{
    public SerCaptureLimitMode LimitMode { get; set; } = SerCaptureLimitMode.Unlimited;
    public int MaxFrames { get; set; } = 1000;
    public double DurationSeconds { get; set; } = 60.0;
    public int SequenceCount { get; set; } = 1;
    public double InterCapturePauseSeconds { get; set; }
    public bool UseWinJuposNaming { get; set; }
    public string WinJuposTargetName { get; set; } = string.Empty;
    public bool WriteCameraSettingsSidecar { get; set; } = true;
    public bool UseSeeingMonitorTrigger { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public string FilePrefix { get; set; } = "Capture";

    public SerCaptureOptions Clone() => new()
    {
        LimitMode = LimitMode,
        MaxFrames = MaxFrames,
        DurationSeconds = DurationSeconds,
        SequenceCount = SequenceCount,
        InterCapturePauseSeconds = InterCapturePauseSeconds,
        UseWinJuposNaming = UseWinJuposNaming,
        WinJuposTargetName = WinJuposTargetName,
        WriteCameraSettingsSidecar = WriteCameraSettingsSidecar,
        UseSeeingMonitorTrigger = UseSeeingMonitorTrigger,
        OutputDirectory = OutputDirectory,
        FilePrefix = FilePrefix
    };
}

/// <summary>
/// Instantané de mesure de mise au point produit par <c>LiveFocusAssistantService</c>.
/// </summary>
public sealed record LiveFocusSnapshot(
    double CurrentScore,
    double PeakScore,
    double[] History,
    LiveFocusMetricStrategy Strategy,
    double? SecondaryMetricValue = null);

/// <summary>
/// Instantané de qualité de turbulence produit par <c>LiveSeeingMonitorService</c>.
/// </summary>
public sealed record LiveSeeingSnapshot(
    double CurrentScore,
    double RollingAverage,
    double Threshold,
    bool ShouldRecordFrame,
    double[] History,
    int HistoryCount);

/// <summary>
/// Sortie complète d'affichage temps réel (image principale, image de comparaison optionnelle pour le split-screen, télémétrie et histogramme).
/// </summary>
public sealed record LiveDisplayOutput(
    AstroFrame PrimaryFrame,
    AstroFrame? ComparisonBeforeFrame,
    string? LeftLabel,
    string? RightLabel,
    LiveStackingTelemetry Telemetry,
    LiveHistogramData? Histogram = null);

/// <summary>
/// Configuration du flux vidéo continu pour l'acquisition caméra haute cadence.
/// </summary>
public sealed class CameraStreamConfig
{
    public int Width { get; set; } = 640;
    public int Height { get; set; } = 480;
    public int StartX { get; set; } = 0;
    public int StartY { get; set; } = 0;
    public int Binning { get; set; } = 1;
    public int BitDepth { get; set; } = 8;
    public double ExposureMs { get; set; } = 10.0;
    public int Gain { get; set; } = 250;
    public int Offset { get; set; } = 10;
    public int WhiteBalanceR { get; set; } = 52;
    public int WhiteBalanceB { get; set; } = 95;
    public int UsbBandwidth { get; set; } = 80;
    public bool HighSpeedMode { get; set; } = true;
    public bool AutoExposure { get; set; } = false;
    public bool AutoGain { get; set; } = false;
    public bool DebayerInLive { get; set; } = true;

    public CameraStreamConfig Clone() => new()
    {
        Width = Width,
        Height = Height,
        StartX = StartX,
        StartY = StartY,
        Binning = Binning,
        BitDepth = BitDepth,
        ExposureMs = ExposureMs,
        Gain = Gain,
        Offset = Offset,
        WhiteBalanceR = WhiteBalanceR,
        WhiteBalanceB = WhiteBalanceB,
        UsbBandwidth = UsbBandwidth,
        HighSpeedMode = HighSpeedMode,
        AutoExposure = AutoExposure,
        AutoGain = AutoGain,
        DebayerInLive = DebayerInLive
    };
}

/// <summary>
/// Paramètres complets d'optimisation pour le moteur de Live Stacking planétaire, lunaire et solaire.
/// </summary>
public sealed class LiveStackingOptions
{
    // 1. Buffer glissant & Accumulation
    public int RollingBufferSize { get; set; } = 200;
    public bool EnableQualityWeighting { get; set; } = true;
    public bool NormalizeBackground { get; set; } = false;
    public bool EnableSigmaClipping { get; set; } = false;
    public double SigmaThreshold { get; set; } = 3.0;
    public int SigmaInitialFrames { get; set; } = 6;

    // 2. Alignement & Suivi Temps Réel
    public LiveAlignmentMethod AlignmentMethod { get; set; } = LiveAlignmentMethod.AutoHybrid;
    public bool AutoDetectionThreshold { get; set; } = true;
    public int ManualDetectionThreshold8Bit { get; set; } = 35;
    public int MinObjectSizePixels { get; set; } = 18;
    public int MaxDriftPixels { get; set; } = 120;
    public bool RejectEdgeClippedFrames { get; set; } = false;

    // 3. Filtrage Qualité & Rejet Turbulence / Nuages
    public bool EnableQualityGate { get; set; } = true;
    public double KeepBestPercent { get; set; } = 30.0;
    public QualityAlgorithm QualityAlgorithm { get; set; } = QualityAlgorithm.GradientSharpness;
    public int NoiseRobust { get; set; } = 2;
    public bool EnableCloudBrightnessFilter { get; set; } = true;
    public int MaxBrightnessDropPercent { get; set; } = 35;
    public bool RejectOverexposed { get; set; } = false;
    public int MaxOverexposedPixels { get; set; } = 512;

    // 4. Affichage & Post-Traitement Temps Réel Non-Destructif
    public LiveViewDisplayMode ViewMode { get; set; } = LiveViewDisplayMode.SplitRawLiveVsStacked;
    public bool EnableLiveSharpening { get; set; } = true;
    public LiveWaveletSettings Wavelets { get; set; } = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary);
    public int SharpeningBlendPercent { get; set; } = 30;
    public double UnsharpRadius { get; set; } = 1.5;
    public double UnsharpAmount { get; set; } = 1.2;
    public bool EnableDigitalAdc { get; set; } = true;
    public bool AutoDigitalAdc { get; set; } = true;
    public int ManualAdcShiftRx { get; set; } = 0;
    public int ManualAdcShiftRy { get; set; } = 0;
    public int ManualAdcShiftBx { get; set; } = 0;
    public int ManualAdcShiftBy { get; set; } = 0;
    public double DisplayGamma { get; set; } = 1.0;
    public int DisplayBlackPoint8Bit { get; set; } = 0;
    public int DisplayWhitePoint8Bit { get; set; } = 255;

    // 5. Contrôle d'empilement, Analyse Live, Calibration & Améliorations Non-Destructives
    public bool IsStackingPaused { get; set; }
    public AutoWhiteBalanceMode AutoWhiteBalanceMode { get; set; } = AutoWhiteBalanceMode.None;
    public double WhiteBalanceGainR { get; set; } = 1.0;
    public double WhiteBalanceGainG { get; set; } = 1.0;
    public double WhiteBalanceGainB { get; set; } = 1.0;
    public bool HighlightOverExposed { get; set; }
    public int OverExposedThreshold8Bit { get; set; } = 254;
    public bool HistogramLogScale { get; set; }
    public bool FocusAssistantEnabled { get; set; }
    public LiveFocusMetricStrategy FocusStrategy { get; set; } = LiveFocusMetricStrategy.ContrastEdge;
    public bool SeeingMonitorEnabled { get; set; }
    public bool SeeingAutoThreshold { get; set; } = true;
    public double SeeingManualThreshold { get; set; }
    public double SeeingPercentThreshold { get; set; } = 60.0;
    public LiveCalibrationOptions Calibration { get; set; } = new();
    public LiveEnhancementSettings Enhancements { get; set; } = new();

    // 6. Lot 2 : ROI logicielle & Auto-ROI Tracking, Display FX, Réticules & Drift Graph
    public LiveRoiSettings Roi { get; set; } = new();
    public LiveDisplayFxSettings DisplayFx { get; set; } = new();
    public LiveReticuleMode ReticuleMode { get; set; } = LiveReticuleMode.None;
    public bool EnableDriftGraph { get; set; } = true;
    public bool AutoReconnectCamera { get; set; } = true;

    public LiveStackingOptions Clone() => new()
    {
        RollingBufferSize = RollingBufferSize,
        EnableQualityWeighting = EnableQualityWeighting,
        NormalizeBackground = NormalizeBackground,
        EnableSigmaClipping = EnableSigmaClipping,
        SigmaThreshold = SigmaThreshold,
        SigmaInitialFrames = SigmaInitialFrames,
        AlignmentMethod = AlignmentMethod,
        AutoDetectionThreshold = AutoDetectionThreshold,
        ManualDetectionThreshold8Bit = ManualDetectionThreshold8Bit,
        MinObjectSizePixels = MinObjectSizePixels,
        MaxDriftPixels = MaxDriftPixels,
        RejectEdgeClippedFrames = RejectEdgeClippedFrames,
        EnableQualityGate = EnableQualityGate,
        KeepBestPercent = KeepBestPercent,
        QualityAlgorithm = QualityAlgorithm,
        NoiseRobust = NoiseRobust,
        EnableCloudBrightnessFilter = EnableCloudBrightnessFilter,
        MaxBrightnessDropPercent = MaxBrightnessDropPercent,
        RejectOverexposed = RejectOverexposed,
        MaxOverexposedPixels = MaxOverexposedPixels,
        ViewMode = ViewMode,
        EnableLiveSharpening = EnableLiveSharpening,
        Wavelets = Wavelets.Clone(),
        SharpeningBlendPercent = SharpeningBlendPercent,
        UnsharpRadius = UnsharpRadius,
        UnsharpAmount = UnsharpAmount,
        EnableDigitalAdc = EnableDigitalAdc,
        AutoDigitalAdc = AutoDigitalAdc,
        ManualAdcShiftRx = ManualAdcShiftRx,
        ManualAdcShiftRy = ManualAdcShiftRy,
        ManualAdcShiftBx = ManualAdcShiftBx,
        ManualAdcShiftBy = ManualAdcShiftBy,
        DisplayGamma = DisplayGamma,
        DisplayBlackPoint8Bit = DisplayBlackPoint8Bit,
        DisplayWhitePoint8Bit = DisplayWhitePoint8Bit,
        IsStackingPaused = IsStackingPaused,
        AutoWhiteBalanceMode = AutoWhiteBalanceMode,
        WhiteBalanceGainR = WhiteBalanceGainR,
        WhiteBalanceGainG = WhiteBalanceGainG,
        WhiteBalanceGainB = WhiteBalanceGainB,
        HighlightOverExposed = HighlightOverExposed,
        OverExposedThreshold8Bit = OverExposedThreshold8Bit,
        HistogramLogScale = HistogramLogScale,
        FocusAssistantEnabled = FocusAssistantEnabled,
        FocusStrategy = FocusStrategy,
        SeeingMonitorEnabled = SeeingMonitorEnabled,
        SeeingAutoThreshold = SeeingAutoThreshold,
        SeeingManualThreshold = SeeingManualThreshold,
        SeeingPercentThreshold = SeeingPercentThreshold,
        Calibration = Calibration.Clone(),
        Enhancements = Enhancements.Clone(),
        Roi = Roi.Clone(),
        DisplayFx = DisplayFx.Clone(),
        ReticuleMode = ReticuleMode,
        EnableDriftGraph = EnableDriftGraph,
        AutoReconnectCamera = AutoReconnectCamera
    };
}

/// <summary>
/// Télémétrie temps réel de la session de Live Stacking pour l'overlay HUD.
/// </summary>
public sealed record LiveStackingTelemetry(
    double CaptureFps,
    double StackingFps,
    int TotalFramesReceived,
    int FramesAccepted,
    int FramesRejectedQuality,
    int FramesRejectedDriftOrCloud,
    int CurrentBufferCount,
    int MaxBufferCapacity,
    double CurrentQualityScore,
    double BestQualityScore,
    double ThresholdQualityScore,
    double CurrentShiftX,
    double CurrentShiftY,
    double SensorTemperatureC,
    bool IsRecordingSer,
    int RecordedSerFrames,
    string ActiveAlignmentMode,
    string? LastRejectReason = null,
    int DroppedFrames = 0,
    LocalVideoPlaybackState? LocalVideoState = null,
    LiveHistogramData? Histogram = null,
    LiveFocusSnapshot? FocusSnapshot = null,
    LiveSeeingSnapshot? SeeingSnapshot = null,
    AtmosphericDispersionCorrector.AdcAlignmentMeasurement? AdcMeasurement = null,
    bool IsStackingPaused = false,
    bool IsCapturingCalibration = false,
    LiveCalibrationMode CalibrationCaptureMode = LiveCalibrationMode.None,
    int CalibrationCapturedFrames = 0,
    int CalibrationTargetFrames = 0,
    bool HasMasterDark = false,
    bool HasMasterFlat = false,
    bool IsSerPausedBySeeing = false,
    int SerSequenceIndex = 0,
    int SerSequenceTotal = 0,
    long SerFramesRecorded = 0,
    double SerElapsedSeconds = 0.0,
    LiveDriftSnapshot? DriftSnapshot = null,
    LiveCollimationMeasurement? CollimationMeasurement = null,
    int ActiveRoiX = 0,
    int ActiveRoiY = 0,
    int ActiveRoiWidth = 0,
    int ActiveRoiHeight = 0,
    bool HasGhostFrame = false,
    CameraThermalState? ThermalState = null,
    bool IsReconnectingCamera = false,
    int ReconnectAttempt = 0);

/// <summary>
/// Résultat de la prise d'un instantané (Snapshot) pendant le Live Stacking.
/// </summary>
public sealed record LiveSnapshotResult(
    bool Success,
    string RawFitsOrTiffPath,
    string SharpenedPngPath,
    int StackedFrameCount,
    string? ErrorMessage = null,
    string? Sharpened16BitPath = null);

/// <summary>
/// État temps réel de la capture SER avancée (limites, séquences, pause seeing).
/// </summary>
public sealed record SerRecordingStatus(
    bool IsRecording,
    bool IsPausedBySeeing,
    bool IsInterCapturePause,
    int SequenceIndex,
    int SequenceTotal,
    long FramesRecorded,
    double ElapsedSeconds,
    string? CurrentFilePath,
    string? LastCompletedFilePath = null,
    bool Completed = false);

/// <summary>
/// Progression temps réel d'une capture de Master Dark / Master Flat en direct.
/// </summary>
public sealed record LiveCalibrationProgress(
    LiveCalibrationMode Mode,
    int CapturedFrames,
    int TargetFrames,
    bool HasMasterDark,
    bool HasMasterFlat,
    bool IsCompleted);

/// <summary>
/// Métadonnées complètes de session et caméra pour l'en-tête SER et le fichier sidecar <c>.CameraSettings.txt</c>.
/// </summary>
public sealed record SerRecordingMetadata(
    string InstrumentName = "Camera",
    string Observer = "CassiniFlow Live",
    string Telescope = "Planetary Live",
    string TargetName = "",
    DateTime? StartTimeUtc = null,
    DateTime? EndTimeUtc = null,
    double ExposureMs = 0.0,
    int Gain = 0,
    int Offset = 0,
    int WhiteBalanceR = 50,
    int WhiteBalanceB = 50,
    int Binning = 1,
    int Width = 0,
    int Height = 0,
    int Channels = 1,
    int BitDepth = 8,
    bool IsBayerRaw = false,
    BayerPattern BayerPattern = BayerPattern.Rggb,
    double SensorTemperatureC = 0.0,
    long FramesRecorded = 0,
    double DurationSeconds = 0.0,
    bool UseSeeingMonitorTrigger = false,
    SerCaptureLimitMode LimitMode = SerCaptureLimitMode.Unlimited);
