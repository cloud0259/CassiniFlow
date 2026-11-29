using System.Diagnostics;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Caméra virtuelle basée sur un fichier vidéo/SER local (façon SharpCap FolderMonitor / Test Camera)
/// avec lecture en boucle, pause/reprise, avance/retour image par image, seek, vitesse configurable
/// et détection/surcharge Bayer compatible avec les conteneurs AVI/MP4/SER/FITS.
/// </summary>
public sealed class LocalVideoCameraDriver : ICameraProvider, ILocalVideoPlaybackControl
{
    public const string LocalVideoCameraId = "local-video-player";

    private readonly IMediaReaderFactory _mediaReaderFactory;
    private readonly object _stateLock = new();
    private readonly object _readerLock = new();

    private IMediaFrameReader? _reader;
    private MediaInfo? _mediaInfo;
    private string? _filePath;

    private CameraDeviceInfo? _connectedCamera;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private Action<AstroFrame>? _activeCallback;

    private volatile bool _isPaused;
    private volatile bool _loop = true;
    private volatile bool _resetStackOnLoop;
    private volatile LocalVideoPlaybackMode _playbackMode = LocalVideoPlaybackMode.NativeFps;
    private double _customFps = 30.0;
    private volatile LocalVideoBayerOverride _bayerOverride = LocalVideoBayerOverride.Auto;
    private volatile int _currentFrameIndex;
    private volatile int _seekTarget = -1;
    private volatile bool _emitSingleWhilePaused;
    private long _pauseRevision;

    public int Priority => 10;
    public bool CanHandle(string cameraId) => string.Equals(cameraId, LocalVideoCameraId, StringComparison.OrdinalIgnoreCase);

    public event Action<string>? StreamFaulted;
    public event Action? VideoLooped;

    public LocalVideoCameraDriver(IMediaReaderFactory mediaReaderFactory)
    {
        _mediaReaderFactory = mediaReaderFactory ?? throw new ArgumentNullException(nameof(mediaReaderFactory));
    }

    public bool IsConnected
    {
        get { lock (_stateLock) return _connectedCamera is not null; }
    }

    public CameraDeviceInfo? ConnectedCamera
    {
        get { lock (_stateLock) return _connectedCamera; }
    }

    public bool IsStreaming
    {
        get { lock (_stateLock) return _streamTask is { IsCompleted: false }; }
    }

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras()
    {
        MediaInfo? info;
        lock (_readerLock)
        {
            info = _mediaInfo;
        }

        string label = info is not null
            ? $"Local Video ({Path.GetFileName(info.FilePath)} - {info.Width}×{info.Height})"
            : "Local Video / SER Playback (Test Camera)";

        bool isColor = info is null
            || info.IsBayerRaw
            || !info.FormatDescription.Contains("Mono", StringComparison.OrdinalIgnoreCase);

        return
        [
            new CameraDeviceInfo(
                Id: LocalVideoCameraId,
                Name: label,
                CameraIndex: -10,
                MaxWidth: info?.Width ?? 1920,
                MaxHeight: info?.Height ?? 1080,
                IsColor: isColor,
                BayerPattern: info?.BayerPattern ?? BayerPattern.Rggb,
                MaxBitDepth: info?.BitDepth ?? 16,
                PixelSizeMicrons: 3.75,
                IsUsb3: true,
                IsCoolerCam: false,
                IsSimulated: true,
                IsLocalVideo: true)
        ];
    }

    public bool Connect(string cameraId)
    {
        if (!CanHandle(cameraId)) return false;

        lock (_stateLock)
        {
            _connectedCamera = DiscoverCameras()[0];
        }
        return true;
    }

    public void Disconnect()
    {
        StopVideoStream();
        lock (_stateLock)
        {
            _connectedCamera = null;
        }
    }

    public bool LoadVideoFile(string filePath, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            errorMessage = "Video file not found.";
            return false;
        }

        try
        {
            var newReader = _mediaReaderFactory.CreateReader(filePath);
            var info = newReader.Info;
            if (info.FrameCount <= 0 || info.Width <= 0 || info.Height <= 0)
            {
                newReader.Dispose();
                errorMessage = "Video file contains no valid frames.";
                return false;
            }

            IMediaFrameReader? oldReader;
            lock (_readerLock)
            {
                oldReader = _reader;
                _reader = newReader;
                _mediaInfo = info;
                _filePath = filePath;
                _currentFrameIndex = 0;
                _seekTarget = -1;
                _emitSingleWhilePaused = true;
            }
            oldReader?.Dispose();

            lock (_stateLock)
            {
                if (_connectedCamera is not null)
                {
                    _connectedCamera = DiscoverCameras()[0];
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public LocalVideoPlaybackState GetPlaybackState()
    {
        lock (_readerLock)
        {
            double nativeFps = _mediaInfo is { Fps: > 0 } ? _mediaInfo.Fps : 30.0;
            double targetFps = _playbackMode switch
            {
                LocalVideoPlaybackMode.CustomFps => Math.Clamp(Volatile.Read(ref _customFps), 1.0, 240.0),
                LocalVideoPlaybackMode.MaxSpeed => 0.0,
                _ => nativeFps
            };

            bool isColor = _mediaInfo is not null &&
                (_mediaInfo.IsBayerRaw || !_mediaInfo.FormatDescription.Contains("Mono", StringComparison.OrdinalIgnoreCase));

            return new LocalVideoPlaybackState(
                FilePath: _filePath,
                IsLoaded: _reader is not null && _mediaInfo is not null,
                CurrentFrameIndex: _currentFrameIndex,
                TotalFrames: _mediaInfo?.FrameCount ?? 0,
                NativeFps: nativeFps,
                TargetFps: targetFps,
                PlaybackMode: _playbackMode,
                Loop: _loop,
                ResetStackOnLoop: _resetStackOnLoop,
                IsPaused: _isPaused,
                BayerOverride: _bayerOverride,
                Width: _mediaInfo?.Width ?? 0,
                Height: _mediaInfo?.Height ?? 0,
                BitDepth: _mediaInfo?.BitDepth ?? 8,
                IsColor: isColor,
                PauseRevision: Volatile.Read(ref _pauseRevision));
        }
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        Interlocked.Increment(ref _pauseRevision);
    }

    public void SetLoop(bool loop, bool resetStackOnLoop)
    {
        _loop = loop;
        _resetStackOnLoop = resetStackOnLoop;
    }

    public void SetPlaybackSpeed(LocalVideoPlaybackMode mode, double customFps)
    {
        _playbackMode = mode;
        Volatile.Write(ref _customFps, Math.Clamp(customFps, 1.0, 240.0));
    }

    public void SetBayerOverride(LocalVideoBayerOverride bayerOverride)
    {
        _bayerOverride = bayerOverride;
        if (_isPaused)
        {
            _emitSingleWhilePaused = true;
        }
    }

    public void SeekFrame(int frameIndex)
    {
        lock (_readerLock)
        {
            int total = _mediaInfo?.FrameCount ?? 0;
            if (total <= 0) return;
            _seekTarget = Math.Clamp(frameIndex, 0, total - 1);
            _currentFrameIndex = _seekTarget;
            _emitSingleWhilePaused = true;
        }
    }

    public void StepFrame(int delta)
    {
        lock (_readerLock)
        {
            int total = _mediaInfo?.FrameCount ?? 0;
            if (total <= 0) return;
            int target = Math.Clamp(_currentFrameIndex - 1 + delta, 0, total - 1);
            _seekTarget = target;
            _currentFrameIndex = target;
            _emitSingleWhilePaused = true;
        }
    }

    public void Rewind()
    {
        SeekFrame(0);
    }

    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(onFrameCaptured);

        StopVideoStream();

        lock (_stateLock)
        {
            if (_connectedCamera is null)
            {
                throw new InvalidOperationException("Local video camera is not connected.");
            }

            bool hasVideo;
            lock (_readerLock)
            {
                hasVideo = _reader is not null && _mediaInfo is { FrameCount: > 0 };
            }

            if (!hasVideo)
            {
                StreamFaulted?.Invoke("No local video file loaded. Please select a .ser, .avi or .mp4 file.");
                return;
            }

            _activeCallback = onFrameCaptured;
            var cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamTask = Task.Factory.StartNew(
                () => RunPlaybackLoop(onFrameCaptured, cts.Token),
                cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    public void StopVideoStream()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_stateLock)
        {
            cts = _streamCts;
            task = _streamTask;
            _streamCts = null;
            _streamTask = null;
            _activeCallback = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                task?.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignorer
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private void RunPlaybackLoop(Action<AstroFrame> onFrameCaptured, CancellationToken ct)
    {
        int emittedIndex = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool pausedStep = _isPaused;
                if (pausedStep && !_emitSingleWhilePaused)
                {
                    Thread.Sleep(25);
                    continue;
                }
                _emitSingleWhilePaused = false;

                long frameStartTicks = sw.ElapsedTicks;
                AstroFrame? frame = null;
                MediaInfo? infoSnapshot;
                double nativeFps = 30.0;
                int totalFrames = 0;
                int readIndex;

                lock (_readerLock)
                {
                    if (_reader is null || _mediaInfo is null || _mediaInfo.FrameCount <= 0)
                    {
                        break;
                    }

                    infoSnapshot = _mediaInfo;
                    totalFrames = _mediaInfo.FrameCount;
                    nativeFps = _mediaInfo.Fps > 0 ? _mediaInfo.Fps : 30.0;

                    if (_seekTarget >= 0)
                    {
                        _currentFrameIndex = Math.Clamp(_seekTarget, 0, totalFrames - 1);
                        _seekTarget = -1;
                    }

                    readIndex = _currentFrameIndex;
                    if (readIndex >= totalFrames)
                    {
                        if (_loop)
                        {
                            readIndex = 0;
                            _currentFrameIndex = 0;
                            VideoLooped?.Invoke();
                        }
                        else
                        {
                            _isPaused = true;
                            Interlocked.Increment(ref _pauseRevision);
                            continue;
                        }
                    }

                    frame = _reader.ReadFrame(readIndex);
                    _currentFrameIndex = readIndex + 1;
                }

                if (frame is not null)
                {
                    frame = ApplyBayerDetectionAndOverride(frame, _bayerOverride, infoSnapshot);
                    emittedIndex++;
                    frame.FrameIndex = emittedIndex;
                    frame.TimestampUtc = DateTime.UtcNow;
                    onFrameCaptured(frame);
                }

                if (pausedStep)
                {
                    continue;
                }

                // Cadencement précis
                var mode = _playbackMode;
                if (mode == LocalVideoPlaybackMode.MaxSpeed)
                {
                    Thread.Yield();
                    continue;
                }

                double targetFps = mode == LocalVideoPlaybackMode.CustomFps
                    ? Math.Clamp(Volatile.Read(ref _customFps), 1.0, 240.0)
                    : Math.Clamp(nativeFps, 1.0, 240.0);

                double targetMs = 1000.0 / targetFps;
                double elapsedMs = (sw.ElapsedTicks - frameStartTicks) * 1000.0 / Stopwatch.Frequency;
                int sleepMs = (int)Math.Floor(targetMs - elapsedMs);
                if (sleepMs >= 2)
                {
                    Thread.Sleep(sleepMs - 1);
                }
                while ((sw.ElapsedTicks - frameStartTicks) * 1000.0 / Stopwatch.Frequency < targetMs)
                {
                    if (ct.IsCancellationRequested) break;
                    Thread.SpinWait(64);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt normal
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                StreamFaulted?.Invoke($"Local video playback error: {ex.Message}");
            }
        }
    }

    public static AstroFrame ApplyBayerDetectionAndOverride(
        AstroFrame frame,
        LocalVideoBayerOverride bayerOverride,
        MediaInfo? mediaInfo)
    {
        if (bayerOverride == LocalVideoBayerOverride.Mono)
        {
            frame.IsBayerRaw = false;
            return frame;
        }

        if (bayerOverride == LocalVideoBayerOverride.Auto)
        {
            // Si le fichier/sidecar indique du Bayer RAW mais qu'OpenCV l'a décodé en 3 canaux R==G==B, repasser en 1 canal
            if (mediaInfo is { IsBayerRaw: true })
            {
                if (frame.Channels == 3 && ImageProcessor.IsMonochrome(frame))
                {
                    frame = CollapseMonoRgbToSingleChannel(frame);
                }
                if (frame.Channels == 1)
                {
                    frame.IsBayerRaw = true;
                    frame.BayerPattern = mediaInfo.BayerPattern;
                }
            }
            return frame;
        }

        // Surcharge manuelle explicite (RGGB / BGGR / GBRG / GRBG)
        if (frame.Channels == 3 && ImageProcessor.IsMonochrome(frame))
        {
            frame = CollapseMonoRgbToSingleChannel(frame);
        }

        if (frame.Channels == 1)
        {
            frame.IsBayerRaw = true;
            frame.BayerPattern = bayerOverride switch
            {
                LocalVideoBayerOverride.Bggr => BayerPattern.Bggr,
                LocalVideoBayerOverride.Gbrg => BayerPattern.Gbrg,
                LocalVideoBayerOverride.Grbg => BayerPattern.Grbg,
                _ => BayerPattern.Rggb
            };
        }

        return frame;
    }

    private static unsafe AstroFrame CollapseMonoRgbToSingleChannel(AstroFrame rgbMono)
    {
        int w = rgbMono.Width;
        int h = rgbMono.Height;
        var mono = new AstroFrame(w, h, 1, rgbMono.OriginalBitDepth)
        {
            FrameIndex = rgbMono.FrameIndex,
            TimestampUtc = rgbMono.TimestampUtc,
            QualityScore = rgbMono.QualityScore
        };

        int pixelCount = w * h;
        fixed (ushort* pSrc = rgbMono.Data)
        fixed (ushort* pDst = mono.Data)
        {
            for (int i = 0; i < pixelCount; i++)
            {
                pDst[i] = pSrc[i * 3];
            }
        }
        return mono;
    }

    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false) { }
    public void UpdateWhiteBalance(int wbR, int wbB) { }
    public double GetSensorTemperatureCelsius() => 20.0;
    public int GetDroppedFramesCount() => 0;

    public void Dispose()
    {
        Disconnect();
        lock (_readerLock)
        {
            _reader?.Dispose();
            _reader = null;
            _mediaInfo = null;
        }
    }
}
