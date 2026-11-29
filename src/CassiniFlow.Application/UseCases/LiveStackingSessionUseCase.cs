using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;
using DomainWinJupos = CassiniFlow.Domain.WinJupos.WinJuposHelper;

namespace CassiniFlow.Application.UseCases;

/// <summary>
/// Use Case applicatif orchestrant une session de Live Stacking, avec :
/// - Worker 1 (Stacking) découplé de la boucle caméra
/// - Worker 2 (Rendu &amp; Ondelettes) throttlé à ~30 Hz pour le flux mais réveillé instantanément aux changements de curseurs
/// - Enregistrement SER avancé asynchrone sur worker disque dédié (limites, séquences, WinJUPOS, sidecar, seeing trigger, EmergencySave)
/// </summary>
public sealed class LiveStackingSessionUseCase : ILiveStackingUseCase
{
    private readonly ICameraDriver _cameraDriver;
    private readonly ILiveSnapshotExporter _snapshotExporter;
    private readonly ISerRecorderFactory _serRecorderFactory;
    private readonly ICameraSettingsSidecarWriter? _sidecarWriter;
    private readonly LiveStackingEngine _engine;

    private readonly object _sessionLock = new();
    private readonly object _serLock = new();

    private LiveStackingOptions _currentOptions = new();
    private CameraStreamConfig _currentStreamConfig = new();

    private volatile Channel<AstroFrame>? _stackingChannel;
    private CancellationTokenSource? _workerCts;
    private Task? _stackWorkerTask;
    private Task? _displayWorkerTask;

    private readonly SemaphoreSlim _displaySignal = new(0, 1);
    private volatile bool _displayImmediateRequested;
    private long _lastDisplayTicks;

    // État de capture calibration en direct (Dark / Flat)
    private TaskCompletionSource? _calibrationTcs;
    private LiveCalibrationMode _calibrationPendingMode;
    private int _calibrationPendingTarget;

    // Enregistrement SER asynchrone sur worker dédié
    private volatile Channel<AstroFrame>? _serChannel;
    private CancellationTokenSource? _serCts;
    private CancellationTokenSource? _serPauseCts;
    private Task<IReadOnlyList<string>>? _serWorkerTask;
    private Task<string?>? _serFinalizeTask;
    private string? _activeSerFilePath;
    private string? _lastCompletedSerFilePath;
    private int _recordedSerFrames;
    private long _currentFileSerFrames;
    private long _currentFileElapsedMs;
    private volatile bool _isRecordingSer;
    private volatile bool _serAcceptingFrames;
    private volatile bool _serUseSeeingTrigger;
    private volatile bool _isSerPausedBySeeing;
    private volatile bool _isSerInterCapturePause;
    private volatile bool _serStopRequested;
    private volatile int _serSequenceIndex;
    private volatile int _serSequenceTotal;
    private volatile bool _disposed;

    // Mesure FPS & température cachée 1 Hz
    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private long _lastFpsMeasureMs;
    private int _captureFramesSinceLastMeasure;
    private int _stackFramesSinceLastMeasure;
    private double _measuredCaptureFps;
    private double _measuredStackingFps;
    private long _lastTempPollMs = -10_000;
    private double _cachedTempC;

    private double _lastControlExposureMs = -1;
    private int _lastControlGain = -1;
    private readonly int _reconnectBaseDelayMs;
    private string? _activeCameraId;
    private volatile bool _isReconnectingCamera;
    private volatile int _reconnectAttempt;
    private int _reconnectInProgress;

    public event Action<AstroFrame, LiveStackingTelemetry>? FrameStacked;
    public event Action<LiveDisplayOutput>? DisplayUpdated;
    public event Action<string>? SessionError;
    public event Action<SerRecordingStatus>? SerStatusChanged;
    public event Action<LiveCalibrationProgress>? CalibrationProgressChanged;

    public ILocalVideoPlaybackControl? LocalVideoControl => _cameraDriver as ILocalVideoPlaybackControl;
    public ICameraThermalControl? ThermalControl => _cameraDriver as ICameraThermalControl;

    public LiveStackingSessionUseCase(
        ICameraDriver cameraDriver,
        ISurfaceCorrelator surfaceCorrelator,
        ILiveSnapshotExporter snapshotExporter,
        ISerRecorderFactory serRecorderFactory,
        ICameraSettingsSidecarWriter? sidecarWriter = null,
        int reconnectBaseDelayMs = 800)
    {
        _cameraDriver = cameraDriver ?? throw new ArgumentNullException(nameof(cameraDriver));
        _snapshotExporter = snapshotExporter ?? throw new ArgumentNullException(nameof(snapshotExporter));
        _serRecorderFactory = serRecorderFactory ?? throw new ArgumentNullException(nameof(serRecorderFactory));
        _sidecarWriter = sidecarWriter ?? (_serRecorderFactory as ICameraSettingsSidecarWriter);
        _reconnectBaseDelayMs = Math.Clamp(reconnectBaseDelayMs, 10, 5000);
        _engine = new LiveStackingEngine(surfaceCorrelator);

        _cameraDriver.StreamFaulted += OnCameraStreamFaulted;
        if (_cameraDriver is ILocalVideoPlaybackControl lvc)
        {
            lvc.VideoLooped += () =>
            {
                if (lvc.GetPlaybackState().ResetStackOnLoop)
                {
                    _engine.Reset();
                }
                else
                {
                    _engine.NotifyStreamDiscontinuity();
                }
                SignalDisplay(immediate: true);
            };
        }
    }

    public bool IsConnected => _cameraDriver.IsConnected;
    public bool IsRunning => _cameraDriver.IsStreaming;
    public bool IsRecordingSer => _isRecordingSer;
    public bool IsStackingPaused
    {
        get
        {
            lock (_sessionLock)
            {
                return _currentOptions.IsStackingPaused;
            }
        }
    }
    public LiveCalibrationMode CalibrationCaptureMode => _engine.CalibrationCaptureMode;
    public bool HasMasterDark => _engine.HasMasterDark;
    public bool HasMasterFlat => _engine.HasMasterFlat;
    public bool HasGhostFrame => _engine.HasGhostFrame;
    public CameraDeviceInfo? ConnectedCamera => _cameraDriver.ConnectedCamera;

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras() => _cameraDriver.DiscoverCameras();

    public bool ConnectCamera(string cameraId)
    {
        bool ok = _cameraDriver.Connect(cameraId);
        if (ok) _activeCameraId = cameraId;
        return ok;
    }

    public void DisconnectCamera()
    {
        StopSession();
        _cameraDriver.Disconnect();
    }

    public void StartSession(CameraStreamConfig streamConfig, LiveStackingOptions stackingOptions)
    {
        ArgumentNullException.ThrowIfNull(streamConfig);
        ArgumentNullException.ThrowIfNull(stackingOptions);

        _engine.CancelLiveCalibrationCapture();
        StopSession();

        lock (_sessionLock)
        {
            _engine.CancelLiveCalibrationCapture();
            _currentStreamConfig = streamConfig.Clone();
            _currentOptions = stackingOptions.Clone();
            _engine.Reset();

            Volatile.Write(ref _lastFpsMeasureMs, _fpsWatch.ElapsedMilliseconds);
            _captureFramesSinceLastMeasure = 0;
            _stackFramesSinceLastMeasure = 0;
            Volatile.Write(ref _measuredCaptureFps, 0);
            Volatile.Write(ref _measuredStackingFps, 0);
            _lastControlExposureMs = streamConfig.ExposureMs;
            _lastControlGain = streamConfig.Gain;

            var channel = Channel.CreateBounded<AstroFrame>(new BoundedChannelOptions(4)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _stackingChannel = channel;

            var cts = new CancellationTokenSource();
            _workerCts = cts;
            _stackWorkerTask = Task.Run(() => RunStackingWorkerAsync(channel.Reader, cts.Token), cts.Token);
            _displayWorkerTask = Task.Run(() => RunDisplayWorkerAsync(cts.Token), cts.Token);

            _cameraDriver.StartVideoStream(_currentStreamConfig, OnRawFrameCaptured);
        }
    }

    public void StopSession()
    {
        EmergencySave();
        _cameraDriver.StopVideoStream();

        CancellationTokenSource? cts;
        Task? stackWorker;
        Task? displayWorker;
        Channel<AstroFrame>? channel;
        TaskCompletionSource? calibTcs;

        lock (_sessionLock)
        {
            cts = _workerCts;
            stackWorker = _stackWorkerTask;
            displayWorker = _displayWorkerTask;
            channel = _stackingChannel;
            _workerCts = null;
            _stackWorkerTask = null;
            _displayWorkerTask = null;
            _stackingChannel = null;

            calibTcs = _calibrationTcs;
            _calibrationTcs = null;
            _calibrationPendingMode = LiveCalibrationMode.None;
            _calibrationPendingTarget = 0;
        }

        try { _engine.CancelLiveCalibrationCapture(); } catch { }
        calibTcs?.TrySetResult();

        channel?.Writer.TryComplete();
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                SignalDisplay(immediate: true);
                Task.WaitAll([stackWorker ?? Task.CompletedTask, displayWorker ?? Task.CompletedTask], TimeSpan.FromMilliseconds(800));
            }
            catch
            {
                // Ignorer à l'arrêt
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public void ResetStack()
    {
        _engine.Reset();
        if (LocalVideoControl?.GetPlaybackState().IsPaused == true)
        {
            LocalVideoControl.StepFrame(0);
        }
        SignalDisplay(immediate: true);
    }

    public void SetStackingPaused(bool paused)
    {
        LiveStackingOptions updated;
        lock (_sessionLock)
        {
            _currentOptions.IsStackingPaused = paused;
            updated = _currentOptions.Clone();
        }

        RefreshDisplayImmediate(updated);
    }

    public Task StartLiveDarkCaptureAsync(int frameCount)
        => StartLiveCalibrationCaptureCoreAsync(LiveCalibrationMode.CapturingDark, frameCount);

    public Task StartLiveFlatCaptureAsync(int frameCount)
        => StartLiveCalibrationCaptureCoreAsync(LiveCalibrationMode.CapturingFlat, frameCount);

    private Task StartLiveCalibrationCaptureCoreAsync(LiveCalibrationMode mode, int frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int target = Math.Clamp(frameCount, 1, 512);
        TaskCompletionSource? priorTcs;
        TaskCompletionSource activeTcs;

        lock (_sessionLock)
        {
            bool hasActiveSession = _workerCts is { IsCancellationRequested: false };
            if (!hasActiveSession)
            {
                return Task.CompletedTask;
            }

            priorTcs = _calibrationTcs;

            if (mode == LiveCalibrationMode.CapturingDark)
            {
                _engine.StartLiveDarkCapture(target);
            }
            else
            {
                _engine.StartLiveFlatCapture(target);
            }

            activeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _calibrationTcs = activeTcs;
            _calibrationPendingMode = mode;
            _calibrationPendingTarget = target;
        }

        priorTcs?.TrySetResult();

        CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
            mode,
            0,
            target,
            _engine.HasMasterDark,
            _engine.HasMasterFlat,
            IsCompleted: false));

        SignalDisplay(immediate: true);
        return activeTcs.Task;
    }

    public void CancelLiveCalibrationCapture()
    {
        if (_disposed) return;

        TaskCompletionSource? tcs;
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            _engine.CancelLiveCalibrationCapture();
            tcs = _calibrationTcs;
            _calibrationTcs = null;
            _calibrationPendingMode = LiveCalibrationMode.None;
            _calibrationPendingTarget = 0;
            opts = _currentOptions.Clone();
        }

        tcs?.TrySetResult();
        CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
            LiveCalibrationMode.None,
            0,
            0,
            _engine.HasMasterDark,
            _engine.HasMasterFlat,
            IsCompleted: false));
        RefreshDisplayImmediate(opts);
    }

    public void ClearLiveMasterDark()
    {
        if (_disposed) return;

        _engine.ClearLiveMasterDark();
        CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
            _engine.CalibrationCaptureMode,
            _engine.CalibrationCapturedFrames,
            _engine.CalibrationTargetFrames,
            _engine.HasMasterDark,
            _engine.HasMasterFlat,
            IsCompleted: false));

        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    public void ClearLiveMasterFlat()
    {
        if (_disposed) return;

        _engine.ClearLiveMasterFlat();
        CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
            _engine.CalibrationCaptureMode,
            _engine.CalibrationCapturedFrames,
            _engine.CalibrationTargetFrames,
            _engine.HasMasterDark,
            _engine.HasMasterFlat,
            IsCompleted: false));

        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    public AutoStretchResult ComputeAndApplyAutoStretch()
    {
        LiveStackingOptions snapshot;
        lock (_sessionLock)
        {
            snapshot = _currentOptions.Clone();
        }

        var result = _engine.ComputeCurrentAutoStretch(snapshot);

        LiveStackingOptions updated;
        lock (_sessionLock)
        {
            _currentOptions.DisplayBlackPoint8Bit = result.BlackPoint8Bit;
            _currentOptions.DisplayWhitePoint8Bit = result.WhitePoint8Bit;
            updated = _currentOptions.Clone();
        }

        RefreshDisplayImmediate(updated);
        return result;
    }

    public AutoWhiteBalanceResult ComputeAndApplyAutoWhiteBalance(AutoWhiteBalanceMode? mode = null)
    {
        LiveStackingOptions snapshot;
        lock (_sessionLock)
        {
            snapshot = _currentOptions.Clone();
        }

        var effectiveMode = mode ?? (snapshot.AutoWhiteBalanceMode != AutoWhiteBalanceMode.None
            ? snapshot.AutoWhiteBalanceMode
            : AutoWhiteBalanceMode.Planetary);

        var result = _engine.ComputeCurrentAutoWhiteBalance(effectiveMode);

        LiveStackingOptions updated;
        lock (_sessionLock)
        {
            _currentOptions.WhiteBalanceGainR = result.GainR;
            _currentOptions.WhiteBalanceGainG = result.GainG;
            _currentOptions.WhiteBalanceGainB = result.GainB;
            // Réinitialiser AutoWhiteBalanceMode à None afin que LiveStackingEngine.ApplyDisplayWhiteBalance
            // ne multiplie pas une seconde fois les gains auto calculés.
            _currentOptions.AutoWhiteBalanceMode = AutoWhiteBalanceMode.None;
            updated = _currentOptions.Clone();
        }

        RefreshDisplayImmediate(updated);
        return result;
    }

    public void ResetDisplayHistogramAndWb()
    {
        LiveStackingOptions updated;
        lock (_sessionLock)
        {
            _currentOptions.DisplayBlackPoint8Bit = 0;
            _currentOptions.DisplayWhitePoint8Bit = 255;
            _currentOptions.DisplayGamma = 1.0;
            _currentOptions.AutoWhiteBalanceMode = AutoWhiteBalanceMode.None;
            _currentOptions.WhiteBalanceGainR = 1.0;
            _currentOptions.WhiteBalanceGainG = 1.0;
            _currentOptions.WhiteBalanceGainB = 1.0;
            updated = _currentOptions.Clone();
        }

        RefreshDisplayImmediate(updated);
    }

    public void ResetFocusAssistantPeak()
    {
        _engine.ResetFocusAssistantPeak();
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    public void ResetSeeingMonitor()
    {
        _engine.ResetSeeingMonitor();
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    public bool CaptureCurrentAsGhostFrame()
    {
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        bool ok = _engine.CaptureCurrentAsGhostFrame(opts);
        if (ok) RefreshDisplayImmediate(opts);
        return ok;
    }

    public void ClearGhostFrame()
    {
        _engine.ClearGhostReferenceFrame();
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    public void ResetDriftGraph()
    {
        _engine.ResetDriftTracker();
        LiveStackingOptions opts;
        lock (_sessionLock)
        {
            opts = _currentOptions.Clone();
        }
        RefreshDisplayImmediate(opts);
    }

    private void RefreshDisplayImmediate(LiveStackingOptions opts)
    {
        bool isSessionActive;
        lock (_sessionLock)
        {
            isSessionActive = _workerCts is { IsCancellationRequested: false };
        }

        if (isSessionActive)
        {
            SignalDisplay(immediate: true);
        }
        else
        {
            Task.Run(() =>
            {
                try
                {
                    RenderAndEmitDisplayFrame(opts);
                }
                catch
                {
                    // Ignorer si aucun rendu n'est possible hors session
                }
            });
        }
    }

    public void UpdateStackingOptions(LiveStackingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var cloned = options.Clone();
        int newCap = cloned.RollingBufferSize;

        lock (_sessionLock)
        {
            _currentOptions = cloned;
        }

        // Ne jamais bloquer le thread UI : le worker d'affichage / stacking applique la taille et rafraîchit en arrière-plan
        Task.Run(() =>
        {
            _engine.ResizeBufferCapacity(newCap);

            // Si la session est en pause ou arrêtée mais qu'un stack existe, re-rendre immédiatement sur le thread de fond
            bool isSessionStopped;
            lock (_sessionLock)
            {
                isSessionStopped = _workerCts is null || _workerCts.IsCancellationRequested;
            }

            if (isSessionStopped)
            {
                RenderAndEmitDisplayFrame(cloned);
            }
            else
            {
                SignalDisplay(immediate: true);
            }
        });
    }

    public void UpdateCameraControls(
        double exposureMs,
        int gain,
        int offset,
        int wbR,
        int wbB,
        bool autoExp = false,
        bool autoGain = false)
    {
        if (Math.Abs(exposureMs - _lastControlExposureMs) > 0.5 || Math.Abs(gain - _lastControlGain) > 5)
        {
            _lastControlExposureMs = exposureMs;
            _lastControlGain = gain;
            _engine.ResetBrightnessBaseline();
        }

        lock (_sessionLock)
        {
            _currentStreamConfig.ExposureMs = exposureMs;
            _currentStreamConfig.Gain = gain;
            _currentStreamConfig.Offset = offset;
            _currentStreamConfig.WhiteBalanceR = wbR;
            _currentStreamConfig.WhiteBalanceB = wbB;
            _currentStreamConfig.AutoExposure = autoExp;
            _currentStreamConfig.AutoGain = autoGain;
        }

        _cameraDriver.UpdateExposureAndGain(exposureMs, gain, offset, autoExp, autoGain);
        _cameraDriver.UpdateWhiteBalance(wbR, wbB);
    }

    public LiveSnapshotResult TakeSnapshot(string outputDirectory, string filePrefix = "LiveStack", bool preferFitsOverTiff = true, bool exportSharpened16Bit = false)
    {
        try
        {
            // Capture atomique du stack linéaire brut
            var snap = _engine.GetRawStackedSnapshot();
            if (snap is null)
            {
                return new LiveSnapshotResult(false, string.Empty, string.Empty, 0, "No stacked frames available yet.");
            }

            AstroFrame rawStack = snap.Value.Frame;
            LiveStackingOptions opts;
            lock (_sessionLock)
            {
                opts = _currentOptions.Clone();
            }

            AstroFrame displayFrame = _engine.RenderDisplayFrame(rawStack, snap.Value.StackVersion, opts);

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                outputDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "CassiniFlow_Live");
            }
            Directory.CreateDirectory(outputDirectory);

            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss");
            string safePrefix = SanitizeFilePrefix(filePrefix, "LiveStack");

            string rawExt = preferFitsOverTiff ? ".fit" : ".tif";
            string rawPath = Path.Combine(outputDirectory, $"{safePrefix}_{timestamp}_raw16{rawExt}");
            string pngPath = Path.Combine(outputDirectory, $"{safePrefix}_{timestamp}_sharpened.png");
            string? sharpened16Path = exportSharpened16Bit
                ? Path.Combine(outputDirectory, $"{safePrefix}_{timestamp}_sharpened16.tif")
                : null;

            _snapshotExporter.ExportRaw16(rawPath, rawStack, preferFitsOverTiff);
            _snapshotExporter.ExportPng8(pngPath, displayFrame);
            if (sharpened16Path is not null)
            {
                _snapshotExporter.ExportTiff16(sharpened16Path, displayFrame);
            }

            return new LiveSnapshotResult(true, rawPath, pngPath, rawStack.FrameIndex, null, sharpened16Path);
        }
        catch (Exception ex)
        {
            return new LiveSnapshotResult(false, string.Empty, string.Empty, 0, ex.Message);
        }
    }

    public string StartBackgroundSerRecording(string outputDirectory, string filePrefix = "Capture")
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_serLock)
        {
            if (_isRecordingSer && _activeSerFilePath is not null)
            {
                return _activeSerFilePath;
            }
        }

        var options = new SerCaptureOptions
        {
            LimitMode = SerCaptureLimitMode.Unlimited,
            SequenceCount = 1,
            InterCapturePauseSeconds = 0,
            UseWinJuposNaming = false,
            WriteCameraSettingsSidecar = true,
            UseSeeingMonitorTrigger = false,
            OutputDirectory = outputDirectory,
            FilePrefix = filePrefix
        };

        string firstPath = BuildSerOutputPath(options, DateTime.UtcNow, 1, 1, []);
        StartSerRecordingCore(options, firstPath);
        return firstPath;
    }

    public async Task<IReadOnlyList<string>> StartAdvancedSerRecordingAsync(SerCaptureOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        await EmergencySaveAsync().ConfigureAwait(false);

        var cloned = options.Clone();
        int seqTotal = Math.Max(1, cloned.SequenceCount);
        string firstPath = BuildSerOutputPath(cloned, DateTime.UtcNow, 1, seqTotal, []);
        var workerTask = StartSerRecordingCore(cloned, firstPath);

        using var reg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() => _ = StopAndFinalizeSerRecordingAsync())
            : default;

        return await workerTask.ConfigureAwait(false);
    }

    private Task<IReadOnlyList<string>> StartSerRecordingCore(SerCaptureOptions options, string firstPath)
    {
        lock (_serLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var channel = Channel.CreateBounded<AstroFrame>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

            var cts = new CancellationTokenSource();
            var pauseCts = new CancellationTokenSource();
            int seqTotal = Math.Max(1, options.SequenceCount);

            _activeSerFilePath = firstPath;
            _lastCompletedSerFilePath = null;
            Interlocked.Exchange(ref _recordedSerFrames, 0);
            Interlocked.Exchange(ref _currentFileSerFrames, 0);
            Volatile.Write(ref _currentFileElapsedMs, 0);

            _serChannel = channel;
            _serCts = cts;
            _serPauseCts = pauseCts;
            _serStopRequested = false;
            _serUseSeeingTrigger = options.UseSeeingMonitorTrigger;
            _isSerPausedBySeeing = false;
            _isSerInterCapturePause = false;
            _serSequenceIndex = 1;
            _serSequenceTotal = seqTotal;
            _serAcceptingFrames = true;
            _isRecordingSer = true;

            var worker = Task.Factory.StartNew(
                () => RunSerSequenceWorkerAsync(options, firstPath, channel, cts.Token, pauseCts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            _serWorkerTask = worker;
            return worker;
        }
    }

    public string? StopBackgroundSerRecording()
    {
        return StopAndFinalizeSerRecordingAsync().GetAwaiter().GetResult();
    }

    public Task EmergencySaveAsync()
        => StopAndFinalizeSerRecordingAsync();

    public void EmergencySave()
        => StopAndFinalizeSerRecordingAsync().GetAwaiter().GetResult();

    private Task<string?> StopAndFinalizeSerRecordingAsync()
    {
        Channel<AstroFrame>? channel;
        CancellationTokenSource? cts;
        CancellationTokenSource? pauseCts;
        Task<IReadOnlyList<string>>? worker;

        lock (_serLock)
        {
            if (_serFinalizeTask is not null)
            {
                return _serFinalizeTask;
            }

            if (!_isRecordingSer && _serWorkerTask is null)
            {
                return Task.FromResult<string?>(null);
            }

            _serStopRequested = true;
            _serAcceptingFrames = false;

            channel = _serChannel;
            cts = _serCts;
            pauseCts = _serPauseCts;
            worker = _serWorkerTask;
            _serCts = null;
            _serPauseCts = null;

            var finalizeTask = FinalizeSerInternalAsync(channel, cts, pauseCts, worker);
            _serFinalizeTask = finalizeTask;
            return finalizeTask;
        }
    }

    private async Task<string?> FinalizeSerInternalAsync(
        Channel<AstroFrame>? channel,
        CancellationTokenSource? cts,
        CancellationTokenSource? pauseCts,
        Task<IReadOnlyList<string>>? worker)
    {
        IReadOnlyList<string> savedPaths = Array.Empty<string>();
        try
        {
            try { pauseCts?.Cancel(); } catch { }
            channel?.Writer.TryComplete();

            if (worker is not null)
            {
                try
                {
                    savedPaths = await worker.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    try { cts?.Cancel(); } catch { }
                    try
                    {
                        savedPaths = await worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignorer au timeout final
                    }
                }
                catch
                {
                    // Ignorer les erreurs déjà signalées par le worker
                }
            }
        }
        finally
        {
            try { cts?.Cancel(); } catch { }
            cts?.Dispose();
            pauseCts?.Dispose();

            lock (_serLock)
            {
                _serFinalizeTask = null;
            }
        }

        return savedPaths.Count > 0 ? savedPaths[^1] : _lastCompletedSerFilePath;
    }

    private async Task<IReadOnlyList<string>> RunSerSequenceWorkerAsync(
        SerCaptureOptions options,
        string firstPath,
        Channel<AstroFrame> channel,
        CancellationToken ct,
        CancellationToken pauseCt)
    {
        int seqTotal = Math.Max(1, options.SequenceCount);
        var savedPaths = new List<string>(seqTotal);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { firstPath };

        try
        {
            for (int seq = 1; seq <= seqTotal; seq++)
            {
                if (_serStopRequested || ct.IsCancellationRequested)
                {
                    break;
                }

                string outputPath;
                if (seq == 1)
                {
                    outputPath = firstPath;
                }
                else
                {
                    while (channel.Reader.TryRead(out _)) { }
                    outputPath = BuildSerOutputPath(options, DateTime.UtcNow, seq, seqTotal, usedPaths);
                }

                _activeSerFilePath = outputPath;
                _serSequenceIndex = seq;
                Interlocked.Exchange(ref _currentFileSerFrames, 0);
                Volatile.Write(ref _currentFileElapsedMs, 0);
                _isSerInterCapturePause = false;
                _serAcceptingFrames = true;

                EmitSerStatus(isRecording: true, completed: false, currentPath: outputPath);

                CancellationTokenSource? limitCts = null;
                if (options.LimitMode == SerCaptureLimitMode.TimeLimited)
                {
                    limitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limitCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.05, options.DurationSeconds)));
                }

                CancellationToken readToken = limitCts?.Token ?? ct;
                ISerFrameRecorder? recorder = null;
                SerRecordingMetadata? activeMeta = null;
                int recW = 0, recH = 0, recCh = 0;
                long framesInFile = 0;
                DateTime segmentStartUtc = DateTime.UtcNow;
                var segmentWatch = Stopwatch.StartNew();
                long lastStatusEmitMs = 0;
                bool segmentFinalizedByLimit = false;

                try
                {
                    while (!segmentFinalizedByLimit && await channel.Reader.WaitToReadAsync(readToken).ConfigureAwait(false))
                    {
                        while (channel.Reader.TryRead(out var frame))
                        {
                            if (options.LimitMode == SerCaptureLimitMode.FrameLimited && framesInFile >= Math.Max(1, options.MaxFrames))
                            {
                                _serAcceptingFrames = false;
                                segmentFinalizedByLimit = true;
                                break;
                            }

                            if (options.LimitMode == SerCaptureLimitMode.TimeLimited && segmentWatch.Elapsed.TotalSeconds >= Math.Max(0.05, options.DurationSeconds))
                            {
                                _serAcceptingFrames = false;
                                segmentFinalizedByLimit = true;
                                break;
                            }

                            if (recorder is null)
                            {
                                segmentStartUtc = DateTime.UtcNow;
                                segmentWatch.Restart();
                                recW = frame.Width;
                                recH = frame.Height;
                                recCh = frame.Channels;
                                activeMeta = BuildSerMetadata(options, frame, segmentStartUtc, endUtc: null, framesRecorded: 0, durationSeconds: 0.0);
                                recorder = _serRecorderFactory.Create(outputPath, frame, activeMeta);

                                if (options.WriteCameraSettingsSidecar)
                                {
                                    WriteSidecarSafe(outputPath, activeMeta);
                                }
                            }
                            else if (frame.Width != recW || frame.Height != recH || frame.Channels != recCh)
                            {
                                continue;
                            }

                            recorder.WriteFrame(frame);
                            framesInFile++;
                            Interlocked.Increment(ref _recordedSerFrames);
                            Interlocked.Exchange(ref _currentFileSerFrames, framesInFile);

                            long elapsedMs = segmentWatch.ElapsedMilliseconds;
                            Volatile.Write(ref _currentFileElapsedMs, elapsedMs);

                            if (framesInFile == 1 || (elapsedMs - lastStatusEmitMs >= 100))
                            {
                                lastStatusEmitMs = elapsedMs;
                                EmitSerStatus(isRecording: true, completed: false, currentPath: outputPath);
                            }

                            if (options.LimitMode == SerCaptureLimitMode.FrameLimited && framesInFile >= Math.Max(1, options.MaxFrames))
                            {
                                _serAcceptingFrames = false;
                                segmentFinalizedByLimit = true;
                                break;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && limitCts?.IsCancellationRequested == true)
                {
                    // Fin normale d'un segment limité en durée (TimeLimited)
                }
                catch (OperationCanceledException)
                {
                    // Arrêt demandé
                }
                catch (Exception ex)
                {
                    SessionError?.Invoke($"SER recording error: {ex.Message}");
                }
                finally
                {
                    _serAcceptingFrames = false;
                    limitCts?.Dispose();
                    segmentWatch.Stop();

                    if (recorder is not null)
                    {
                        try { recorder.Finish(); } catch { }
                        try { recorder.Dispose(); } catch { }

                        if (framesInFile > 0)
                        {
                            savedPaths.Add(outputPath);
                            _lastCompletedSerFilePath = outputPath;

                            if (options.WriteCameraSettingsSidecar && activeMeta is not null)
                            {
                                var finalMeta = RefreshSerMetadataFinal(
                                    activeMeta,
                                    endUtc: DateTime.UtcNow,
                                    framesRecorded: framesInFile,
                                    durationSeconds: segmentWatch.Elapsed.TotalSeconds);
                                WriteSidecarSafe(outputPath, finalMeta);
                            }
                        }
                    }
                }

                if (seq < seqTotal && !_serStopRequested && !ct.IsCancellationRequested && !pauseCt.IsCancellationRequested)
                {
                    if (options.InterCapturePauseSeconds > 0)
                    {
                        _isSerInterCapturePause = true;
                        EmitSerStatus(isRecording: true, completed: false, currentPath: null);
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(options.InterCapturePauseSeconds), pauseCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            _isSerInterCapturePause = false;
                            break;
                        }
                        _isSerInterCapturePause = false;
                    }
                }
            }
        }
        finally
        {
            CancellationTokenSource? ownedCts;
            CancellationTokenSource? ownedPauseCts;

            lock (_serLock)
            {
                _isRecordingSer = false;
                _serAcceptingFrames = false;
                _serUseSeeingTrigger = false;
                _isSerPausedBySeeing = false;
                _isSerInterCapturePause = false;
                _activeSerFilePath = null;
                _serChannel = null;
                _serWorkerTask = null;
                ownedCts = _serCts;
                ownedPauseCts = _serPauseCts;
                _serCts = null;
                _serPauseCts = null;
            }

            ownedCts?.Dispose();
            ownedPauseCts?.Dispose();

            EmitSerStatus(isRecording: false, completed: true, currentPath: null);
            SignalDisplay(immediate: false);
        }

        return savedPaths;
    }

    private SerRecordingMetadata BuildSerMetadata(
        SerCaptureOptions opts,
        AstroFrame sampleFrame,
        DateTime startUtc,
        DateTime? endUtc,
        long framesRecorded,
        double durationSeconds)
    {
        CameraStreamConfig stream;
        lock (_sessionLock)
        {
            stream = _currentStreamConfig.Clone();
        }

        string instrument = _cameraDriver.ConnectedCamera?.Name ?? "Camera";
        if (string.IsNullOrWhiteSpace(instrument))
        {
            instrument = "Camera";
        }

        return new SerRecordingMetadata(
            InstrumentName: instrument,
            Observer: "CassiniFlow Live",
            Telescope: "Planetary Live",
            TargetName: opts.WinJuposTargetName?.Trim() ?? string.Empty,
            StartTimeUtc: startUtc,
            EndTimeUtc: endUtc,
            ExposureMs: stream.ExposureMs,
            Gain: stream.Gain,
            Offset: stream.Offset,
            WhiteBalanceR: stream.WhiteBalanceR,
            WhiteBalanceB: stream.WhiteBalanceB,
            Binning: Math.Max(1, stream.Binning),
            Width: sampleFrame.Width,
            Height: sampleFrame.Height,
            Channels: sampleFrame.Channels,
            BitDepth: sampleFrame.OriginalBitDepth <= 8 ? 8 : 16,
            IsBayerRaw: sampleFrame.Channels == 1 && sampleFrame.IsBayerRaw,
            BayerPattern: sampleFrame.BayerPattern,
            SensorTemperatureC: Volatile.Read(ref _cachedTempC),
            FramesRecorded: framesRecorded,
            DurationSeconds: durationSeconds,
            UseSeeingMonitorTrigger: opts.UseSeeingMonitorTrigger,
            LimitMode: opts.LimitMode);
    }

    private SerRecordingMetadata RefreshSerMetadataFinal(
        SerRecordingMetadata initial,
        DateTime endUtc,
        long framesRecorded,
        double durationSeconds)
    {
        CameraStreamConfig stream;
        lock (_sessionLock)
        {
            stream = _currentStreamConfig.Clone();
        }

        return initial with
        {
            EndTimeUtc = endUtc,
            ExposureMs = stream.ExposureMs,
            Gain = stream.Gain,
            Offset = stream.Offset,
            WhiteBalanceR = stream.WhiteBalanceR,
            WhiteBalanceB = stream.WhiteBalanceB,
            Binning = Math.Max(1, stream.Binning),
            SensorTemperatureC = Volatile.Read(ref _cachedTempC),
            FramesRecorded = framesRecorded,
            DurationSeconds = durationSeconds
        };
    }

    private void WriteSidecarSafe(string serFilePath, SerRecordingMetadata metadata)
    {
        try
        {
            if (_sidecarWriter is not null)
            {
                _sidecarWriter.WriteSidecar(serFilePath, metadata);
            }
            else
            {
                _serRecorderFactory.WriteCameraSettingsSidecar(serFilePath, metadata);
            }
        }
        catch
        {
            // Ne jamais faire échouer une finalisation SER sur une erreur de sidecar
        }
    }

    private void EmitSerStatus(bool isRecording, bool completed, string? currentPath)
    {
        SerStatusChanged?.Invoke(new SerRecordingStatus(
            IsRecording: isRecording,
            IsPausedBySeeing: _isSerPausedBySeeing,
            IsInterCapturePause: _isSerInterCapturePause,
            SequenceIndex: _serSequenceIndex,
            SequenceTotal: _serSequenceTotal,
            FramesRecorded: Volatile.Read(ref _currentFileSerFrames),
            ElapsedSeconds: Volatile.Read(ref _currentFileElapsedMs) / 1000.0,
            CurrentFilePath: currentPath,
            LastCompletedFilePath: _lastCompletedSerFilePath,
            Completed: completed));
    }

    private static string BuildSerOutputPath(
        SerCaptureOptions opts,
        DateTime utcNow,
        int seqIndex,
        int seqTotal,
        HashSet<string> usedPaths)
    {
        string outDir = string.IsNullOrWhiteSpace(opts.OutputDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "CassiniFlow_Live")
            : opts.OutputDirectory;
        Directory.CreateDirectory(outDir);

        string candidate;
        if (opts.UseWinJuposNaming)
        {
            string? target = string.IsNullOrWhiteSpace(opts.WinJuposTargetName) ? null : opts.WinJuposTargetName;
            candidate = Path.Combine(outDir, DomainWinJupos.FormatWinJuposSerFileName(utcNow, target, suffix: null));

            if (usedPaths.Contains(candidate) || File.Exists(candidate))
            {
                string seqSuffix = $"seq{seqIndex:D2}";
                candidate = Path.Combine(outDir, DomainWinJupos.FormatWinJuposSerFileName(utcNow, target, suffix: seqSuffix));

                int n = 2;
                while (usedPaths.Contains(candidate) || File.Exists(candidate))
                {
                    candidate = Path.Combine(outDir, DomainWinJupos.FormatWinJuposSerFileName(utcNow, target, suffix: $"{seqSuffix}_{n}"));
                    n++;
                }
            }
        }
        else
        {
            string ts = utcNow.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
            string prefix = SanitizeFilePrefix(opts.FilePrefix, "Capture");
            string baseName = seqTotal > 1 ? $"{prefix}_{ts}_seq{seqIndex:D2}" : $"{prefix}_{ts}";
            candidate = Path.Combine(outDir, $"{baseName}.ser");

            int n = 2;
            while (usedPaths.Contains(candidate) || File.Exists(candidate))
            {
                candidate = Path.Combine(outDir, $"{baseName}_{n}.ser");
                n++;
            }
        }

        usedPaths.Add(candidate);
        return candidate;
    }

    private void OnRawFrameCaptured(AstroFrame rawFrame)
    {
        Interlocked.Increment(ref _captureFramesSinceLastMeasure);

        // 1. Enregistrement SER non-bloquant (aucune I/O disque sur le thread caméra)
        //    Lorsque UseSeeingMonitorTrigger est actif, le routage s'effectue hors thread caméra dans RunStackingWorkerAsync.
        if (_isRecordingSer && _serAcceptingFrames && !_serUseSeeingTrigger)
        {
            _serChannel?.Writer.TryWrite(rawFrame);
        }

        // 2. Envoi non-bloquant vers le worker de Live Stacking
        _stackingChannel?.Writer.TryWrite(rawFrame);
    }

    private async Task RunStackingWorkerAsync(ChannelReader<AstroFrame> reader, CancellationToken ct)
    {
        long lastTelemetryTick = _fpsWatch.ElapsedMilliseconds;
        try
        {
            await foreach (var frame in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                LiveStackingOptions opts;
                bool debayer;
                lock (_sessionLock)
                {
                    opts = _currentOptions;
                    debayer = _currentStreamConfig.DebayerInLive;
                }

                bool needSeeing = _serUseSeeingTrigger && _isRecordingSer;
                LiveStackingOptions effectiveOpts = needSeeing && !opts.SeeingMonitorEnabled
                    ? CloneWithSeeingEnabled(opts)
                    : opts;

                bool accepted = _engine.ProcessFrame(frame, effectiveOpts, debayer);
                Interlocked.Increment(ref _stackFramesSinceLastMeasure);
                UpdateFpsMetrics();

                bool forceDisplayImmediate = false;

                // Suivi de progression de capture Master Dark / Master Flat en direct
                LiveCalibrationMode pendingCalibMode;
                int pendingCalibTarget;
                TaskCompletionSource? pendingCalibTcs;
                lock (_sessionLock)
                {
                    pendingCalibMode = _calibrationPendingMode;
                    pendingCalibTarget = _calibrationPendingTarget;
                    pendingCalibTcs = _calibrationTcs;
                }

                if (pendingCalibMode != LiveCalibrationMode.None)
                {
                    var engineMode = _engine.CalibrationCaptureMode;
                    int captured = _engine.CalibrationCapturedFrames;
                    int target = _engine.CalibrationTargetFrames;
                    bool hasDark = _engine.HasMasterDark;
                    bool hasFlat = _engine.HasMasterFlat;

                    if (engineMode == LiveCalibrationMode.None)
                    {
                        TaskCompletionSource? completedTcs = null;
                        bool completedHere = false;
                        lock (_sessionLock)
                        {
                            if (pendingCalibTcs is not null
                                && ReferenceEquals(_calibrationTcs, pendingCalibTcs)
                                && _engine.CalibrationCaptureMode == LiveCalibrationMode.None)
                            {
                                completedTcs = _calibrationTcs;
                                _calibrationTcs = null;
                                _calibrationPendingMode = LiveCalibrationMode.None;
                                _calibrationPendingTarget = 0;
                                completedHere = true;
                            }
                        }

                        if (completedHere)
                        {
                            CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
                                pendingCalibMode,
                                pendingCalibTarget,
                                pendingCalibTarget,
                                hasDark,
                                hasFlat,
                                IsCompleted: true));
                            completedTcs?.TrySetResult();
                            forceDisplayImmediate = true;
                        }
                    }
                    else
                    {
                        CalibrationProgressChanged?.Invoke(new LiveCalibrationProgress(
                            engineMode,
                            captured,
                            target,
                            hasDark,
                            hasFlat,
                            IsCompleted: false));
                    }
                }

                // Routage SER filtré par Seeing Monitor (exécuté hors thread caméra)
                if (_serUseSeeingTrigger && _isRecordingSer)
                {
                    bool isCalib = _engine.IsCapturingCalibration;
                    var seeingSnap = _engine.GetTelemetry(0, 0, 0, false, 0, 0).SeeingSnapshot;
                    bool shouldRecord = !isCalib && (seeingSnap?.ShouldRecordFrame ?? false);
                    bool prevPaused = _isSerPausedBySeeing;
                    _isSerPausedBySeeing = !shouldRecord;

                    if (prevPaused != _isSerPausedBySeeing)
                    {
                        EmitSerStatus(isRecording: true, completed: false, currentPath: _activeSerFilePath);
                    }

                    if (shouldRecord && _serAcceptingFrames)
                    {
                        _serChannel?.Writer.TryWrite(frame);
                    }
                }

                long nowMs = _fpsWatch.ElapsedMilliseconds;
                if (forceDisplayImmediate || accepted || (nowMs - lastTelemetryTick >= 80))
                {
                    lastTelemetryTick = nowMs;
                    SignalDisplay(immediate: forceDisplayImmediate);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Fin normale
        }
    }

    private static LiveStackingOptions CloneWithSeeingEnabled(LiveStackingOptions opts)
    {
        var copy = opts.Clone();
        copy.SeeingMonitorEnabled = true;
        return copy;
    }

    private async Task RunDisplayWorkerAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _displaySignal.WaitAsync(ct).ConfigureAwait(false);

                if (!_displayImmediateRequested)
                {
                    long elapsedSinceLast = _fpsWatch.ElapsedMilliseconds - Volatile.Read(ref _lastDisplayTicks);
                    if (elapsedSinceLast < 33)
                    {
                        await Task.Delay((int)(33 - elapsedSinceLast), ct).ConfigureAwait(false);
                    }
                }
                _displayImmediateRequested = false;

                LiveStackingOptions opts;
                lock (_sessionLock)
                {
                    opts = _currentOptions;
                }

                Volatile.Write(ref _lastDisplayTicks, _fpsWatch.ElapsedMilliseconds);
                try
                {
                    RenderAndEmitDisplayFrame(opts);
                }
                catch
                {
                    // Ne jamais laisser une exception transitoire tuer le worker d'affichage
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Fin normale
        }
    }

    private void SignalDisplay(bool immediate)
    {
        if (_disposed) return;

        if (immediate)
        {
            _displayImmediateRequested = true;
        }
        try
        {
            if (_disposed) return;
            if (_displaySignal.CurrentCount == 0)
            {
                _displaySignal.Release();
            }
        }
        catch
        {
        }
    }

    private void RenderAndEmitDisplayFrame(LiveStackingOptions opts)
    {
        var rawSnap = _engine.GetRawStackedSnapshot();
        var (rawLive, alignedLive) = _engine.GetLatestLiveFrames();

        if (rawSnap is null)
        {
            // Toujours afficher le flux live brut + télémétrie même si 0 trames n'ont encore été empilées
            if (rawLive is null) return;
            var liveOnly = _engine.RenderRawDisplayFrame(rawLive, opts, updateDisplayHistogram: true);
            var fallbackTelemetry = BuildCurrentTelemetry(opts);
            var fallbackOutput = new LiveDisplayOutput(liveOnly, null, null, null, fallbackTelemetry, fallbackTelemetry.Histogram);
            DisplayUpdated?.Invoke(fallbackOutput);
            FrameStacked?.Invoke(liveOnly, fallbackTelemetry);
            return;
        }

        AstroFrame? liveSource = alignedLive ?? rawLive;
        bool needsProcessed = opts.ViewMode switch
        {
            LiveViewDisplayMode.RawLive when liveSource is not null => false,
            LiveViewDisplayMode.RawStack => false,
            LiveViewDisplayMode.SplitRawLiveVsRawStack when liveSource is not null => false,
            _ => true
        };

        AstroFrame? processed = needsProcessed
            ? _engine.RenderDisplayFrame(rawSnap.Value.Frame, rawSnap.Value.StackVersion, opts)
            : null;

        AstroFrame primary;
        AstroFrame? comparison = null;
        string? leftLabel = null;
        string? rightLabel = null;

        switch (opts.ViewMode)
        {
            case LiveViewDisplayMode.RawLive when liveSource is not null:
                primary = _engine.RenderRawDisplayFrame(liveSource, opts, updateDisplayHistogram: true);
                break;

            case LiveViewDisplayMode.RawStack:
                primary = _engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts, updateDisplayHistogram: true);
                break;

            case LiveViewDisplayMode.SplitRawLiveVsStacked when liveSource is not null:
                primary = processed!;
                comparison = _engine.RenderRawDisplayFrame(liveSource, opts, updateDisplayHistogram: false);
                leftLabel = "Live";
                rightLabel = "Stack + Wavelets";
                break;

            case LiveViewDisplayMode.SplitRawStackVsProcessed:
                primary = processed!;
                comparison = _engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts, updateDisplayHistogram: false);
                leftLabel = "Stack Raw";
                rightLabel = "Wavelets";
                break;

            case LiveViewDisplayMode.SplitRawLiveVsRawStack when liveSource is not null:
                primary = _engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts, updateDisplayHistogram: true);
                comparison = _engine.RenderRawDisplayFrame(liveSource, opts, updateDisplayHistogram: false);
                leftLabel = "Live";
                rightLabel = "Stack Raw";
                break;

            default:
                primary = processed!;
                break;
        }

        var telemetry = BuildCurrentTelemetry(opts);
        var output = new LiveDisplayOutput(primary, comparison, leftLabel, rightLabel, telemetry, telemetry.Histogram);

        DisplayUpdated?.Invoke(output);
        FrameStacked?.Invoke(output.PrimaryFrame, telemetry);
    }

    private void UpdateFpsMetrics()
    {
        long nowMs = _fpsWatch.ElapsedMilliseconds;
        long prevMs = Volatile.Read(ref _lastFpsMeasureMs);
        long elapsedMs = nowMs - prevMs;
        if (elapsedMs >= 500)
        {
            int capCount = Interlocked.Exchange(ref _captureFramesSinceLastMeasure, 0);
            int stkCount = Interlocked.Exchange(ref _stackFramesSinceLastMeasure, 0);
            double sec = elapsedMs / 1000.0;
            Volatile.Write(ref _measuredCaptureFps, capCount / sec);
            Volatile.Write(ref _measuredStackingFps, stkCount / sec);
            Volatile.Write(ref _lastFpsMeasureMs, nowMs);
        }
    }

    private LiveStackingTelemetry BuildCurrentTelemetry(LiveStackingOptions opts)
    {
        long nowMs = _fpsWatch.ElapsedMilliseconds;
        double temp = Volatile.Read(ref _cachedTempC);
        if (nowMs - Volatile.Read(ref _lastTempPollMs) >= 1000)
        {
            temp = _cameraDriver.GetSensorTemperatureCelsius();
            Volatile.Write(ref _cachedTempC, temp);
            Volatile.Write(ref _lastTempPollMs, nowMs);
        }

        bool isPaused;
        lock (_sessionLock)
        {
            isPaused = _currentOptions.IsStackingPaused;
        }

        return _engine.GetTelemetry(
            captureFps: Volatile.Read(ref _measuredCaptureFps),
            stackingFps: Volatile.Read(ref _measuredStackingFps),
            sensorTempC: temp,
            isRecordingSer: _isRecordingSer,
            recordedSerFrames: Volatile.Read(ref _recordedSerFrames),
            maxBufferCapacity: opts.RollingBufferSize,
            droppedFrames: _cameraDriver.GetDroppedFramesCount(),
            localVideoState: LocalVideoControl?.GetPlaybackState(),
            isStackingPaused: isPaused,
            isSerPausedBySeeing: _isSerPausedBySeeing,
            serSequenceIndex: _serSequenceIndex,
            serSequenceTotal: _serSequenceTotal,
            serFramesRecorded: Volatile.Read(ref _currentFileSerFrames),
            serElapsedSeconds: Volatile.Read(ref _currentFileElapsedMs) / 1000.0,
            thermalState: ThermalControl?.GetThermalState(),
            isReconnectingCamera: _isReconnectingCamera,
            reconnectAttempt: _reconnectAttempt);
    }

    private void OnCameraStreamFaulted(string message)
    {
        bool allowReconnect;
        string? camId;
        CameraStreamConfig streamCfg;
        bool isLocalVideo;
        bool sessionActive;

        lock (_sessionLock)
        {
            sessionActive = _workerCts is { IsCancellationRequested: false };
            allowReconnect = sessionActive && _currentOptions.AutoReconnectCamera;
            camId = _activeCameraId ?? _cameraDriver.ConnectedCamera?.Id;
            isLocalVideo = _cameraDriver.ConnectedCamera?.IsLocalVideo == true;
            streamCfg = _currentStreamConfig.Clone();
        }

        if (!allowReconnect || isLocalVideo || string.IsNullOrWhiteSpace(camId))
        {
            Task.Run(() =>
            {
                EmergencySave();
                StopSession();
                SessionError?.Invoke(message);
            });
            return;
        }

        if (Interlocked.Exchange(ref _reconnectInProgress, 1) == 1)
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                const int maxAttempts = 5;
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    bool stillRunning;
                    lock (_sessionLock)
                    {
                        stillRunning = !_disposed && _workerCts is { IsCancellationRequested: false };
                    }
                    if (!stillRunning) return;

                    _isReconnectingCamera = true;
                    _reconnectAttempt = attempt;
                    SignalDisplay(immediate: true);

                    await Task.Delay(_reconnectBaseDelayMs * attempt).ConfigureAwait(false);

                    try
                    {
                        _cameraDriver.Disconnect();
                        _ = _cameraDriver.DiscoverCameras();
                        if (_cameraDriver.Connect(camId!))
                        {
                            _cameraDriver.StartVideoStream(streamCfg, OnRawFrameCaptured);
                            _isReconnectingCamera = false;
                            _reconnectAttempt = 0;
                            SignalDisplay(immediate: true);
                            return;
                        }
                    }
                    catch
                    {
                        // Réessayer au prochain palier
                    }
                }

                _isReconnectingCamera = false;
                _reconnectAttempt = 0;
                EmergencySave();
                StopSession();
                SessionError?.Invoke(message);
            }
            finally
            {
                _isReconnectingCamera = false;
                Interlocked.Exchange(ref _reconnectInProgress, 0);
            }
        });
    }

    private static string SanitizeFilePrefix(string? prefix, string fallback)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buf = prefix.Length <= 256 ? stackalloc char[prefix.Length] : new char[prefix.Length];
        int len = 0;
        foreach (char c in prefix.Trim())
        {
            if (Array.IndexOf(invalid, c) < 0)
            {
                buf[len++] = c;
            }
        }
        return len > 0 ? new string(buf[..len]) : fallback;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        EmergencySave();
        StopSession();
        _engine.Dispose();
        _cameraDriver.Dispose();
        _displaySignal.Dispose();
    }
}
