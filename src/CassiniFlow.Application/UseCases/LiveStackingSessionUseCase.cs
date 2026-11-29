using System.Diagnostics;
using System.Threading.Channels;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Application.UseCases;

/// <summary>
/// Use Case applicatif orchestrant une session de Live Stacking, avec :
/// - Worker 1 (Stacking) découplé de la boucle caméra
/// - Worker 2 (Rendu &amp; Ondelettes) throttlé à ~30 Hz pour le flux mais réveillé instantanément aux changements de curseurs
/// - Enregistrement SER asynchrone sur worker disque dédié et initialisé paresseusement sur la géométrie réelle de la 1ère trame
/// </summary>
public sealed class LiveStackingSessionUseCase : ILiveStackingUseCase
{
    private readonly ICameraDriver _cameraDriver;
    private readonly ILiveSnapshotExporter _snapshotExporter;
    private readonly ISerRecorderFactory _serRecorderFactory;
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

    // Enregistrement SER asynchrone sur worker dédié
    private volatile Channel<AstroFrame>? _serChannel;
    private CancellationTokenSource? _serCts;
    private Task? _serWorkerTask;
    private string? _activeSerFilePath;
    private int _recordedSerFrames;
    private volatile bool _isRecordingSer;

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

    public event Action<AstroFrame, LiveStackingTelemetry>? FrameStacked;
    public event Action<LiveDisplayOutput>? DisplayUpdated;
    public event Action<string>? SessionError;

    public ILocalVideoPlaybackControl? LocalVideoControl => _cameraDriver as ILocalVideoPlaybackControl;

    public LiveStackingSessionUseCase(
        ICameraDriver cameraDriver,
        ISurfaceCorrelator surfaceCorrelator,
        ILiveSnapshotExporter snapshotExporter,
        ISerRecorderFactory serRecorderFactory)
    {
        _cameraDriver = cameraDriver ?? throw new ArgumentNullException(nameof(cameraDriver));
        _snapshotExporter = snapshotExporter ?? throw new ArgumentNullException(nameof(snapshotExporter));
        _serRecorderFactory = serRecorderFactory ?? throw new ArgumentNullException(nameof(serRecorderFactory));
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
    public CameraDeviceInfo? ConnectedCamera => _cameraDriver.ConnectedCamera;

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras() => _cameraDriver.DiscoverCameras();

    public bool ConnectCamera(string cameraId) => _cameraDriver.Connect(cameraId);

    public void DisconnectCamera()
    {
        StopSession();
        _cameraDriver.Disconnect();
    }

    public void StartSession(CameraStreamConfig streamConfig, LiveStackingOptions stackingOptions)
    {
        ArgumentNullException.ThrowIfNull(streamConfig);
        ArgumentNullException.ThrowIfNull(stackingOptions);

        StopSession();

        lock (_sessionLock)
        {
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
        StopBackgroundSerRecording();
        _cameraDriver.StopVideoStream();

        CancellationTokenSource? cts;
        Task? stackWorker;
        Task? displayWorker;
        Channel<AstroFrame>? channel;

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
        }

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
            if (_workerCts is null || _workerCts.IsCancellationRequested)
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
        lock (_serLock)
        {
            if (_isRecordingSer && _activeSerFilePath is not null)
            {
                return _activeSerFilePath;
            }

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                outputDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "CassiniFlow_Live");
            }
            Directory.CreateDirectory(outputDirectory);

            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss");
            string safePrefix = SanitizeFilePrefix(filePrefix, "Capture");
            string serPath = Path.Combine(outputDirectory, $"{safePrefix}_{timestamp}.ser");

            var channel = Channel.CreateBounded<AstroFrame>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

            var cts = new CancellationTokenSource();
            string instrumentName = _cameraDriver.ConnectedCamera?.Name ?? "Camera";

            _activeSerFilePath = serPath;
            Interlocked.Exchange(ref _recordedSerFrames, 0);
            _serChannel = channel;
            _serCts = cts;
            _isRecordingSer = true;

            _serWorkerTask = Task.Factory.StartNew(
                () => RunSerWriterWorkerAsync(serPath, instrumentName, channel.Reader, cts.Token),
                cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            return serPath;
        }
    }

    public string? StopBackgroundSerRecording()
    {
        Channel<AstroFrame>? channel;
        CancellationTokenSource? cts;
        Task? worker;
        string? path;

        lock (_serLock)
        {
            if (!_isRecordingSer) return null;
            _isRecordingSer = false;
            channel = _serChannel;
            cts = _serCts;
            worker = _serWorkerTask;
            path = _activeSerFilePath;
            _serChannel = null;
            _serCts = null;
            _serWorkerTask = null;
            _activeSerFilePath = null;
        }

        channel?.Writer.TryComplete();
        try
        {
            worker?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignorer
        }
        finally
        {
            cts?.Cancel();
            cts?.Dispose();
        }

        return path;
    }

    private async Task RunSerWriterWorkerAsync(
        string outputPath,
        string instrumentName,
        ChannelReader<AstroFrame> reader,
        CancellationToken ct)
    {
        ISerFrameRecorder? recorder = null;
        try
        {
            await foreach (var frame in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // Initialisation paresseuse sur la géométrie/canaux/Bayer réels de la première trame
                recorder ??= _serRecorderFactory.Create(outputPath, frame, instrumentName);
                recorder.WriteFrame(frame);
                Interlocked.Increment(ref _recordedSerFrames);
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt normal
        }
        catch (Exception ex)
        {
            SessionError?.Invoke($"SER recording error: {ex.Message}");
        }
        finally
        {
            if (recorder is not null)
            {
                try { recorder.Finish(); } catch { }
                try { recorder.Dispose(); } catch { }
            }
        }
    }

    private void OnRawFrameCaptured(AstroFrame rawFrame)
    {
        Interlocked.Increment(ref _captureFramesSinceLastMeasure);

        // 1. Enregistrement SER non-bloquant (aucune I/O disque sur le thread caméra)
        if (_isRecordingSer)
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

                bool accepted = _engine.ProcessFrame(frame, opts, debayer);
                Interlocked.Increment(ref _stackFramesSinceLastMeasure);
                UpdateFpsMetrics();

                long nowMs = _fpsWatch.ElapsedMilliseconds;
                if (accepted || (nowMs - lastTelemetryTick >= 80))
                {
                    lastTelemetryTick = nowMs;
                    SignalDisplay(immediate: false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Fin normale
        }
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
        if (immediate)
        {
            _displayImmediateRequested = true;
        }
        if (_displaySignal.CurrentCount == 0)
        {
            try { _displaySignal.Release(); } catch { }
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
            var liveOnly = _engine.RenderRawDisplayFrame(rawLive, opts);
            var fallbackTelemetry = BuildCurrentTelemetry(opts);
            var fallbackOutput = new LiveDisplayOutput(liveOnly, null, null, null, fallbackTelemetry);
            DisplayUpdated?.Invoke(fallbackOutput);
            FrameStacked?.Invoke(liveOnly, fallbackTelemetry);
            return;
        }

        AstroFrame processed = _engine.RenderDisplayFrame(rawSnap.Value.Frame, rawSnap.Value.StackVersion, opts);
        AstroFrame? liveSource = alignedLive ?? rawLive;
        var telemetry = BuildCurrentTelemetry(opts);

        LiveDisplayOutput output = opts.ViewMode switch
        {
            LiveViewDisplayMode.RawLive when liveSource is not null =>
                new LiveDisplayOutput(_engine.RenderRawDisplayFrame(liveSource, opts), null, null, null, telemetry),

            LiveViewDisplayMode.RawStack =>
                new LiveDisplayOutput(_engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts), null, null, null, telemetry),

            LiveViewDisplayMode.SplitRawLiveVsStacked when liveSource is not null =>
                new LiveDisplayOutput(
                    processed,
                    _engine.RenderRawDisplayFrame(liveSource, opts),
                    "Live",
                    "Stack + Wavelets",
                    telemetry),

            LiveViewDisplayMode.SplitRawStackVsProcessed =>
                new LiveDisplayOutput(
                    processed,
                    _engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts),
                    "Stack Raw",
                    "Wavelets",
                    telemetry),

            LiveViewDisplayMode.SplitRawLiveVsRawStack when liveSource is not null =>
                new LiveDisplayOutput(
                    _engine.RenderRawDisplayFrame(rawSnap.Value.Frame, opts),
                    _engine.RenderRawDisplayFrame(liveSource, opts),
                    "Live",
                    "Stack Raw",
                    telemetry),

            _ => new LiveDisplayOutput(processed, null, null, null, telemetry)
        };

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

        return _engine.GetTelemetry(
            captureFps: Volatile.Read(ref _measuredCaptureFps),
            stackingFps: Volatile.Read(ref _measuredStackingFps),
            sensorTempC: temp,
            isRecordingSer: _isRecordingSer,
            recordedSerFrames: Volatile.Read(ref _recordedSerFrames),
            maxBufferCapacity: opts.RollingBufferSize,
            droppedFrames: _cameraDriver.GetDroppedFramesCount(),
            localVideoState: LocalVideoControl?.GetPlaybackState());
    }

    private void OnCameraStreamFaulted(string message)
    {
        Task.Run(() =>
        {
            StopSession();
            SessionError?.Invoke(message);
        });
    }

    private static string SanitizeFilePrefix(string? prefix, string fallback)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buf = stackalloc char[prefix.Length];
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
        StopSession();
        _engine.Dispose();
        _cameraDriver.Dispose();
        _displaySignal.Dispose();
    }
}
