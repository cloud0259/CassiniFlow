using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Moteur de domaine pur pour le Live Stacking planétaire, lunaire et solaire haute cadence.
/// Implémente un buffer glissant des N meilleures trames (Rolling Top-K), un accumulateur pondéré par pixel
/// avec recomputation périodique anti-dérive, un alignement hybride (CoG sub-pixel / Corrélation de phase surface)
/// et un post-traitement d'affichage non destructif 16-bit.
/// </summary>
public sealed class LiveStackingEngine : IDisposable
{
    private sealed class BufferedFrameEntry
    {
        public required AstroFrame AlignedFrame { get; init; }
        public required byte[]? CoverageMask { get; init; }
        public required double QualityScore { get; init; }
        public required double Weight { get; init; }
        public required long SequenceNumber { get; init; }
    }

    private readonly object _sync = new();
    private readonly object _processLock = new();
    private readonly object _histogramLock = new();
    private readonly ISurfaceCorrelator? _surfaceCorrelator;
    private readonly ATrousWaveletEngine _waveletEngine = new();
    private readonly LiveCalibrationProcessor _calibrationProcessor = new();
    private readonly LiveEnhancementProcessor _enhancementProcessor = new();
    private readonly LiveFocusAssistantService _focusAssistant = new();
    private readonly LiveSeeingMonitorService _seeingMonitor = new();
    private readonly LiveDriftTrackerService _driftTracker = new();
    private readonly LiveHistogramData _liveHistogramScratch = new();
    private readonly LiveHistogramData _displayHistogramScratch = new();
    private readonly List<BufferedFrameEntry> _rollingBuffer = [];
    private readonly Queue<double> _recentScoresWindow = new(128);
    private readonly Queue<double> _recentBrightnessWindow = new(64);
    private readonly double[] _scoreScratch = new double[128];

    private double[] _accumulator = [];
    private double[] _pixelWeightAccumulator = [];
    private double _brightnessWindowSum;
    private int _width;
    private int _height;
    private int _channels;
    private long _stackVersion;
    private long _resetEpoch;
    private int _evictionsSinceRecompute;

    private AstroFrame? _referenceFrame;
    private AstroFrame? _planetReferenceFrame;
    private AstroFrame? _latestLiveFrame;
    private AstroFrame? _latestAlignedLiveFrame;
    private AstroFrame? _calibrationScratchFrame;
    private double _lastValidCenterX = -1;
    private double _lastValidCenterY = -1;
    private int _lockedRoiSide;
    private long _sequenceCounter;

    private bool _hasLiveHistogram;
    private bool _hasDisplayHistogram;
    private bool _preferLiveHistogram;
    private LiveFocusSnapshot? _latestFocusSnapshot;
    private LiveSeeingSnapshot? _latestSeeingSnapshot;
    private AtmosphericDispersionCorrector.AdcAlignmentMeasurement? _latestAdcMeasurement;
    private LiveCollimationMeasurement? _latestCollimationMeasurement;
    private AstroFrame? _ghostReferenceFrame;
    private int _activeRoiX;
    private int _activeRoiY;
    private int _activeRoiWidth;
    private int _activeRoiHeight;
    private bool _isStackingPaused;
    private bool _isStackingPausedVolatile;
    private bool _wasStackingPaused;
    private bool _disposed;

    // Cache LUT 16-bit pour ApplyDisplayTransferFunction
    private static readonly object LutCacheLock = new();
    private static ushort[]? _cachedDisplayLut;
    private static int _cachedBp16 = -1;
    private static int _cachedWp16 = -1;
    private static double _cachedGamma = -1.0;

    // Compteurs de télémétrie
    private int _totalFramesReceived;
    private int _framesAccepted;
    private int _framesRejectedQuality;
    private int _framesRejectedDriftOrCloud;
    private double _currentQualityScore;
    private double _bestQualityScore;
    private double _thresholdQualityScore;
    private double _currentShiftX;
    private double _currentShiftY;
    private string _activeAlignmentMode = "Auto (CoG)";
    private string? _lastRejectReason;

    public LiveStackingEngine(ISurfaceCorrelator? surfaceCorrelator = null)
    {
        _surfaceCorrelator = surfaceCorrelator;
    }

    public long StackVersion
    {
        get { lock (_sync) return _stackVersion; }
    }

    /// <summary>Processeur de calibration temps réel détenu par le moteur.</summary>
    public LiveCalibrationProcessor CalibrationProcessor => _calibrationProcessor;

    /// <summary>Indique si un Master Dark est actuellement chargé.</summary>
    public bool HasMasterDark => _calibrationProcessor.MasterDark is not null;

    /// <summary>Indique si un Master Flat est actuellement chargé.</summary>
    public bool HasMasterFlat => _calibrationProcessor.MasterFlat is not null;

    /// <summary>Indique si une capture de trames de calibration (Dark/Flat) est en cours.</summary>
    public bool IsCapturingCalibration => _calibrationProcessor.ActiveCaptureMode != LiveCalibrationMode.None;

    /// <summary>Mode actif de capture de calibration (<c>None</c>, <c>CapturingDark</c> ou <c>CapturingFlat</c>).</summary>
    public LiveCalibrationMode CalibrationCaptureMode => _calibrationProcessor.ActiveCaptureMode;

    /// <summary>Nombre de trames déjà accumulées pendant la capture de calibration en cours.</summary>
    public int CalibrationCapturedFrames => _calibrationProcessor.CapturedCalibrationCount;

    /// <summary>Nombre cible de trames à capturer pour la calibration en cours.</summary>
    public int CalibrationTargetFrames => _calibrationProcessor.TargetCalibrationCount;

    /// <summary>Démarre la capture en direct de <paramref name="frameCount"/> trames Dark.</summary>
    public void StartLiveDarkCapture(int frameCount)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.StartDarkCapture(frameCount);
    }

    /// <summary>Démarre la capture en direct de <paramref name="frameCount"/> trames Flat.</summary>
    public void StartLiveFlatCapture(int frameCount)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.StartFlatCapture(frameCount);
    }

    /// <summary>Annule la capture de calibration en cours sans altérer les Masters existants.</summary>
    public void CancelLiveCalibrationCapture()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.CancelCalibrationCapture();
    }

    /// <summary>Supprime le Master Dark actif.</summary>
    public void ClearLiveMasterDark()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.ClearMasterDark();
    }

    /// <summary>Supprime le Master Flat actif.</summary>
    public void ClearLiveMasterFlat()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.ClearMasterFlat();
    }

    /// <summary>Définit manuellement un Master Dark (ou <c>null</c> pour effacer).</summary>
    public void SetMasterDark(AstroFrame? masterDark)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.SetMasterDark(masterDark);
    }

    /// <summary>Définit manuellement un Master Flat (ou <c>null</c> pour effacer).</summary>
    public void SetMasterFlat(AstroFrame? masterFlat)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _calibrationProcessor.SetMasterFlat(masterFlat);
    }

    /// <summary>Réinitialise le score pic de l'assistant de mise au point.</summary>
    public void ResetFocusAssistantPeak()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _focusAssistant.ResetPeak();
        lock (_sync)
        {
            if (_latestFocusSnapshot is not null)
            {
                _latestFocusSnapshot = _latestFocusSnapshot with { PeakScore = 0.0 };
            }
        }
    }

    /// <summary>Réinitialise l'historique et l'instantané du moniteur de seeing.</summary>
    public void ResetSeeingMonitor()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        _seeingMonitor.Reset();
        lock (_sync)
        {
            _latestSeeingSnapshot = null;
        }
    }

    public bool HasGhostFrame
    {
        get { lock (_sync) return _ghostReferenceFrame is not null; }
    }

    public void SetGhostReferenceFrame(AstroFrame? frame)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        lock (_sync)
        {
            _ghostReferenceFrame = frame?.Clone();
        }
    }

    public bool CaptureCurrentAsGhostFrame(LiveStackingOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        var snap = GetRawStackedSnapshot();
        AstroFrame? source = snap?.Frame;
        if (source is null)
        {
            lock (_sync)
            {
                source = _latestLiveFrame?.Clone();
            }
        }
        if (source is null) return false;

        lock (_sync)
        {
            _ghostReferenceFrame = source.Clone();
        }
        return true;
    }

    public void ClearGhostReferenceFrame()
    {
        lock (_sync)
        {
            _ghostReferenceFrame = null;
        }
    }

    public void ResetDriftTracker()
    {
        _driftTracker.Reset();
    }

    /// <summary>Retourne un instantané thread-safe du dernier histogramme calculé (affichage ou live).</summary>
    public LiveHistogramData? GetLatestHistogramSnapshot()
    {
        lock (_histogramLock)
        {
            if (_preferLiveHistogram && _hasLiveHistogram)
            {
                return _liveHistogramScratch.Clone();
            }

            return _hasDisplayHistogram
                ? _displayHistogramScratch.Clone()
                : (_hasLiveHistogram ? _liveHistogramScratch.Clone() : null);
        }
    }

    /// <summary>
    /// Calcule les bornes Auto-Stretch (BlackPoint / WhitePoint 8-bit) sur la trame courante pré-étirement.
    /// </summary>
    public AutoStretchResult ComputeCurrentAutoStretch(LiveStackingOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        bool preferRawLive = options?.ViewMode == LiveViewDisplayMode.RawLive;
        var snap = preferRawLive ? null : GetRawStackedSnapshot();

        AstroFrame? source = snap?.Frame;
        if (source is null)
        {
            lock (_sync)
            {
                source = _latestLiveFrame?.Clone();
            }
        }

        if (source is null)
        {
            return new AutoStretchResult(0, 255);
        }

        if (options is not null)
        {
            var preStretchOpts = options.Clone();
            preStretchOpts.DisplayBlackPoint8Bit = 0;
            preStretchOpts.DisplayWhitePoint8Bit = 255;
            preStretchOpts.DisplayGamma = 1.0;
            preStretchOpts.HighlightOverExposed = false;

            if (snap is not null &&
                options.ViewMode != LiveViewDisplayMode.RawStack &&
                options.ViewMode != LiveViewDisplayMode.SplitRawLiveVsRawStack)
            {
                source = RenderDisplayFrameCore(source, snap.Value.StackVersion, preStretchOpts, updateDisplayHistogram: false);
            }
            else
            {
                source = RenderRawDisplayFrameCore(source, preStretchOpts, updateDisplayHistogram: false);
            }
        }

        return LiveAnalysisService.ComputeAutoStretch(source);
    }

    /// <summary>
    /// Calcule les gains R/G/B de balance des blancs automatique sur le stack brut courant (ou la dernière trame live).
    /// </summary>
    public AutoWhiteBalanceResult ComputeCurrentAutoWhiteBalance(AutoWhiteBalanceMode mode)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        if (mode == AutoWhiteBalanceMode.None)
        {
            return new AutoWhiteBalanceResult(1.0, 1.0, 1.0);
        }

        AstroFrame? frame = GetRawStackedSnapshot()?.Frame;
        if (frame is null)
        {
            lock (_sync)
            {
                frame = _latestLiveFrame?.Clone();
            }
        }

        if (frame is null || frame.Channels != 3)
        {
            return new AutoWhiteBalanceResult(1.0, 1.0, 1.0);
        }

        return LiveAnalysisService.ComputeAutoWhiteBalance(frame, mode);
    }

    /// <summary>
    /// Réinitialise la ligne de base du filtre anti-nuages (utile lors d'un changement d'exposition/gain).
    /// </summary>
    public void ResetBrightnessBaseline()
    {
        lock (_sync)
        {
            _recentBrightnessWindow.Clear();
            _brightnessWindowSum = 0;
        }
    }

    /// <summary>
    /// Signale une discontinuité du flux (ex: rebouclage d'une vidéo locale sans reset du stack)
    /// pour éviter qu'un saut de position ne déclenche un blocage MaxDriftPixels.
    /// </summary>
    public void NotifyStreamDiscontinuity()
    {
        lock (_sync)
        {
            _lastValidCenterX = -1;
            _lastValidCenterY = -1;
        }
    }

    /// <summary>
    /// Retourne la dernière trame live brute (débayérisée) et la dernière trame alignée acceptée.
    /// </summary>
    public (AstroFrame? RawLive, AstroFrame? AlignedLive) GetLatestLiveFrames()
    {
        lock (_sync)
        {
            return (_latestLiveFrame, _latestAlignedLiveFrame);
        }
    }

    /// <summary>
    /// Réinitialise complètement le buffer glissant, l'accumulateur et les compteurs de session
    /// (tout en conservant la dernière trame live ainsi que les Master Dark / Master Flat).
    /// </summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        lock (_sync)
        {
            _rollingBuffer.Clear();
            _recentScoresWindow.Clear();
            _recentBrightnessWindow.Clear();
            _brightnessWindowSum = 0;
            if (_accumulator.Length > 0)
            {
                Array.Clear(_accumulator, 0, _accumulator.Length);
            }
            if (_pixelWeightAccumulator.Length > 0)
            {
                Array.Clear(_pixelWeightAccumulator, 0, _pixelWeightAccumulator.Length);
            }
            _evictionsSinceRecompute = 0;
            _stackVersion++;
            Interlocked.Increment(ref _resetEpoch);
            _waveletEngine.InvalidateCache();
            _referenceFrame = null;
            _planetReferenceFrame = null;
            _latestAlignedLiveFrame = null;
            _latestFocusSnapshot = null;
            _latestSeeingSnapshot = null;
            _latestAdcMeasurement = null;
            _isStackingPaused = false;
            Volatile.Write(ref _isStackingPausedVolatile, false);
            _wasStackingPaused = false;
            _lastValidCenterX = -1;
            _lastValidCenterY = -1;
            _lockedRoiSide = 0;
            _sequenceCounter = 0;

            _totalFramesReceived = 0;
            _framesAccepted = 0;
            _framesRejectedQuality = 0;
            _framesRejectedDriftOrCloud = 0;
            _currentQualityScore = 0;
            _bestQualityScore = 0;
            _thresholdQualityScore = 0;
            _currentShiftX = 0;
            _currentShiftY = 0;
            _lastRejectReason = null;
        }

        _focusAssistant.Reset();
        _seeingMonitor.Reset();
        _driftTracker.Reset();
        lock (_sync)
        {
            _latestCollimationMeasurement = null;
        }
        lock (_histogramLock)
        {
            _hasLiveHistogram = false;
            _hasDisplayHistogram = false;
            _preferLiveHistogram = false;
        }
    }

    /// <summary>
    /// Traite une nouvelle trame entrante, met à jour le buffer glissant Top-K si elle passe les filtres,
    /// et retourne true si l'empilement a été modifié.
    /// </summary>
    public bool ProcessFrame(AstroFrame inputFrame, LiveStackingOptions options, bool debayerIfRaw = true)
    {
        ArgumentNullException.ThrowIfNull(inputFrame);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        // 1. Calibration pré-débayérisation (sans jamais muter inputFrame ni laisser fuir _calibrationScratchFrame)
        //    et débayérisation à la volée si trame RAW couleur (1 canal ou 3 canaux mono issus d'OpenCV)
        AstroFrame workingFrame;
        bool calibCapturedOnly = false;
        lock (_processLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

            bool needsCalib = _calibrationProcessor.NeedsProcessing(options.Calibration);
            workingFrame = inputFrame;

            if (debayerIfRaw && inputFrame.IsBayerRaw && inputFrame.Channels == 3 && ImageProcessor.IsMonochrome(inputFrame))
            {
                workingFrame = CollapseMonoToSingleChannel(inputFrame);
            }
            else if (needsCalib)
            {
                workingFrame = CopyToCalibrationScratch(inputFrame);
            }

            if (needsCalib)
            {
                bool applied = _calibrationProcessor.ProcessFrame(workingFrame, options.Calibration);
                if (!applied)
                {
                    calibCapturedOnly = true;
                }
            }

            if (debayerIfRaw && workingFrame.IsBayerRaw && workingFrame.Channels == 1)
            {
                workingFrame = ImageProcessor.Debayer(workingFrame, workingFrame.BayerPattern, DebayerAlgorithm.HqLinear);
            }

            if (ReferenceEquals(workingFrame, inputFrame) || ReferenceEquals(workingFrame, _calibrationScratchFrame))
            {
                workingFrame = workingFrame.Clone();
            }

            // ROI logicielle & Auto-ROI Tracking (avant analyse/empilement pour maximiser la réactivité)
            if (options.Roi.Enabled && options.Roi.Width >= 32 && options.Roi.Height >= 32 &&
                (options.Roi.Width < workingFrame.Width || options.Roi.Height < workingFrame.Height))
            {
                int roiW = Math.Clamp(options.Roi.Width, 32, workingFrame.Width);
                int roiH = Math.Clamp(options.Roi.Height, 32, workingFrame.Height);
                int rx = _activeRoiWidth == roiW && _activeRoiHeight == roiH
                    ? _activeRoiX
                    : Math.Clamp(options.Roi.X, 0, workingFrame.Width - roiW);
                int ry = _activeRoiWidth == roiW && _activeRoiHeight == roiH
                    ? _activeRoiY
                    : Math.Clamp(options.Roi.Y, 0, workingFrame.Height - roiH);

                if (options.Roi.AutoTrack)
                {
                    var det = StabilisationAndQualityEngine.DetectPlanetOrObject(
                        workingFrame,
                        checkObject: true,
                        autoThreshold: options.AutoDetectionThreshold,
                        manualThreshold8Bit: options.ManualDetectionThreshold8Bit,
                        minObjectSizePixels: Math.Max(8, options.MinObjectSizePixels),
                        shadowEdge: LunarShadowEdge.None,
                        checkOverexposed: false,
                        maxOverexposedPixels: 0);
                    if (det.DetectedPixelCount >= 8)
                    {
                        int targetX = Math.Clamp((int)Math.Round(det.CentroidX - roiW * 0.5), 0, workingFrame.Width - roiW);
                        int targetY = Math.Clamp((int)Math.Round(det.CentroidY - roiH * 0.5), 0, workingFrame.Height - roiH);
                        int deadband = Math.Max(0, options.Roi.AutoTrackDeadbandPx);
                        if (Math.Abs(targetX - rx) > deadband || Math.Abs(targetY - ry) > deadband)
                        {
                            rx = Math.Clamp((int)Math.Round(rx + (targetX - rx) * 0.5), 0, workingFrame.Width - roiW);
                            ry = Math.Clamp((int)Math.Round(ry + (targetY - ry) * 0.5), 0, workingFrame.Height - roiH);
                        }
                    }
                }

                _activeRoiX = rx;
                _activeRoiY = ry;
                _activeRoiWidth = roiW;
                _activeRoiHeight = roiH;
                workingFrame = LiveDisplayFxProcessor.ApplySoftwareRoiCrop(workingFrame, rx, ry, roiW, roiH);
            }
            else
            {
                _activeRoiX = 0;
                _activeRoiY = 0;
                _activeRoiWidth = workingFrame.Width;
                _activeRoiHeight = workingFrame.Height;
            }
        }

        LiveCollimationMeasurement? collimationMeas = options.ReticuleMode == LiveReticuleMode.Collimation
            ? LiveCollimationAnalyzer.Measure(workingFrame)
            : null;

        // 2. Analyse temps réel hors _sync (verrous feuilles uniquement)
        Volatile.Write(ref _isStackingPausedVolatile, options.IsStackingPaused);
        lock (_histogramLock)
        {
            LiveHistogramData.Compute(workingFrame, _liveHistogramScratch, options.OverExposedThreshold8Bit);
            _hasLiveHistogram = true;
            _preferLiveHistogram = calibCapturedOnly || options.IsStackingPaused;
        }

        LiveFocusSnapshot? focusSnap = options.FocusAssistantEnabled
            ? _focusAssistant.Evaluate(workingFrame, options.FocusStrategy)
            : null;

        AtmosphericDispersionCorrector.AdcAlignmentMeasurement? adcMeas = workingFrame.Channels == 3
            ? AtmosphericDispersionCorrector.MeasureAlignment(workingFrame)
            : null;

        long epochBefore = Interlocked.Read(ref _resetEpoch);
        LiveSeeingSnapshot? preStackSeeingSnap = null;
        if ((calibCapturedOnly || options.IsStackingPaused) && options.SeeingMonitorEnabled)
        {
            double liveQuality = StabilisationAndQualityEngine.ComputeQualityScore(
                workingFrame,
                options.QualityAlgorithm,
                noiseRobust: options.NoiseRobust);
            preStackSeeingSnap = _seeingMonitor.RecordSample(liveQuality, BuildSeeingSettings(options));
        }

        // 3. Mise à jour atomique de l'état live / empilement sous _sync
        bool accepted = ProcessFrameLocked(
            workingFrame,
            options,
            calibCapturedOnly,
            focusSnap,
            adcMeas,
            collimationMeas,
            epochBefore,
            preStackSeeingSnap,
            out double? seeingQualityInput,
            out long resetEpoch);

        // 4. Enregistrement Seeing Monitor hors _sync pour respecter la hiérarchie de verrous
        if (seeingQualityInput.HasValue)
        {
            var seeingSnap = _seeingMonitor.RecordSample(seeingQualityInput.Value, BuildSeeingSettings(options));
            lock (_sync)
            {
                if (_resetEpoch == resetEpoch)
                {
                    _latestSeeingSnapshot = seeingSnap;
                }
            }
        }

        return accepted;
    }

    private bool ProcessFrameLocked(
        AstroFrame workingFrame,
        LiveStackingOptions options,
        bool calibCapturedOnly,
        LiveFocusSnapshot? focusSnap,
        AtmosphericDispersionCorrector.AdcAlignmentMeasurement? adcMeas,
        LiveCollimationMeasurement? collimationMeas,
        long epochBefore,
        LiveSeeingSnapshot? preStackSeeingSnap,
        out double? seeingQualityInput,
        out long resetEpoch)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            resetEpoch = _resetEpoch;
            seeingQualityInput = null;

            // Conserver la dernière trame live pour l'affichage brut et le split-screen
            _latestLiveFrame = workingFrame;
            _latestFocusSnapshot = focusSnap;
            _latestAdcMeasurement = adcMeas;
            _latestCollimationMeasurement = collimationMeas;
            _isStackingPaused = options.IsStackingPaused;

            if (calibCapturedOnly)
            {
                if (_resetEpoch == epochBefore)
                {
                    _latestSeeingSnapshot = options.SeeingMonitorEnabled ? preStackSeeingSnap : null;
                }
                return false;
            }

            if (options.IsStackingPaused)
            {
                _wasStackingPaused = true;
                _latestAlignedLiveFrame = null;
                if (_resetEpoch == epochBefore)
                {
                    _latestSeeingSnapshot = options.SeeingMonitorEnabled ? preStackSeeingSnap : null;
                }
                if (_rollingBuffer.Count == 0 && (workingFrame.Width != _width || workingFrame.Height != _height || workingFrame.Channels != _channels))
                {
                    InitializeDimensions(workingFrame.Width, workingFrame.Height, workingFrame.Channels, workingFrame.OriginalBitDepth);
                }
                return false;
            }

            if (_wasStackingPaused)
            {
                _wasStackingPaused = false;
                _lastValidCenterX = -1;
                _lastValidCenterY = -1;
            }

            _totalFramesReceived++;
            _sequenceCounter++;

            // Si les dimensions ou le nombre de canaux changent (ex: changement de ROI), réinitialiser l'accumulateur
            if (workingFrame.Width != _width || workingFrame.Height != _height || workingFrame.Channels != _channels)
            {
                InitializeDimensions(workingFrame.Width, workingFrame.Height, workingFrame.Channels, workingFrame.OriginalBitDepth);
            }

            // 2. Filtre de luminosité / passage nuageux
            double meanLum = ComputeMeanLuminance8Bit(workingFrame);
            if (options.EnableCloudBrightnessFilter && _recentBrightnessWindow.Count >= 8)
            {
                double avgRecentBrightness = _brightnessWindowSum / _recentBrightnessWindow.Count;
                if (avgRecentBrightness > 8.0)
                {
                    double dropRatio = (avgRecentBrightness - meanLum) / avgRecentBrightness * 100.0;
                    if (dropRatio > options.MaxBrightnessDropPercent)
                    {
                        _framesRejectedDriftOrCloud++;
                        _lastRejectReason = "Cloud / Brightness drop";
                        if (options.SeeingMonitorEnabled) seeingQualityInput = 0.0;
                        return false;
                    }
                }
            }

            // 3. Détection d'objet, vérification de surexposition et alignement hybride
            var detection = StabilisationAndQualityEngine.DetectPlanetOrObject(
                workingFrame,
                checkObject: true,
                autoThreshold: options.AutoDetectionThreshold,
                manualThreshold8Bit: options.ManualDetectionThreshold8Bit,
                minObjectSizePixels: options.MinObjectSizePixels,
                shadowEdge: LunarShadowEdge.None,
                checkOverexposed: options.RejectOverexposed,
                maxOverexposedPixels: options.MaxOverexposedPixels,
                rejectClippedObjects: options.RejectEdgeClippedFrames);

            bool isSurfaceScene = detection.DetectedPixelCount > (_width * _height * 2 / 5);

            // Choix du mode d'alignement effectif (C1: en AutoHybrid, ne jamais contourner un rejet planétaire via Surface)
            bool useSurfaceAlignment = options.AlignmentMethod switch
            {
                LiveAlignmentMethod.PlanetCog => false,
                LiveAlignmentMethod.SurfacePhaseCorrelation => true,
                _ => isSurfaceScene
            };

            if (!useSurfaceAlignment && !detection.Accepted)
            {
                _framesRejectedDriftOrCloud++;
                _lastRejectReason = detection.RejectionReason ?? "Object rejected";
                if (options.SeeingMonitorEnabled) seeingQualityInput = 0.0;
                return false;
            }

            double shiftX = 0;
            double shiftY = 0;

            if (!useSurfaceAlignment)
            {
                _activeAlignmentMode = options.AlignmentMethod == LiveAlignmentMethod.AutoHybrid ? "Auto (CoG)" : "Planet CoG";
                int estRadius = Math.Max(20, (int)Math.Ceiling(Math.Sqrt(Math.Max(1, detection.DetectedPixelCount) / Math.PI)));
                var (subCogX, subCogY) = ComputeSubPixelCentroid(
                    workingFrame,
                    detection.CentroidX,
                    detection.CentroidY,
                    detection.Threshold8BitUsed,
                    estRadius + 24);

                // Vérification du saut maximal (MaxDriftPixels) entre trames consécutives
                if (_lastValidCenterX >= 0 && options.MaxDriftPixels > 0)
                {
                    double jump = Math.Sqrt(
                        (subCogX - _lastValidCenterX) * (subCogX - _lastValidCenterX) +
                        (subCogY - _lastValidCenterY) * (subCogY - _lastValidCenterY));

                    if (jump > options.MaxDriftPixels)
                    {
                        _framesRejectedDriftOrCloud++;
                        _lastRejectReason = $"Drift jump ({jump:F1} px > {options.MaxDriftPixels} px)";
                        if (options.SeeingMonitorEnabled) seeingQualityInput = 0.0;
                        return false;
                    }
                }

                _lastValidCenterX = subCogX;
                _lastValidCenterY = subCogY;

                // Décalage requis pour centrer l'astre au milieu du canevas
                shiftX = (_width * 0.5) - subCogX;
                shiftY = (_height * 0.5) - subCogY;

                // Étape 2 (alignement type mode Full) : raffinement sub-pixel par corrélation de phase FFT sur ROI planétaire
                if (_surfaceCorrelator is not null && _planetReferenceFrame is not null && _width >= 64 && _height >= 64)
                {
                    int roiSide = _lockedRoiSide > 0 ? _lockedRoiSide : Math.Clamp((estRadius + 24) * 2, 64, Math.Min(256, Math.Min(_width, _height)));
                    int intSx = (int)Math.Round(shiftX);
                    int intSy = (int)Math.Round(shiftY);
                    int curCenterX = (int)Math.Round((_width * 0.5) - intSx);
                    int curCenterY = (int)Math.Round((_height * 0.5) - intSy);
                    int curX0 = Math.Clamp(curCenterX - roiSide / 2, 0, Math.Max(0, _width - roiSide));
                    int curY0 = Math.Clamp(curCenterY - roiSide / 2, 0, Math.Max(0, _height - roiSide));
                    int refX0 = Math.Clamp((_width - roiSide) / 2, 0, Math.Max(0, _width - roiSide));
                    int refY0 = Math.Clamp((_height - roiSide) / 2, 0, Math.Max(0, _height - roiSide));

                    var curRoi = CropRoi(workingFrame, curX0, curY0, roiSide, roiSide);
                    var refRoi = CropRoi(_planetReferenceFrame, refX0, refY0, roiSide, roiSide);
                    var fftCorr = _surfaceCorrelator.ComputeShift(curRoi, refRoi);
                    if (fftCorr.IsValid && Math.Abs(fftCorr.ShiftX) <= 4.0 && Math.Abs(fftCorr.ShiftY) <= 4.0)
                    {
                        shiftX = (refX0 - curX0) + fftCorr.ShiftX;
                        shiftY = (refY0 - curY0) + fftCorr.ShiftY;
                        _activeAlignmentMode = options.AlignmentMethod == LiveAlignmentMethod.AutoHybrid ? "Auto (CoG+FFT)" : "Planet (CoG+FFT)";
                    }
                }
            }
            else
            {
                _activeAlignmentMode = options.AlignmentMethod == LiveAlignmentMethod.AutoHybrid ? "Auto (Surface)" : "Surface";
                if (_referenceFrame is not null)
                {
                    var corr = ComputeSurfaceShift(workingFrame, _referenceFrame);
                    if (!corr.IsValid)
                    {
                        _framesRejectedDriftOrCloud++;
                        _lastRejectReason = "Surface correlation failed";
                        if (options.SeeingMonitorEnabled) seeingQualityInput = 0.0;
                        return false;
                    }
                    shiftX = corr.ShiftX;
                    shiftY = corr.ShiftY;
                    double totalDrift = Math.Sqrt(shiftX * shiftX + shiftY * shiftY);
                    if (options.MaxDriftPixels > 0 && totalDrift > options.MaxDriftPixels)
                    {
                        _framesRejectedDriftOrCloud++;
                        _lastRejectReason = $"Surface drift ({totalDrift:F1} px > {options.MaxDriftPixels} px)";
                        if (options.SeeingMonitorEnabled) seeingQualityInput = 0.0;
                        return false;
                    }
                }
            }

            _currentShiftX = shiftX;
            _currentShiftY = shiftY;
            if (options.EnableDriftGraph)
            {
                _driftTracker.RecordSample(shiftX, shiftY);
            }

            // Mémoriser la luminosité valide dans la fenêtre glissante (sans LINQ)
            if (_recentBrightnessWindow.Count >= 64)
            {
                _brightnessWindowSum -= _recentBrightnessWindow.Dequeue();
            }
            _recentBrightnessWindow.Enqueue(meanLum);
            _brightnessWindowSum += meanLum;

            // 4. Évaluation de la qualité de seeing (sur ROI planétaire si applicable pour ne pas scorer le bruit du fond de ciel)
            double quality = useSurfaceAlignment
                ? StabilisationAndQualityEngine.ComputeQualityScore(workingFrame, options.QualityAlgorithm, noiseRobust: options.NoiseRobust)
                : ComputePlanetRoiQualityScore(workingFrame, _lastValidCenterX, _lastValidCenterY, detection.DetectedPixelCount, options.QualityAlgorithm, options.NoiseRobust);

            _currentQualityScore = quality;
            if (quality > _bestQualityScore)
            {
                _bestQualityScore = quality;
            }

            if (_recentScoresWindow.Count >= 120) _recentScoresWindow.Dequeue();
            _recentScoresWindow.Enqueue(quality);

            if (options.SeeingMonitorEnabled)
            {
                seeingQualityInput = quality;
            }
            else
            {
                _latestSeeingSnapshot = null;
            }

            // Calcul du seuil dynamique de qualité (Quality Gate)
            double dynamicThreshold = ComputeDynamicQualityThreshold(options);
            _thresholdQualityScore = dynamicThreshold;

            if (options.EnableQualityGate && _rollingBuffer.Count >= 6 && quality < dynamicThreshold)
            {
                _framesRejectedQuality++;
                _lastRejectReason = "Low seeing score";
                return false;
            }

            // Conserver une référence propre NON-SHIFTÉE (sans bords noirs) pour la corrélation de surface
            if (_referenceFrame is null || quality >= _referenceFrame.QualityScore)
            {
                var refCopy = workingFrame.Clone();
                refCopy.QualityScore = quality;
                _referenceFrame = refCopy;
            }

            // Préparation pour l'alignement : soustraction du fond de ciel AVANT le shift (et uniquement sur scènes planétaires)
            AstroFrame frameToAlign = workingFrame;
            if (options.NormalizeBackground && !useSurfaceAlignment)
            {
                if (ReferenceEquals(frameToAlign, _latestLiveFrame))
                {
                    frameToAlign = workingFrame.Clone();
                }
                SubtractSkyBackgroundPedestal(frameToAlign);
            }

            // Si Bayer RAW non débayérisée, préserver le motif CFA avec un décalage entier pair
            if (frameToAlign.IsBayerRaw && frameToAlign.Channels == 1)
            {
                shiftX = Math.Round(shiftX * 0.5) * 2.0;
                shiftY = Math.Round(shiftY * 0.5) * 2.0;
            }

            // 5. Alignement sub-pixel Bicubique Catmull-Rom 4x4 (préserve les détails fins vs bilinéaire) + masque de couverture
            AstroFrame alignedFrame;
            byte[]? coverageMask = null;
            if (Math.Abs(shiftX) < 0.05 && Math.Abs(shiftY) < 0.05)
            {
                alignedFrame = ReferenceEquals(frameToAlign, _latestLiveFrame)
                    ? frameToAlign.Clone()
                    : frameToAlign;
            }
            else if (frameToAlign.IsBayerRaw && frameToAlign.Channels == 1)
            {
                (alignedFrame, coverageMask) = ShiftFrameBilinearWithMask(frameToAlign, shiftX, shiftY);
            }
            else
            {
                (alignedFrame, coverageMask) = ShiftFrameBicubicWithMask(frameToAlign, shiftX, shiftY);
            }

            alignedFrame.QualityScore = quality;
            alignedFrame.DetectedCentroidX = _width / 2;
            alignedFrame.DetectedCentroidY = _height / 2;
            _latestAlignedLiveFrame = alignedFrame;

            if (!useSurfaceAlignment && _planetReferenceFrame is null)
            {
                _planetReferenceFrame = alignedFrame.Clone();
            }

            // 5b. Masquage Sigma-Clipped optionnel (SharpCap 4.2) contre pixels chauds / rayons cosmiques / pics locaux
            if (options.EnableSigmaClipping && _rollingBuffer.Count >= Math.Max(4, options.SigmaInitialFrames))
            {
                coverageMask = ApplySigmaClippingMask(alignedFrame, coverageMask, options.SigmaThreshold);
            }

            // 6. Insertion dans le Buffer Glissant Top-K strict et mise à jour O(1) avec pondération cubique
            int maxCap = Math.Clamp(options.RollingBufferSize, 5, 1000);
            PurgeExcessCapacity(maxCap);

            double weight = options.EnableQualityWeighting
                ? Math.Pow(Math.Clamp(quality / Math.Max(1.0, _bestQualityScore), 0.1, 1.0), 3.0)
                : 1.0;

            if (_rollingBuffer.Count >= maxCap)
            {
                // Strict Top-K : ne jamais évincer une bonne trame par simple ancienneté au profit d'une médiocre
                int evictIndex = -1;
                double minScore = double.MaxValue;
                for (int i = 0; i < _rollingBuffer.Count; i++)
                {
                    if (_rollingBuffer[i].QualityScore < minScore)
                    {
                        minScore = _rollingBuffer[i].QualityScore;
                        evictIndex = i;
                    }
                }

                if (evictIndex >= 0 && quality <= minScore)
                {
                    _framesRejectedQuality++;
                    _lastRejectReason = "Below buffer Top-K";
                    return false;
                }

                if (evictIndex >= 0)
                {
                    var evicted = _rollingBuffer[evictIndex];
                    SubtractFromAccumulator(evicted.AlignedFrame, evicted.CoverageMask, evicted.Weight);
                    _rollingBuffer.RemoveAt(evictIndex);
                    _evictionsSinceRecompute++;
                }
            }

            var newEntry = new BufferedFrameEntry
            {
                AlignedFrame = alignedFrame,
                CoverageMask = coverageMask,
                QualityScore = quality,
                Weight = weight,
                SequenceNumber = _sequenceCounter
            };

            _rollingBuffer.Add(newEntry);
            AddToAccumulator(alignedFrame, coverageMask, weight);

            if (_evictionsSinceRecompute >= 256)
            {
                RecomputeAccumulatorFromBuffer();
            }

            _framesAccepted++;
            _stackVersion++;
            _lastRejectReason = null;

            // Double Stack Reference : dès 12 trames puis toutes les 64 acceptations, utiliser le stack haute-SNR comme référence FFT
            if (!useSurfaceAlignment && (_framesAccepted == 12 || _framesAccepted % 64 == 0))
            {
                _planetReferenceFrame = BuildCurrentStackReferenceUnsafe();
            }

            return true;
        }
    }

    /// <summary>
    /// Ajuste à chaud la capacité du buffer glissant si l'utilisateur réduit RollingBufferSize.
    /// </summary>
    public void ResizeBufferCapacity(int newCapacity)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        lock (_sync)
        {
            PurgeExcessCapacity(Math.Clamp(newCapacity, 5, 1000));
        }
    }

    /// <summary>
    /// Retourne l'empilement linéaire 16-bit brut (sans accentuation ni étirement d'affichage),
    /// idéal pour la sauvegarde scientifique FITS/TIFF 16-bit.
    /// </summary>
    public AstroFrame? GetRawStackedFrame() => GetRawStackedSnapshot()?.Frame;

    /// <summary>
    /// Retourne atomiquement une copie du stack linéaire brut ainsi que sa version et le nombre de trames empilées.
    /// </summary>
    public unsafe (AstroFrame Frame, long StackVersion, int BufferedCount)? GetRawStackedSnapshot()
    {
        lock (_sync)
        {
            if (_rollingBuffer.Count == 0 || _width <= 0 || _height <= 0)
            {
                return null;
            }

            var rawStack = new AstroFrame(_width, _height, _channels, 16)
            {
                FrameIndex = _framesAccepted,
                TimestampUtc = DateTime.UtcNow,
                QualityScore = _bestQualityScore,
                DetectedCentroidX = _width / 2,
                DetectedCentroidY = _height / 2
            };

            int pixelCount = _width * _height;
            int ch = _channels;

            fixed (double* pAcc = _accumulator)
            fixed (double* pWt = _pixelWeightAccumulator)
            fixed (ushort* pDst = rawStack.Data)
            {
                if (ch == 1)
                {
                    for (int p = 0; p < pixelCount; p++)
                    {
                        double w = pWt[p];
                        if (w <= 1e-9) { pDst[p] = 0; continue; }
                        double val = pAcc[p] / w;
                        pDst[p] = (ushort)(val < 0 ? 0 : (val > 65535 ? 65535 : (int)(val + 0.5)));
                    }
                }
                else
                {
                    for (int p = 0; p < pixelCount; p++)
                    {
                        double w = pWt[p];
                        int idx = p * 3;
                        if (w <= 1e-9)
                        {
                            pDst[idx] = 0;
                            pDst[idx + 1] = 0;
                            pDst[idx + 2] = 0;
                            continue;
                        }
                        double invW = 1.0 / w;
                        for (int c = 0; c < 3; c++)
                        {
                            double val = pAcc[idx + c] * invW;
                            pDst[idx + c] = (ushort)(val < 0 ? 0 : (val > 65535 ? 65535 : (int)(val + 0.5)));
                        }
                    }
                }
            }

            return (rawStack, _stackVersion, _rollingBuffer.Count);
        }
    }

    /// <summary>
    /// Génère la trame d'affichage temps réel en appliquant de façon non-destructive :
    /// 1) L'ADC numérique (auto ou manuel)
    /// 2) La balance des blancs (auto / manuelle)
    /// 3) Les ondelettes À Trous en direct (Live Sharpening)
    /// 4) Les améliorations non-destructives (Bilatéral, Déconvolution, H-Alpha)
    /// 5) L'étirement d'histogramme / Gamma d'affichage
    /// 6) L'histogramme d'affichage puis le surlignage des pixels surexposés.
    /// </summary>
    public AstroFrame? GetDisplayFrame(LiveStackingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        var snap = GetRawStackedSnapshot();
        if (snap is null) return null;
        return RenderDisplayFrame(snap.Value.Frame, snap.Value.StackVersion, options);
    }

    public AstroFrame RenderDisplayFrame(AstroFrame rawStack, long stackVersion, LiveStackingOptions options)
    {
        ArgumentNullException.ThrowIfNull(rawStack);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        return RenderDisplayFrameCore(rawStack, stackVersion, options, updateDisplayHistogram: true);
    }

    private AstroFrame RenderDisplayFrameCore(
        AstroFrame rawStack,
        long stackVersion,
        LiveStackingOptions options,
        bool updateDisplayHistogram)
    {
        AstroFrame frame = rawStack;
        long adcSignature = 0;

        // 1. Correction de dispersion atmosphérique (ADC numérique)
        if (options.EnableDigitalAdc && frame.Channels == 3)
        {
            if (options.AutoDigitalAdc)
            {
                frame = AtmosphericDispersionCorrector.AlignChannels(frame);
                adcSignature = 1;
            }
            else if (options.ManualAdcShiftRx != 0 || options.ManualAdcShiftRy != 0 ||
                     options.ManualAdcShiftBx != 0 || options.ManualAdcShiftBy != 0)
            {
                frame = AtmosphericDispersionCorrector.ApplyChannelShifts(
                    frame,
                    options.ManualAdcShiftRx,
                    options.ManualAdcShiftRy,
                    options.ManualAdcShiftBx,
                    options.ManualAdcShiftBy);
                adcSignature = ((long)(options.ManualAdcShiftRx & 0xFF) << 24)
                             | ((long)(options.ManualAdcShiftRy & 0xFF) << 16)
                             | ((long)(options.ManualAdcShiftBx & 0xFF) << 8)
                             | (uint)(options.ManualAdcShiftBy & 0xFF)
                             | 0x100000000L;
            }
        }

        // 2. Balance des blancs (Auto WB + gains manuels RVB)
        double gR, gG, gB;
        (frame, gR, gG, gB) = ApplyDisplayWhiteBalance(frame, options);
        long preWaveletSignature = HashCode.Combine(
            adcSignature,
            (int)Math.Round(gR * 1000.0),
            (int)Math.Round(gG * 1000.0),
            (int)Math.Round(gB * 1000.0));

        // 3. Ondelettes À Trous planétaires en direct (non-destructives, avec cache pyramide sur StackVersion + pré-ondelettes)
        if (options.EnableLiveSharpening && options.Wavelets.Enabled && !options.Wavelets.BypassForCompare)
        {
            frame = _waveletEngine.Process(frame, stackVersion, preWaveletSignature, options.Wavelets);
        }

        // 4. Améliorations visuelles non destructives (Déconvolution, Filtre Bilatéral, Colorisation H-Alpha)
        frame = _enhancementProcessor.ApplyDisplayEnhancements(frame, options.Enhancements);

        // 5. Étirement d'affichage (Black Point, White Point, Gamma)
        if (options.DisplayBlackPoint8Bit > 0 || options.DisplayWhitePoint8Bit < 255 || Math.Abs(options.DisplayGamma - 1.0) > 0.01)
        {
            frame = ApplyDisplayTransferFunction(
                frame,
                options.DisplayBlackPoint8Bit,
                options.DisplayWhitePoint8Bit,
                options.DisplayGamma);
        }

        // 6. Histogramme d'affichage (calculé strictement AVANT le surlignage rouge des pixels saturés)
        if (updateDisplayHistogram)
        {
            bool livePriority = Volatile.Read(ref _isStackingPausedVolatile) ||
                                _calibrationProcessor.ActiveCaptureMode != LiveCalibrationMode.None;
            lock (_histogramLock)
            {
                LiveHistogramData.Compute(frame, _displayHistogramScratch, options.OverExposedThreshold8Bit);
                _hasDisplayHistogram = true;
                if (!livePriority)
                {
                    _preferLiveHistogram = false;
                }
            }
        }

        // 7. Display FX non destructifs (Canaux, Négatif, Flip, Rotation, Image Fantôme)
        AstroFrame? ghostCopy = null;
        if (options.DisplayFx.EnableGhostOverlay && options.DisplayFx.GhostOpacityPercent > 0)
        {
            lock (_sync)
            {
                ghostCopy = _ghostReferenceFrame;
            }
        }
        frame = LiveDisplayFxProcessor.ApplyDisplayFx(frame, options.DisplayFx, ghostCopy);

        // 8. Surlignage des pixels surexposés (strictement en DERNIER)
        if (options.HighlightOverExposed)
        {
            frame = LiveAnalysisService.ApplyOverExposedHighlight(frame, options.OverExposedThreshold8Bit);
        }

        return frame;
    }

    /// <summary>
    /// Rendu brut sans ondelettes ni améliorations (ADC + Balance des blancs + étirement/gamma + surexposition)
    /// pour la comparaison Split-Screen ou les modes RawLive / RawStack.
    /// </summary>
    public AstroFrame RenderRawDisplayFrame(AstroFrame rawOrLive, LiveStackingOptions options, bool updateDisplayHistogram = false)
    {
        ArgumentNullException.ThrowIfNull(rawOrLive);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        return RenderRawDisplayFrameCore(rawOrLive, options, updateDisplayHistogram);
    }

    private AstroFrame RenderRawDisplayFrameCore(
        AstroFrame rawOrLive,
        LiveStackingOptions options,
        bool updateDisplayHistogram)
    {
        AstroFrame frame = rawOrLive;

        // 1. ADC numérique
        if (options.EnableDigitalAdc && frame.Channels == 3)
        {
            if (options.AutoDigitalAdc)
            {
                frame = AtmosphericDispersionCorrector.AlignChannels(frame);
            }
            else if (options.ManualAdcShiftRx != 0 || options.ManualAdcShiftRy != 0 ||
                     options.ManualAdcShiftBx != 0 || options.ManualAdcShiftBy != 0)
            {
                frame = AtmosphericDispersionCorrector.ApplyChannelShifts(
                    frame,
                    options.ManualAdcShiftRx,
                    options.ManualAdcShiftRy,
                    options.ManualAdcShiftBx,
                    options.ManualAdcShiftBy);
            }
        }

        // 2. Balance des blancs
        (frame, _, _, _) = ApplyDisplayWhiteBalance(frame, options);

        // 3. Étirement d'affichage
        if (options.DisplayBlackPoint8Bit > 0 || options.DisplayWhitePoint8Bit < 255 || Math.Abs(options.DisplayGamma - 1.0) > 0.01)
        {
            frame = ApplyDisplayTransferFunction(
                frame,
                options.DisplayBlackPoint8Bit,
                options.DisplayWhitePoint8Bit,
                options.DisplayGamma);
        }

        // 4. Histogramme d'affichage (avant surlignage rouge)
        lock (_histogramLock)
        {
            if (updateDisplayHistogram || !_hasDisplayHistogram)
            {
                LiveHistogramData.Compute(frame, _displayHistogramScratch, options.OverExposedThreshold8Bit);
                _hasDisplayHistogram = true;
                if (updateDisplayHistogram)
                {
                    _preferLiveHistogram = false;
                }
            }
        }

        // 5. Display FX non destructifs (Canaux, Négatif, Flip, Rotation, Image Fantôme)
        AstroFrame? ghostCopy = null;
        if (options.DisplayFx.EnableGhostOverlay && options.DisplayFx.GhostOpacityPercent > 0)
        {
            lock (_sync)
            {
                ghostCopy = _ghostReferenceFrame;
            }
        }
        frame = LiveDisplayFxProcessor.ApplyDisplayFx(frame, options.DisplayFx, ghostCopy);

        // 6. Surlignage des pixels surexposés (strictement en DERNIER)
        if (options.HighlightOverExposed)
        {
            frame = LiveAnalysisService.ApplyOverExposedHighlight(frame, options.OverExposedThreshold8Bit);
        }

        return frame;
    }

    private static (AstroFrame Frame, double GainR, double GainG, double GainB) ApplyDisplayWhiteBalance(
        AstroFrame frame,
        LiveStackingOptions options)
    {
        double gR = double.IsFinite(options.WhiteBalanceGainR) ? options.WhiteBalanceGainR : 1.0;
        double gG = double.IsFinite(options.WhiteBalanceGainG) ? options.WhiteBalanceGainG : 1.0;
        double gB = double.IsFinite(options.WhiteBalanceGainB) ? options.WhiteBalanceGainB : 1.0;

        if (frame.Channels != 3)
        {
            return (frame, gR, gG, gB);
        }

        if (options.AutoWhiteBalanceMode != AutoWhiteBalanceMode.None)
        {
            var awb = LiveAnalysisService.ComputeAutoWhiteBalance(frame, options.AutoWhiteBalanceMode);
            gR *= awb.GainR;
            gG *= awb.GainG;
            gB *= awb.GainB;
        }

        frame = LiveAnalysisService.ApplyWhiteBalanceGains(frame, gR, gG, gB);
        return (frame, gR, gG, gB);
    }

    private AstroFrame CopyToCalibrationScratch(AstroFrame src)
    {
        int len = src.Width * src.Height * src.Channels;
        if (len <= 0 || src.Data.Length < len)
        {
            return src;
        }

        if (_calibrationScratchFrame is null || _calibrationScratchFrame.Data.Length != len)
        {
            _calibrationScratchFrame = new AstroFrame(src.Width, src.Height, src.Channels, src.OriginalBitDepth);
        }
        else
        {
            _calibrationScratchFrame.Width = src.Width;
            _calibrationScratchFrame.Height = src.Height;
            _calibrationScratchFrame.Channels = src.Channels;
            _calibrationScratchFrame.OriginalBitDepth = src.OriginalBitDepth;
        }

        _calibrationScratchFrame.FrameIndex = src.FrameIndex;
        _calibrationScratchFrame.IsBayerRaw = src.IsBayerRaw;
        _calibrationScratchFrame.BayerPattern = src.BayerPattern;
        _calibrationScratchFrame.TimestampUtc = src.TimestampUtc;
        _calibrationScratchFrame.QualityScore = src.QualityScore;
        _calibrationScratchFrame.DetectedCentroidX = src.DetectedCentroidX;
        _calibrationScratchFrame.DetectedCentroidY = src.DetectedCentroidY;

        Array.Copy(src.Data, _calibrationScratchFrame.Data, len);
        return _calibrationScratchFrame;
    }

    private static LiveSeeingSettings BuildSeeingSettings(LiveStackingOptions options) => new()
    {
        Enabled = options.SeeingMonitorEnabled,
        AutoThreshold = options.SeeingAutoThreshold,
        ManualThreshold = options.SeeingManualThreshold,
        PercentThreshold = options.SeeingPercentThreshold
    };

    private static unsafe AstroFrame CollapseMonoToSingleChannel(AstroFrame rgbMono)
    {
        int w = rgbMono.Width;
        int h = rgbMono.Height;
        var mono = new AstroFrame(w, h, 1, rgbMono.OriginalBitDepth)
        {
            FrameIndex = rgbMono.FrameIndex,
            TimestampUtc = rgbMono.TimestampUtc,
            IsBayerRaw = rgbMono.IsBayerRaw,
            BayerPattern = rgbMono.BayerPattern
        };
        int pixelCount = w * h;
        fixed (ushort* pSrc = rgbMono.Data)
        fixed (ushort* pDst = mono.Data)
        {
            for (int i = 0; i < pixelCount; i++) pDst[i] = pSrc[i * 3];
        }
        return mono;
    }

    private unsafe AstroFrame BuildCurrentStackReferenceUnsafe()
    {
        var refFrame = new AstroFrame(_width, _height, _channels, 16);
        int pixelCount = _width * _height;
        int ch = _channels;
        fixed (double* pAcc = _accumulator)
        fixed (double* pWt = _pixelWeightAccumulator)
        fixed (ushort* pDst = refFrame.Data)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                double w = pWt[p];
                if (w <= 1e-9) continue;
                double invW = 1.0 / w;
                int baseIdx = p * ch;
                for (int c = 0; c < ch; c++)
                {
                    int val = (int)(pAcc[baseIdx + c] * invW + 0.5);
                    pDst[baseIdx + c] = (ushort)(val < 0 ? 0 : (val > 65535 ? 65535 : val));
                }
            }
        }
        return refFrame;
    }

    private unsafe double ComputePlanetRoiQualityScore(
        AstroFrame frame,
        double cx,
        double cy,
        int detectedPixels,
        QualityAlgorithm algo,
        int noiseRobust)
    {
        if (cx < 0 || cy < 0 || detectedPixels <= 0)
        {
            return StabilisationAndQualityEngine.ComputeQualityScore(frame, algo, noiseRobust: noiseRobust);
        }

        if (_lockedRoiSide <= 0)
        {
            int estRadius = Math.Max(24, (int)Math.Ceiling(Math.Sqrt(detectedPixels / Math.PI)) + 20);
            _lockedRoiSide = Math.Clamp(estRadius * 2, 64, Math.Min(frame.Width, frame.Height));
        }

        int side = Math.Min(_lockedRoiSide, Math.Min(frame.Width, frame.Height));
        int x0 = Math.Clamp((int)Math.Round(cx) - side / 2, 0, Math.Max(0, frame.Width - side));
        int y0 = Math.Clamp((int)Math.Round(cy) - side / 2, 0, Math.Max(0, frame.Height - side));

        // Scoring par gradient filtré du bruit de ciel (uniquement les pixels au-dessus du plancher de bruit)
        int sky8 = StabilisationAndQualityEngine.EstimateSkyBackgroundLevel8Bit(frame);
        int noiseFloor16 = Math.Clamp((sky8 + 4) * 257, 512, 16000);
        int w = frame.Width;
        int ch = frame.Channels;

        double gradSum = 0;
        int activeCount = 0;

        fixed (ushort* pData = frame.Data)
        {
            for (int y = y0 + 1; y < y0 + side - 1; y++)
            {
                int row = y * w;
                for (int x = x0 + 1; x < x0 + side - 1; x++)
                {
                    int lumC, lumR, lumD;
                    if (ch == 1)
                    {
                        lumC = pData[row + x];
                        if (lumC < noiseFloor16) continue;
                        lumR = pData[row + x + 1];
                        lumD = pData[(y + 1) * w + x];
                    }
                    else
                    {
                        int iC = (row + x) * 3;
                        lumC = (pData[iC] + pData[iC + 1] * 2 + pData[iC + 2]) >> 2;
                        if (lumC < noiseFloor16) continue;
                        int iR = iC + 3;
                        int iD = ((y + 1) * w + x) * 3;
                        lumR = (pData[iR] + pData[iR + 1] * 2 + pData[iR + 2]) >> 2;
                        lumD = (pData[iD] + pData[iD + 1] * 2 + pData[iD + 2]) >> 2;
                    }

                    double gx = (lumR - lumC) * (1.0 / 257.0);
                    double gy = (lumD - lumC) * (1.0 / 257.0);
                    gradSum += gx * gx + gy * gy;
                    activeCount++;
                }
            }
        }

        if (activeCount < 16)
        {
            return StabilisationAndQualityEngine.ComputeQualityScore(frame, algo, noiseRobust: noiseRobust);
        }

        return Math.Sqrt(gradSum / activeCount) * 10.0;
    }

    private static unsafe AstroFrame CropRoi(AstroFrame src, int x0, int y0, int rw, int rh)
    {
        int ch = src.Channels;
        int sw = src.Width;
        var dst = new AstroFrame(rw, rh, ch, src.OriginalBitDepth);
        fixed (ushort* pSrc = src.Data)
        fixed (ushort* pDst = dst.Data)
        {
            for (int y = 0; y < rh; y++)
            {
                Buffer.MemoryCopy(
                    pSrc + ((y0 + y) * sw + x0) * ch,
                    pDst + y * rw * ch,
                    (long)rw * ch * sizeof(ushort),
                    (long)rw * ch * sizeof(ushort));
            }
        }
        return dst;
    }

    private unsafe byte[] ApplySigmaClippingMask(AstroFrame candidate, byte[]? existingMask, double sigmaThreshold)
    {
        int pixelCount = _width * _height;
        int ch = _channels;
        byte[] mask = existingMask ?? new byte[pixelCount];
        if (existingMask is null) Array.Fill(mask, (byte)1);

        int n = Math.Min(_rollingBuffer.Count, 12);
        double threshFactor = Math.Clamp(sigmaThreshold, 1.5, 8.0);
        const double minSigma = 600.0; // Plancher anti-faux-rejet sur zones uniformes (~1% 16-bit)

        fixed (double* pAcc = _accumulator)
        fixed (double* pWt = _pixelWeightAccumulator)
        fixed (ushort* pCand = candidate.Data)
        fixed (byte* pMask = mask)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                if (pMask[p] == 0) continue;
                double w = pWt[p];
                if (w <= 1e-9) continue;

                // Calculer moyenne courante et écart-type local sur les n dernières trames du buffer
                int start = _rollingBuffer.Count - n;
                if (ch == 1)
                {
                    double mean = pAcc[p] / w;
                    double varSum = 0;
                    for (int k = start; k < _rollingBuffer.Count; k++)
                    {
                        double d = _rollingBuffer[k].AlignedFrame.Data[p] - mean;
                        varSum += d * d;
                    }
                    double sigma = Math.Max(minSigma, Math.Sqrt(varSum / n));
                    if (Math.Abs(pCand[p] - mean) > threshFactor * sigma)
                    {
                        pMask[p] = 0;
                    }
                }
                else
                {
                    int idx = p * 3;
                    double meanL = (pAcc[idx] + pAcc[idx + 1] + pAcc[idx + 2]) / (3.0 * w);
                    double candL = (pCand[idx] + pCand[idx + 1] + pCand[idx + 2]) / 3.0;
                    double varSum = 0;
                    for (int k = start; k < _rollingBuffer.Count; k++)
                    {
                        var dArr = _rollingBuffer[k].AlignedFrame.Data;
                        double l = (dArr[idx] + dArr[idx + 1] + dArr[idx + 2]) / 3.0;
                        double d = l - meanL;
                        varSum += d * d;
                    }
                    double sigma = Math.Max(minSigma, Math.Sqrt(varSum / n));
                    if (Math.Abs(candL - meanL) > threshFactor * sigma)
                    {
                        pMask[p] = 0;
                    }
                }
            }
        }

        return mask;
    }

    public void Dispose()
    {
        lock (_processLock)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _calibrationScratchFrame = null;
            }

            _waveletEngine.Dispose();
            _calibrationProcessor.Dispose();
            _enhancementProcessor.Dispose();
        }
    }

    /// <summary>
    /// Construit un instantané immuable de la télémétrie courante.
    /// </summary>
    public LiveStackingTelemetry GetTelemetry(
        double captureFps,
        double stackingFps,
        double sensorTempC,
        bool isRecordingSer,
        int recordedSerFrames,
        int maxBufferCapacity,
        int droppedFrames = 0,
        LocalVideoPlaybackState? localVideoState = null,
        bool? isStackingPaused = null,
        bool isSerPausedBySeeing = false,
        int serSequenceIndex = 0,
        int serSequenceTotal = 0,
        long serFramesRecorded = 0,
        double serElapsedSeconds = 0.0,
        CameraThermalState? thermalState = null,
        bool isReconnectingCamera = false,
        int reconnectAttempt = 0)
    {
        LiveHistogramData? histogram = GetLatestHistogramSnapshot();
        LiveCalibrationMode calibrationMode = _calibrationProcessor.ActiveCaptureMode;
        int calibrationCaptured = _calibrationProcessor.CapturedCalibrationCount;
        int calibrationTarget = _calibrationProcessor.TargetCalibrationCount;
        bool hasMasterDark = _calibrationProcessor.MasterDark is not null;
        bool hasMasterFlat = _calibrationProcessor.MasterFlat is not null;
        bool isCapturingCalibration = calibrationMode != LiveCalibrationMode.None;

        LiveDriftSnapshot driftSnap = _driftTracker.GetSnapshot();

        lock (_sync)
        {
            return new LiveStackingTelemetry(
                CaptureFps: captureFps,
                StackingFps: stackingFps,
                TotalFramesReceived: _totalFramesReceived,
                FramesAccepted: _framesAccepted,
                FramesRejectedQuality: _framesRejectedQuality,
                FramesRejectedDriftOrCloud: _framesRejectedDriftOrCloud,
                CurrentBufferCount: _rollingBuffer.Count,
                MaxBufferCapacity: maxBufferCapacity,
                CurrentQualityScore: _currentQualityScore,
                BestQualityScore: _bestQualityScore,
                ThresholdQualityScore: _thresholdQualityScore,
                CurrentShiftX: _currentShiftX,
                CurrentShiftY: _currentShiftY,
                SensorTemperatureC: sensorTempC,
                IsRecordingSer: isRecordingSer,
                RecordedSerFrames: recordedSerFrames,
                ActiveAlignmentMode: _activeAlignmentMode,
                LastRejectReason: _lastRejectReason,
                DroppedFrames: droppedFrames,
                LocalVideoState: localVideoState,
                Histogram: histogram,
                FocusSnapshot: _latestFocusSnapshot,
                SeeingSnapshot: _latestSeeingSnapshot,
                AdcMeasurement: _latestAdcMeasurement,
                IsStackingPaused: isStackingPaused ?? _isStackingPaused,
                IsCapturingCalibration: isCapturingCalibration,
                CalibrationCaptureMode: calibrationMode,
                CalibrationCapturedFrames: calibrationCaptured,
                CalibrationTargetFrames: calibrationTarget,
                HasMasterDark: hasMasterDark,
                HasMasterFlat: hasMasterFlat,
                IsSerPausedBySeeing: isSerPausedBySeeing,
                SerSequenceIndex: serSequenceIndex,
                SerSequenceTotal: serSequenceTotal,
                SerFramesRecorded: serFramesRecorded,
                SerElapsedSeconds: serElapsedSeconds,
                DriftSnapshot: driftSnap,
                CollimationMeasurement: _latestCollimationMeasurement,
                ActiveRoiX: _activeRoiX,
                ActiveRoiY: _activeRoiY,
                ActiveRoiWidth: _activeRoiWidth,
                ActiveRoiHeight: _activeRoiHeight,
                HasGhostFrame: _ghostReferenceFrame is not null,
                ThermalState: thermalState,
                IsReconnectingCamera: isReconnectingCamera,
                ReconnectAttempt: reconnectAttempt);
        }
    }

    private void InitializeDimensions(int width, int height, int channels, int bitDepth)
    {
        _width = width;
        _height = height;
        _channels = channels;
        _accumulator = new double[width * height * channels];
        _pixelWeightAccumulator = new double[width * height];
        _evictionsSinceRecompute = 0;
        _stackVersion++;
        _rollingBuffer.Clear();
        _referenceFrame = null;
        _planetReferenceFrame = null;
        _latestAlignedLiveFrame = null;
        _lastValidCenterX = -1;
        _lastValidCenterY = -1;
        _lockedRoiSide = 0;
    }

    private void PurgeExcessCapacity(int maxCap)
    {
        bool purged = false;
        while (_rollingBuffer.Count > maxCap)
        {
            // Retirer la trame avec le score le plus bas
            int worstIdx = 0;
            double minScore = _rollingBuffer[0].QualityScore;
            for (int i = 1; i < _rollingBuffer.Count; i++)
            {
                if (_rollingBuffer[i].QualityScore < minScore)
                {
                    minScore = _rollingBuffer[i].QualityScore;
                    worstIdx = i;
                }
            }

            var evicted = _rollingBuffer[worstIdx];
            SubtractFromAccumulator(evicted.AlignedFrame, evicted.CoverageMask, evicted.Weight);
            _rollingBuffer.RemoveAt(worstIdx);
            _evictionsSinceRecompute++;
            purged = true;
        }

        if (purged)
        {
            RecomputeAccumulatorFromBuffer();
            _stackVersion++;
        }
    }

    private void RecomputeAccumulatorFromBuffer()
    {
        Array.Clear(_accumulator, 0, _accumulator.Length);
        Array.Clear(_pixelWeightAccumulator, 0, _pixelWeightAccumulator.Length);
        foreach (var entry in _rollingBuffer)
        {
            AddToAccumulator(entry.AlignedFrame, entry.CoverageMask, entry.Weight);
        }
        _evictionsSinceRecompute = 0;
    }

    private unsafe void AddToAccumulator(AstroFrame frame, byte[]? coverageMask, double weight)
    {
        int pixelCount = Math.Min(_pixelWeightAccumulator.Length, frame.Width * frame.Height);
        int ch = frame.Channels;
        fixed (double* pAcc = _accumulator)
        fixed (double* pWt = _pixelWeightAccumulator)
        fixed (ushort* pSrc = frame.Data)
        {
            if (coverageMask is null)
            {
                for (int p = 0; p < pixelCount; p++) pWt[p] += weight;
                int len = pixelCount * ch;
                for (int i = 0; i < len; i++) pAcc[i] += pSrc[i] * weight;
            }
            else
            {
                fixed (byte* pMask = coverageMask)
                {
                    if (ch == 1)
                    {
                        for (int p = 0; p < pixelCount; p++)
                        {
                            if (pMask[p] == 0) continue;
                            pWt[p] += weight;
                            pAcc[p] += pSrc[p] * weight;
                        }
                    }
                    else
                    {
                        for (int p = 0; p < pixelCount; p++)
                        {
                            if (pMask[p] == 0) continue;
                            pWt[p] += weight;
                            int idx = p * 3;
                            pAcc[idx] += pSrc[idx] * weight;
                            pAcc[idx + 1] += pSrc[idx + 1] * weight;
                            pAcc[idx + 2] += pSrc[idx + 2] * weight;
                        }
                    }
                }
            }
        }
    }

    private unsafe void SubtractFromAccumulator(AstroFrame frame, byte[]? coverageMask, double weight)
    {
        int pixelCount = Math.Min(_pixelWeightAccumulator.Length, frame.Width * frame.Height);
        int ch = frame.Channels;
        fixed (double* pAcc = _accumulator)
        fixed (double* pWt = _pixelWeightAccumulator)
        fixed (ushort* pSrc = frame.Data)
        {
            if (coverageMask is null)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    double nw = pWt[p] - weight;
                    pWt[p] = nw > 0 ? nw : 0;
                }
                int len = pixelCount * ch;
                for (int i = 0; i < len; i++)
                {
                    double v = pAcc[i] - pSrc[i] * weight;
                    pAcc[i] = v > 0 ? v : 0;
                }
            }
            else
            {
                fixed (byte* pMask = coverageMask)
                {
                    if (ch == 1)
                    {
                        for (int p = 0; p < pixelCount; p++)
                        {
                            if (pMask[p] == 0) continue;
                            double nw = pWt[p] - weight;
                            pWt[p] = nw > 0 ? nw : 0;
                            double v = pAcc[p] - pSrc[p] * weight;
                            pAcc[p] = v > 0 ? v : 0;
                        }
                    }
                    else
                    {
                        for (int p = 0; p < pixelCount; p++)
                        {
                            if (pMask[p] == 0) continue;
                            double nw = pWt[p] - weight;
                            pWt[p] = nw > 0 ? nw : 0;
                            int idx = p * 3;
                            for (int c = 0; c < 3; c++)
                            {
                                double v = pAcc[idx + c] - pSrc[idx + c] * weight;
                                pAcc[idx + c] = v > 0 ? v : 0;
                            }
                        }
                    }
                }
            }
        }
    }

    private double ComputeDynamicQualityThreshold(LiveStackingOptions options)
    {
        if (!options.EnableQualityGate || _recentScoresWindow.Count < 4)
        {
            return 0.0;
        }

        double keepRatio = Math.Clamp(options.KeepBestPercent, 5.0, 100.0) / 100.0;
        if (keepRatio >= 0.999)
        {
            return 0.0;
        }

        int n = Math.Min(_recentScoresWindow.Count, _scoreScratch.Length);
        int idx = 0;
        foreach (double s in _recentScoresWindow)
        {
            if (idx >= n) break;
            _scoreScratch[idx++] = s;
        }
        Array.Sort(_scoreScratch, 0, n);

        // Indice du fractile (1 - keepRatio)
        int cutoffIndex = (int)Math.Floor((1.0 - keepRatio) * (n - 1));
        cutoffIndex = Math.Clamp(cutoffIndex, 0, n - 1);
        return _scoreScratch[cutoffIndex];
    }

    private static unsafe double ComputeMeanLuminance8Bit(AstroFrame frame)
    {
        int pixelCount = frame.Width * frame.Height;
        int ch = frame.Channels;
        if (pixelCount <= 0 || frame.Data.Length == 0) return 0;

        long sum = 0;
        int pixelStep = Math.Max(1, pixelCount / 4096);
        int count = 0;

        fixed (ushort* pData = frame.Data)
        {
            if (ch == 1)
            {
                for (int p = 0; p < pixelCount; p += pixelStep)
                {
                    sum += pData[p] >> 8;
                    count++;
                }
            }
            else
            {
                for (int p = 0; p < pixelCount; p += pixelStep)
                {
                    int idx = p * 3;
                    int lum = (pData[idx] + pData[idx + 1] * 2 + pData[idx + 2]) >> 10;
                    sum += lum;
                    count++;
                }
            }
        }

        return count > 0 ? (double)sum / count : 0;
    }

    private static unsafe (double Cx, double Cy) ComputeSubPixelCentroid(
        AstroFrame frame,
        int approxX,
        int approxY,
        int threshold8Bit,
        int searchRadius)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        ushort thresh16 = (ushort)(Math.Clamp(threshold8Bit, 4, 240) * 257);

        int yStart = Math.Max(0, approxY - searchRadius);
        int yEnd = Math.Min(h, approxY + searchRadius + 1);
        int xStart = Math.Max(0, approxX - searchRadius);
        int xEnd = Math.Min(w, approxX + searchRadius + 1);

        double sumW = 0;
        double sumX = 0;
        double sumY = 0;

        fixed (ushort* pData = frame.Data)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                int rowOffset = y * w;
                for (int x = xStart; x < xEnd; x++)
                {
                    int lum;
                    if (ch == 1)
                    {
                        lum = pData[rowOffset + x];
                    }
                    else
                    {
                        int idx = (rowOffset + x) * 3;
                        lum = (pData[idx] + pData[idx + 1] * 2 + pData[idx + 2]) >> 2;
                    }

                    if (lum > thresh16)
                    {
                        double wt = lum - thresh16;
                        sumW += wt;
                        sumX += x * wt;
                        sumY += y * wt;
                    }
                }
            }
        }

        if (sumW <= 1.0)
        {
            return (approxX, approxY);
        }

        return (sumX / sumW, sumY / sumW);
    }

    private SurfaceCorrelationResult ComputeSurfaceShift(AstroFrame current, AstroFrame reference)
    {
        if (_surfaceCorrelator is not null)
        {
            return _surfaceCorrelator.ComputeShift(current, reference);
        }

        // Fallback pur Domaine par corrélation SAD sur boîte d'ancrage centrale (AFB)
        int boxSize = Math.Min(64, Math.Min(current.Width, current.Height) / 2);
        if (boxSize < 16) return new SurfaceCorrelationResult(false, 0, 0, 0);

        int refX = (reference.Width - boxSize) / 2;
        int refY = (reference.Height - boxSize) / 2;
        var (found, bestX, bestY) = StabilisationAndQualityEngine.MatchAnchorFeatureBox(
            reference, refX, refY, boxSize, boxSize, current, searchRadius: 24);

        return found
            ? new SurfaceCorrelationResult(true, refX - bestX, refY - bestY, 1.0)
            : new SurfaceCorrelationResult(false, 0, 0, 0);
    }

    /// <summary>
    /// Translation sub-pixel par interpolation bicubique Catmull-Rom 4x4 (préserve la résolution haute fréquence).
    /// </summary>
    public static AstroFrame ShiftFrameBicubic(AstroFrame src, double shiftX, double shiftY)
        => ShiftFrameBicubicWithMask(src, shiftX, shiftY).Frame;

    private static unsafe (AstroFrame Frame, byte[] CoverageMask) ShiftFrameBicubicWithMask(AstroFrame src, double shiftX, double shiftY)
    {
        int w = src.Width;
        int h = src.Height;
        int ch = src.Channels;

        var dst = new AstroFrame(w, h, ch, src.OriginalBitDepth)
        {
            FrameIndex = src.FrameIndex,
            TimestampUtc = src.TimestampUtc,
            QualityScore = src.QualityScore,
            IsBayerRaw = src.IsBayerRaw,
            BayerPattern = src.BayerPattern
        };
        var mask = new byte[w * h];

        fixed (ushort* pSrc = src.Data)
        fixed (ushort* pDst = dst.Data)
        fixed (byte* pMask = mask)
        {
            double* wy = stackalloc double[4];
            double* wx = stackalloc double[4];

            for (int y = 0; y < h; y++)
            {
                double srcY = y - shiftY;
                int iy = (int)Math.Floor(srcY);
                if (iy < 0 || iy >= h) continue;

                double fy = srcY - iy;
                CatmullRomWeights(fy, wy);

                int sy0 = Math.Clamp(iy - 1, 0, h - 1);
                int sy1 = iy;
                int sy2 = Math.Clamp(iy + 1, 0, h - 1);
                int sy3 = Math.Clamp(iy + 2, 0, h - 1);

                int dstRow = y * w * ch;
                int maskRow = y * w;
                int row0 = sy0 * w * ch;
                int row1 = sy1 * w * ch;
                int row2 = sy2 * w * ch;
                int row3 = sy3 * w * ch;

                for (int x = 0; x < w; x++)
                {
                    double srcX = x - shiftX;
                    int ix = (int)Math.Floor(srcX);
                    if (ix < 0 || ix >= w) continue;

                    pMask[maskRow + x] = 1;
                    double fx = srcX - ix;
                    CatmullRomWeights(fx, wx);

                    int sx0 = Math.Clamp(ix - 1, 0, w - 1) * ch;
                    int sx1 = ix * ch;
                    int sx2 = Math.Clamp(ix + 1, 0, w - 1) * ch;
                    int sx3 = Math.Clamp(ix + 2, 0, w - 1) * ch;

                    int dIdx = dstRow + x * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        double r0 = pSrc[row0 + sx0 + c] * wx[0] + pSrc[row0 + sx1 + c] * wx[1] + pSrc[row0 + sx2 + c] * wx[2] + pSrc[row0 + sx3 + c] * wx[3];
                        double r1 = pSrc[row1 + sx0 + c] * wx[0] + pSrc[row1 + sx1 + c] * wx[1] + pSrc[row1 + sx2 + c] * wx[2] + pSrc[row1 + sx3 + c] * wx[3];
                        double r2 = pSrc[row2 + sx0 + c] * wx[0] + pSrc[row2 + sx1 + c] * wx[1] + pSrc[row2 + sx2 + c] * wx[2] + pSrc[row2 + sx3 + c] * wx[3];
                        double r3 = pSrc[row3 + sx0 + c] * wx[0] + pSrc[row3 + sx1 + c] * wx[1] + pSrc[row3 + sx2 + c] * wx[2] + pSrc[row3 + sx3 + c] * wx[3];
                        int v = (int)(r0 * wy[0] + r1 * wy[1] + r2 * wy[2] + r3 * wy[3] + 0.5);
                        pDst[dIdx + c] = (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : v));
                    }
                }
            }
        }

        return (dst, mask);
    }

    private static unsafe void CatmullRomWeights(double t, double* w)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        w[0] = -0.5 * t + t2 - 0.5 * t3;
        w[1] = 1.0 - 2.5 * t2 + 1.5 * t3;
        w[2] = 0.5 * t + 2.0 * t2 - 1.5 * t3;
        w[3] = -0.5 * t2 + 0.5 * t3;
    }

    /// <summary>
    /// Translation sub-pixel par interpolation bilinéaire haute vitesse.
    /// shiftX > 0 déplace l'image vers la droite ; shiftY > 0 déplace l'image vers le bas.
    /// </summary>
    public static AstroFrame ShiftFrameBilinear(AstroFrame src, double shiftX, double shiftY)
        => ShiftFrameBilinearWithMask(src, shiftX, shiftY).Frame;

    private static unsafe (AstroFrame Frame, byte[] CoverageMask) ShiftFrameBilinearWithMask(AstroFrame src, double shiftX, double shiftY)
    {
        int w = src.Width;
        int h = src.Height;
        int ch = src.Channels;

        var dst = new AstroFrame(w, h, ch, src.OriginalBitDepth)
        {
            FrameIndex = src.FrameIndex,
            TimestampUtc = src.TimestampUtc,
            QualityScore = src.QualityScore,
            IsBayerRaw = src.IsBayerRaw,
            BayerPattern = src.BayerPattern
        };
        var mask = new byte[w * h];

        fixed (ushort* pSrc = src.Data)
        fixed (ushort* pDst = dst.Data)
        fixed (byte* pMask = mask)
        {
            for (int y = 0; y < h; y++)
            {
                double srcY = y - shiftY;
                int y0 = (int)Math.Floor(srcY);
                double fy = srcY - y0;
                int y1 = fy <= 1e-6 ? y0 : y0 + 1;
                if (y0 < 0 || y1 >= h) continue;

                int wy1 = (int)(fy * 256.0 + 0.5);
                int wy0 = 256 - wy1;

                int dstRow = y * w * ch;
                int maskRow = y * w;
                int srcRow0 = y0 * w * ch;
                int srcRow1 = y1 * w * ch;

                for (int x = 0; x < w; x++)
                {
                    double srcX = x - shiftX;
                    int x0 = (int)Math.Floor(srcX);
                    double fx = srcX - x0;
                    int x1 = fx <= 1e-6 ? x0 : x0 + 1;
                    if (x0 < 0 || x1 >= w) continue;

                    pMask[maskRow + x] = 1;

                    int wx1 = (int)(fx * 256.0 + 0.5);
                    int wx0 = 256 - wx1;

                    int w00 = wx0 * wy0;
                    int w10 = wx1 * wy0;
                    int w01 = wx0 * wy1;
                    int w11 = wx1 * wy1;

                    int i00 = srcRow0 + x0 * ch;
                    int i10 = srcRow0 + x1 * ch;
                    int i01 = srcRow1 + x0 * ch;
                    int i11 = srcRow1 + x1 * ch;
                    int dIdx = dstRow + x * ch;

                    if (ch == 1)
                    {
                        long sum = (long)pSrc[i00] * w00 +
                                   (long)pSrc[i10] * w10 +
                                   (long)pSrc[i01] * w01 +
                                   (long)pSrc[i11] * w11 + 32768L;
                        long v = sum >> 16;
                        pDst[dIdx] = (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : (ushort)v));
                    }
                    else
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            long sum = (long)pSrc[i00 + c] * w00 +
                                       (long)pSrc[i10 + c] * w10 +
                                       (long)pSrc[i01 + c] * w01 +
                                       (long)pSrc[i11 + c] * w11 + 32768L;
                            long v = sum >> 16;
                            pDst[dIdx + c] = (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : (ushort)v));
                        }
                    }
                }
            }
        }

        return (dst, mask);
    }

    private static unsafe void SubtractSkyBackgroundPedestal(AstroFrame frame)
    {
        int sky8 = StabilisationAndQualityEngine.EstimateSkyBackgroundLevel8Bit(frame);
        if (sky8 <= 2) return;

        ushort pedestal16 = (ushort)Math.Min(16384, (sky8 - 1) * 257);
        int len = frame.Data.Length;

        fixed (ushort* pData = frame.Data)
        {
            for (int i = 0; i < len; i++)
            {
                int v = pData[i] - pedestal16;
                pData[i] = (ushort)(v > 0 ? v : 0);
            }
        }
    }

    private static AstroFrame ApplyManualChannelShift(AstroFrame frame, int rx, int ry, int bx, int by)
    {
        var result = frame.Clone();
        int w = frame.Width;
        int h = frame.Height;
        ushort[] src = frame.Data;
        ushort[] dst = result.Data;

        ShiftSingleChannel(src, dst, w, h, 0, rx, ry);
        ShiftSingleChannel(src, dst, w, h, 2, bx, by);
        return result;
    }

    private static void ShiftSingleChannel(ushort[] src, ushort[] dst, int w, int h, int chIdx, int dx, int dy)
    {
        for (int y = 0; y < h; y++)
        {
            int sy = y - dy;
            int dstRow = y * w * 3;
            if (sy < 0 || sy >= h)
            {
                for (int x = 0; x < w; x++) dst[dstRow + x * 3 + chIdx] = 0;
                continue;
            }

            int srcRow = sy * w * 3;
            for (int x = 0; x < w; x++)
            {
                int sx = x - dx;
                dst[dstRow + x * 3 + chIdx] = (sx >= 0 && sx < w) ? src[srcRow + sx * 3 + chIdx] : (ushort)0;
            }
        }
    }

    /// <summary>
    /// Masque flou séparable (Unsharp Mask) haute vitesse pour le réhaussement fin en direct.
    /// </summary>
    public static unsafe AstroFrame ApplyFastUnsharpMask(AstroFrame frame, double radius, double amount)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        if (w < 8 || h < 8 || amount <= 0.01) return frame;

        int r = Math.Clamp((int)Math.Round(radius), 1, 4);
        var dst = frame.Clone();
        var temp = new ushort[frame.Data.Length];

        fixed (ushort* pSrc = frame.Data)
        fixed (ushort* pTmp = temp)
        fixed (ushort* pDst = dst.Data)
        {
            int diam = 2 * r + 1;

            // Passe horizontale (Box blur)
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w * ch;
                for (int x = r; x < w - r; x++)
                {
                    for (int c = 0; c < ch; c++)
                    {
                        int sum = 0;
                        for (int kx = -r; kx <= r; kx++)
                        {
                            sum += pSrc[rowOff + (x + kx) * ch + c];
                        }
                        pTmp[rowOff + x * ch + c] = (ushort)(sum / diam);
                    }
                }
            }

            // Passe verticale + soustraction haute fréquence
            int amtFixed = (int)(amount * 256.0);
            for (int y = r; y < h - r; y++)
            {
                int rowOff = y * w * ch;
                for (int x = r; x < w - r; x++)
                {
                    for (int c = 0; c < ch; c++)
                    {
                        int sum = 0;
                        for (int ky = -r; ky <= r; ky++)
                        {
                            sum += pTmp[(y + ky) * w * ch + x * ch + c];
                        }
                        int blurred = sum / diam;
                        int orig = pSrc[rowOff + x * ch + c];
                        int detail = orig - blurred;
                        int sharpened = orig + ((detail * amtFixed) >> 8);
                        pDst[rowOff + x * ch + c] = (ushort)(sharpened < 0 ? 0 : (sharpened > 65535 ? 65535 : sharpened));
                    }
                }
            }
        }

        return dst;
    }

    public static unsafe AstroFrame ApplyDisplayTransferFunction(
        AstroFrame frame,
        int blackPoint8Bit,
        int whitePoint8Bit,
        double gamma)
    {
        int bp16 = Math.Clamp(blackPoint8Bit, 0, 250) * 257;
        int wp16 = Math.Clamp(whitePoint8Bit, Math.Min(255, blackPoint8Bit + 5), 255) * 257;
        if (bp16 == 0 && wp16 == 65535 && Math.Abs(gamma - 1.0) <= 0.01)
        {
            return frame;
        }

        var dst = frame.Clone();
        ushort[] lut = GetOrBuild16BitLut(bp16, wp16, gamma);

        int len = dst.Data.Length;
        fixed (ushort* pData = dst.Data)
        fixed (ushort* pLut = lut)
        {
            for (int i = 0; i < len; i++)
            {
                pData[i] = pLut[pData[i]];
            }
        }

        return dst;
    }

    private static ushort[] GetOrBuild16BitLut(int bp16, int wp16, double gamma)
    {
        lock (LutCacheLock)
        {
            if (_cachedDisplayLut is not null &&
                _cachedBp16 == bp16 &&
                _cachedWp16 == wp16 &&
                Math.Abs(_cachedGamma - gamma) < 1e-4)
            {
                return _cachedDisplayLut;
            }

            var lut = new ushort[65536];
            double range = Math.Max(1.0, wp16 - bp16);
            double invGamma = 1.0 / Math.Clamp(gamma, 0.2, 4.0);
            bool applyGamma = Math.Abs(gamma - 1.0) > 0.01;

            for (int i = 0; i < 65536; i++)
            {
                if (i <= bp16) lut[i] = 0;
                else if (i >= wp16) lut[i] = 65535;
                else
                {
                    double norm = (i - bp16) / range;
                    if (applyGamma)
                    {
                        norm = Math.Pow(norm, invGamma);
                    }
                    lut[i] = (ushort)Math.Clamp((int)(norm * 65535.0 + 0.5), 0, 65535);
                }
            }

            _cachedDisplayLut = lut;
            _cachedBp16 = bp16;
            _cachedWp16 = wp16;
            _cachedGamma = gamma;
            return lut;
        }
    }
}
