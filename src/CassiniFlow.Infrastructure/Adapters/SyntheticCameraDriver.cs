using System.Diagnostics;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Synthetic;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Pilote caméra synthétique pur en mémoire (aucune écriture disque au démarrage).
/// </summary>
public sealed class SyntheticCameraDriver : ICameraProvider
{
    public const string SimSaturnCameraId = "sim-saturn-rgb";
    public const string SimLunarCameraId = "sim-lunar-mono";
    public int Priority => 20;
    public bool CanHandle(string cameraId) =>
        string.Equals(cameraId, SimSaturnCameraId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(cameraId, SimLunarCameraId, StringComparison.OrdinalIgnoreCase);

    private readonly object _stateLock = new();
    private CameraDeviceInfo? _connectedCamera;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;

    private double _currentExposureMs = 15.0;
    private volatile int _currentGain = 250;
    private volatile int _currentOffset = 10;

    public event Action<string>? StreamFaulted;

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

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras() =>
    [
        new CameraDeviceInfo(
            Id: SimSaturnCameraId,
            Name: "ZWO ASI224MC (Simulator - Saturn RGB)",
            CameraIndex: -1,
            MaxWidth: 1304,
            MaxHeight: 976,
            IsColor: true,
            BayerPattern: BayerPattern.Rggb,
            MaxBitDepth: 16,
            PixelSizeMicrons: 3.75,
            IsUsb3: true,
            IsCoolerCam: false,
            IsSimulated: true,
            IsLocalVideo: false),
        new CameraDeviceInfo(
            Id: SimLunarCameraId,
            Name: "ZWO ASI290MM (Simulator - Lunar Clavius)",
            CameraIndex: -2,
            MaxWidth: 1936,
            MaxHeight: 1096,
            IsColor: false,
            BayerPattern: BayerPattern.Rggb,
            MaxBitDepth: 16,
            PixelSizeMicrons: 2.90,
            IsUsb3: true,
            IsCoolerCam: false,
            IsSimulated: true,
            IsLocalVideo: false)
    ];

    public bool Connect(string cameraId)
    {
        var target = DiscoverCameras().FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        Disconnect();
        lock (_stateLock)
        {
            _connectedCamera = target;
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

    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(onFrameCaptured);

        StopVideoStream();

        lock (_stateLock)
        {
            var cam = _connectedCamera ?? throw new InvalidOperationException("No synthetic camera connected.");
            var cfg = config.Clone();
            Volatile.Write(ref _currentExposureMs, Math.Clamp(cfg.ExposureMs, 1.0, 500.0));
            _currentGain = Math.Clamp(cfg.Gain, 0, 600);
            _currentOffset = Math.Clamp(cfg.Offset, 0, 255);

            var cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamTask = Task.Factory.StartNew(
                () => RunLoop(cam, cfg, onFrameCaptured, cts.Token),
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
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                task?.Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
            finally { cts.Dispose(); }
        }
    }

    private unsafe void RunLoop(CameraDeviceInfo cam, CameraStreamConfig cfg, Action<AstroFrame> onFrameCaptured, CancellationToken ct)
    {
        try
        {
            int width = Math.Clamp(cfg.Width, 128, 1280);
            int height = Math.Clamp(cfg.Height, 128, 960);
            var subject = string.Equals(cam.Id, SimLunarCameraId, StringComparison.OrdinalIgnoreCase)
                ? SyntheticSubject.LunarClaviusMono
                : SyntheticSubject.SaturnRingsRgb;

            var bank = SyntheticAstroGenerator.GenerateSequence(subject, frameCount: 20, width: width, height: height);
            int frameIdx = 0;
            var sw = Stopwatch.StartNew();
            uint rngState = 0x9E3779B9u;

            while (!ct.IsCancellationRequested)
            {
                long startMs = sw.ElapsedMilliseconds;
                var frame = bank[frameIdx % bank.Count].Clone();
                frameIdx++;
                frame.FrameIndex = frameIdx;
                frame.TimestampUtc = DateTime.UtcNow;

                double exp = Volatile.Read(ref _currentExposureMs);
                double gainFactor = Math.Clamp((_currentGain / 250.0) * (Math.Clamp(exp, 1.0, 200.0) / 10.0), 0.15, 3.5);
                int offset16 = _currentOffset * 32;
                int noiseAmp = Math.Clamp(160 + _currentGain * 2, 100, 1800);

                fixed (ushort* pData = frame.Data)
                {
                    int len = frame.Data.Length;
                    for (int i = 0; i < len; i++)
                    {
                        rngState ^= rngState << 13;
                        rngState ^= rngState >> 17;
                        rngState ^= rngState << 5;
                        int noise = (int)(rngState % (uint)noiseAmp) - (noiseAmp >> 1);
                        int v = (int)(pData[i] * gainFactor) + offset16 + noise;
                        pData[i] = (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : v));
                    }
                }

                onFrameCaptured(frame);

                int targetMs = Math.Clamp((int)Math.Round(exp), 10, 250);
                int sleepMs = targetMs - (int)(sw.ElapsedMilliseconds - startMs);
                if (sleepMs > 1) Thread.Sleep(sleepMs);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                StreamFaulted?.Invoke($"Simulator error: {ex.Message}");
            }
        }
    }

    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false)
    {
        Volatile.Write(ref _currentExposureMs, Math.Clamp(exposureMs, 1.0, 500.0));
        _currentGain = Math.Clamp(gain, 0, 600);
        _currentOffset = Math.Clamp(offset, 0, 255);
    }

    public void UpdateWhiteBalance(int wbR, int wbB) { }
    public double GetSensorTemperatureCelsius() => 21.4;
    public int GetDroppedFramesCount() => 0;
    public void Dispose() => Disconnect();
}
