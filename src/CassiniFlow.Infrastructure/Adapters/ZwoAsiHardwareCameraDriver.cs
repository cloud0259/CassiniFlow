using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Adaptateur de pilote matériel pur pour les caméras planétaires ZWO ASI (via ASICamera2 SDK).
/// </summary>
public sealed class ZwoAsiHardwareCameraDriver : ICameraProvider, ICameraThermalControl
{
    public const string HardwareIdPrefix = "zwo-hw-";
    public int Priority => 0;
    public bool CanHandle(string cameraId) => cameraId.StartsWith(HardwareIdPrefix, StringComparison.OrdinalIgnoreCase);

    private readonly object _stateLock = new();
    private volatile bool _sdkUnavailable;
    private List<CameraDeviceInfo> _knownCameras = [];
    private CameraDeviceInfo? _connectedCamera;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;

    // Bornes matérielles lues via ASIGetControlCaps
    private double _minExposureMs = 0.032;
    private double _maxExposureMs = 5000.0;
    private int _minGain = 0;
    private int _maxGain = 600;
    private int _minOffset = 0;
    private int _maxOffset = 255;

    // Paramètres dynamiques mis à jour à chaud
    private double _currentExposureMs = 10.0;
    private volatile int _currentGain = 250;
    private volatile int _currentOffset = 10;
    private volatile int _currentWbR = 52;
    private volatile int _currentWbB = 95;

    // Cache de température USB à 1 Hz
    private long _lastTempPollMs = -10_000;
    private double _cachedTempC;

    public event Action<string>? StreamFaulted;

    public bool IsConnected
    {
        get
        {
            lock (_stateLock)
            {
                return _connectedCamera is not null;
            }
        }
    }

    public CameraDeviceInfo? ConnectedCamera
    {
        get
        {
            lock (_stateLock)
            {
                return _connectedCamera;
            }
        }
    }

    public bool IsStreaming
    {
        get
        {
            lock (_stateLock)
            {
                return _streamTask is { IsCompleted: false };
            }
        }
    }

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras()
    {
        if (_sdkUnavailable)
        {
            return [];
        }

        var list = new List<CameraDeviceInfo>();

        try
        {
            ZwoAsiNative.EnsureResolverRegistered();
            int count = ZwoAsiNative.ASIGetNumOfConnectedCameras();
            for (int i = 0; i < count; i++)
            {
                if (ZwoAsiNative.ASIGetCameraProperty(out var prop, i) == ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
                {
                    BayerPattern bayer = prop.BayerPattern switch
                    {
                        ZwoAsiNative.ASI_BAYER_PATTERN.ASI_BAYER_BG => BayerPattern.Bggr,
                        ZwoAsiNative.ASI_BAYER_PATTERN.ASI_BAYER_GR => BayerPattern.Grbg,
                        ZwoAsiNative.ASI_BAYER_PATTERN.ASI_BAYER_GB => BayerPattern.Gbrg,
                        _ => BayerPattern.Rggb
                    };

                    list.Add(new CameraDeviceInfo(
                        Id: $"{HardwareIdPrefix}{prop.CameraID}",
                        Name: prop.GetName(),
                        CameraIndex: prop.CameraID,
                        MaxWidth: (int)prop.MaxWidth.Value,
                        MaxHeight: (int)prop.MaxHeight.Value,
                        IsColor: prop.IsColorCam != 0,
                        BayerPattern: bayer,
                        MaxBitDepth: prop.BitDepth > 8 ? 16 : 8,
                        PixelSizeMicrons: prop.PixelSize,
                        IsUsb3: prop.IsUSB3Camera != 0,
                        IsCoolerCam: prop.IsCoolerCam != 0,
                        IsSimulated: false,
                        IsLocalVideo: false));
                }
            }
        }
        catch (DllNotFoundException)
        {
            // ASICamera2 non présente sur le système
            _sdkUnavailable = true;
        }
        catch
        {
            // Ignorer les erreurs d'énumération USB bas niveau
        }

        lock (_stateLock)
        {
            _knownCameras = list;
        }

        return list;
    }

    public bool Connect(string cameraId)
    {
        if (string.IsNullOrWhiteSpace(cameraId)) return false;

        Disconnect();

        List<CameraDeviceInfo> cameras;
        lock (_stateLock)
        {
            cameras = [.. _knownCameras];
        }

        if (cameras.Count == 0)
        {
            cameras = [.. DiscoverCameras()];
        }

        var target = cameras.FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        try
        {
            var openErr = ZwoAsiNative.ASIOpenCamera(target.CameraIndex);
            if (openErr != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS) return false;

            var initErr = ZwoAsiNative.ASIInitCamera(target.CameraIndex);
            if (initErr != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
            {
                ZwoAsiNative.ASICloseCamera(target.CameraIndex);
                return false;
            }

            ReadControlCapabilities(target.CameraIndex);
        }
        catch
        {
            return false;
        }

        lock (_stateLock)
        {
            _connectedCamera = target;
            _lastTempPollMs = -10_000;
        }

        return true;
    }

    private void ReadControlCapabilities(int camIndex)
    {
        _minExposureMs = 0.032;
        _maxExposureMs = 5000.0;
        _minGain = 0;
        _maxGain = 600;
        _minOffset = 0;
        _maxOffset = 255;

        try
        {
            if (ZwoAsiNative.ASIGetNumOfControls(camIndex, out int numControls) != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
                return;

            for (int i = 0; i < numControls; i++)
            {
                if (ZwoAsiNative.ASIGetControlCaps(camIndex, i, out var caps) != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
                    continue;

                switch (caps.ControlType)
                {
                    case ZwoAsiNative.ASI_CONTROL_TYPE.ASI_EXPOSURE:
                        _minExposureMs = Math.Max(0.01, caps.MinValue.Value / 1000.0);
                        _maxExposureMs = Math.Max(_minExposureMs, Math.Min(60_000.0, caps.MaxValue.Value / 1000.0));
                        break;
                    case ZwoAsiNative.ASI_CONTROL_TYPE.ASI_GAIN:
                        _minGain = (int)caps.MinValue.Value;
                        _maxGain = Math.Max(_minGain, (int)caps.MaxValue.Value);
                        break;
                    case ZwoAsiNative.ASI_CONTROL_TYPE.ASI_OFFSET:
                        _minOffset = (int)caps.MinValue.Value;
                        _maxOffset = Math.Max(_minOffset, (int)caps.MaxValue.Value);
                        break;
                }
            }
        }
        catch
        {
            // Conserver les bornes par défaut si ASIGetControlCaps échoue
        }
    }

    public void Disconnect()
    {
        StopVideoStream();

        CameraDeviceInfo? toClose;
        lock (_stateLock)
        {
            toClose = _connectedCamera;
            _connectedCamera = null;
        }

        if (toClose is not null)
        {
            try
            {
                ZwoAsiNative.ASICloseCamera(toClose.CameraIndex);
            }
            catch
            {
                // Ignorer à la fermeture
            }
        }
    }

    private double _targetTempC = -10.0;
    private bool _coolerEnabled;
    private bool _fanEnabled = true;
    private int _dewHeaterPercent;

    public CameraThermalState GetThermalState()
    {
        CameraDeviceInfo? cam;
        lock (_stateLock) cam = _connectedCamera;
        if (cam is null)
        {
            return new CameraThermalState(false, false, 20.0, 20.0, 0.0, false, 0, true);
        }

        double curT = GetSensorTemperatureCelsius();
        if (!cam.IsCoolerCam)
        {
            return new CameraThermalState(false, false, curT, curT, 0.0, false, 0, true);
        }

        double power = 0.0;
        bool coolerOn = _coolerEnabled;
        double tgtT = _targetTempC;
        try
        {
            ZwoAsiNative.ASIGetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_COOLER_POWER_PERC, out CLong pVal, out _);
            power = Math.Clamp((int)pVal.Value, 0, 100);
            ZwoAsiNative.ASIGetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_TARGET_TEMP, out CLong tVal, out _);
            tgtT = (int)tVal.Value;
            ZwoAsiNative.ASIGetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_COOLER_ON, out CLong cVal, out _);
            coolerOn = cVal.Value != 0;
        }
        catch { }

        bool stabilized = !coolerOn || Math.Abs(curT - tgtT) <= 0.6;
        return new CameraThermalState(true, coolerOn, curT, tgtT, power, _fanEnabled, _dewHeaterPercent, stabilized);
    }

    public void SetCoolerEnabled(bool enabled)
    {
        _coolerEnabled = enabled;
        CameraDeviceInfo? cam;
        lock (_stateLock) cam = _connectedCamera;
        if (cam is { IsCoolerCam: true })
        {
            try { ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_COOLER_ON, new CLong(enabled ? 1 : 0), 0); } catch { }
        }
    }

    public void SetTargetTemperatureCelsius(double targetTempC)
    {
        _targetTempC = Math.Clamp(targetTempC, -45.0, 35.0);
        CameraDeviceInfo? cam;
        lock (_stateLock) cam = _connectedCamera;
        if (cam is { IsCoolerCam: true })
        {
            try { ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_TARGET_TEMP, new CLong((int)Math.Round(_targetTempC)), 0); } catch { }
        }
    }

    public void SetFanEnabled(bool enabled)
    {
        _fanEnabled = enabled;
        CameraDeviceInfo? cam;
        lock (_stateLock) cam = _connectedCamera;
        if (cam is { IsCoolerCam: true })
        {
            try { ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_FAN_ON, new CLong(enabled ? 1 : 0), 0); } catch { }
        }
    }

    public void SetDewHeaterPercent(int percent)
    {
        _dewHeaterPercent = Math.Clamp(percent, 0, 100);
        CameraDeviceInfo? cam;
        lock (_stateLock) cam = _connectedCamera;
        if (cam is { IsCoolerCam: true })
        {
            try { ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_ANTI_DEW_HEATER, new CLong(_dewHeaterPercent > 0 ? 1 : 0), 0); } catch { }
        }
    }

    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(onFrameCaptured);

        StopVideoStream();

        CameraDeviceInfo? cam;
        lock (_stateLock)
        {
            cam = _connectedCamera;
            if (cam is null)
            {
                throw new InvalidOperationException("No hardware ZWO camera is currently connected.");
            }

            var cfg = config.Clone();
            Volatile.Write(ref _currentExposureMs, Math.Clamp(cfg.ExposureMs, _minExposureMs, _maxExposureMs));
            _currentGain = Math.Clamp(cfg.Gain, _minGain, _maxGain);
            _currentOffset = Math.Clamp(cfg.Offset, _minOffset, _maxOffset);
            _currentWbR = Math.Clamp(cfg.WhiteBalanceR, 1, 100);
            _currentWbB = Math.Clamp(cfg.WhiteBalanceB, 1, 100);

            var cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamTask = Task.Factory.StartNew(
                () => RunHardwareCaptureLoop(cam, cfg, onFrameCaptured, cts.Token),
                cts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    public void StopVideoStream()
    {
        CancellationTokenSource? cts;
        Task? task;
        CameraDeviceInfo? cam;

        lock (_stateLock)
        {
            cts = _streamCts;
            task = _streamTask;
            cam = _connectedCamera;
            _streamCts = null;
            _streamTask = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();

                // Débloquer immédiatement ASIGetVideoData en arrêtant la capture côté SDK
                if (cam is not null)
                {
                    try { ZwoAsiNative.ASIEndVideoCapture(cam.CameraIndex); } catch { }
                }

                task?.Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Ignorer l'annulation
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false)
    {
        double exp = Math.Clamp(exposureMs, _minExposureMs, _maxExposureMs);
        int g = Math.Clamp(gain, _minGain, _maxGain);
        int off = Math.Clamp(offset, _minOffset, _maxOffset);

        Volatile.Write(ref _currentExposureMs, exp);
        _currentGain = g;
        _currentOffset = off;

        CameraDeviceInfo? cam = ConnectedCamera;
        if (cam is not null)
        {
            try
            {
                int expMicroSec = (int)Math.Round(exp * 1000.0);
                ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_EXPOSURE, new CLong(expMicroSec), autoExposure ? 1 : 0);
                ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_GAIN, new CLong(g), autoGain ? 1 : 0);
                ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_OFFSET, new CLong(off), 0);
            }
            catch
            {
                // Ignorer si occupé
            }
        }
    }

    public void UpdateWhiteBalance(int wbR, int wbB)
    {
        int r = Math.Clamp(wbR, 1, 100);
        int b = Math.Clamp(wbB, 1, 100);
        _currentWbR = r;
        _currentWbB = b;

        CameraDeviceInfo? cam = ConnectedCamera;
        if (cam is { IsColor: true })
        {
            try
            {
                ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_WB_R, new CLong(r), 0);
                ZwoAsiNative.ASISetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_WB_B, new CLong(b), 0);
            }
            catch
            {
                // Ignorer
            }
        }
    }

    public double GetSensorTemperatureCelsius()
    {
        CameraDeviceInfo? cam = ConnectedCamera;
        if (cam is null) return 0.0;

        long nowMs = Environment.TickCount64;
        if (nowMs - Volatile.Read(ref _lastTempPollMs) < 1000)
        {
            return Volatile.Read(ref _cachedTempC);
        }

        try
        {
            if (ZwoAsiNative.ASIGetControlValue(cam.CameraIndex, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_TEMPERATURE, out CLong temp10, out _) == ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
            {
                double t = temp10.Value / 10.0;
                Volatile.Write(ref _cachedTempC, t);
                Volatile.Write(ref _lastTempPollMs, nowMs);
                return t;
            }
        }
        catch
        {
            // Fallback cache
        }

        return Volatile.Read(ref _cachedTempC);
    }

    public int GetDroppedFramesCount()
    {
        CameraDeviceInfo? cam = ConnectedCamera;
        if (cam is null) return 0;

        try
        {
            if (ZwoAsiNative.ASIGetDroppedFrames(cam.CameraIndex, out int dropped) == ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
            {
                return dropped;
            }
        }
        catch
        {
            // Fallback
        }
        return 0;
    }

    private unsafe void RunHardwareCaptureLoop(
        CameraDeviceInfo cam,
        CameraStreamConfig cfg,
        Action<AstroFrame> onFrameCaptured,
        CancellationToken ct)
    {
        int camId = cam.CameraIndex;
        int bin = Math.Clamp(cfg.Binning, 1, 4);
        int maxW = Math.Max(64, ((cam.MaxWidth / bin) / 8) * 8);
        int maxH = Math.Max(64, ((cam.MaxHeight / bin) / 2) * 2);
        int width = Math.Clamp((cfg.Width / 8) * 8, 64, maxW);
        int height = Math.Clamp((cfg.Height / 2) * 2, 64, maxH);
        bool is16 = cfg.BitDepth > 8;

        var imgType = is16
            ? ZwoAsiNative.ASI_IMG_TYPE.ASI_IMG_RAW16
            : ZwoAsiNative.ASI_IMG_TYPE.ASI_IMG_RAW8;

        var roiErr = ZwoAsiNative.ASISetROIFormat(camId, width, height, bin, imgType);
        if (roiErr != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
        {
            StreamFaulted?.Invoke($"ZWO ASISetROIFormat failed ({roiErr}) for {width}x{height}.");
            return;
        }

        // Relire la géométrie réellement négociée par le SDK
        if (ZwoAsiNative.ASIGetROIFormat(camId, out int negW, out int negH, out _, out var negType) == ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
        {
            width = negW;
            height = negH;
            is16 = negType == ZwoAsiNative.ASI_IMG_TYPE.ASI_IMG_RAW16;
        }

        int maxStartX = Math.Max(0, (cam.MaxWidth / bin) - width);
        int maxStartY = Math.Max(0, (cam.MaxHeight / bin) - height);
        int startX = cfg.StartX >= 0 ? Math.Clamp(cfg.StartX, 0, maxStartX) : maxStartX / 2;
        int startY = cfg.StartY >= 0 ? Math.Clamp(cfg.StartY, 0, maxStartY) : maxStartY / 2;
        var posErr = ZwoAsiNative.ASISetStartPos(camId, startX & ~1, startY & ~1);
        if (posErr != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
        {
            StreamFaulted?.Invoke($"ZWO ASISetStartPos failed ({posErr}).");
            return;
        }

        UpdateExposureAndGain(Volatile.Read(ref _currentExposureMs), _currentGain, _currentOffset, cfg.AutoExposure, cfg.AutoGain);
        if (cam.IsColor)
        {
            UpdateWhiteBalance(_currentWbR, _currentWbB);
        }

        ZwoAsiNative.ASISetControlValue(camId, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_BANDWIDTHOVERLOAD, new CLong(Math.Clamp(cfg.UsbBandwidth, 40, 100)), 0);
        ZwoAsiNative.ASISetControlValue(camId, ZwoAsiNative.ASI_CONTROL_TYPE.ASI_HIGH_SPEED_MODE, new CLong(cfg.HighSpeedMode ? 1 : 0), 0);

        int bytesPerPixel = is16 ? 2 : 1;
        int bufSize = width * height * bytesPerPixel;
        byte[] rawBuffer = ArrayPool<byte>.Shared.Rent(bufSize);

        try
        {
            var beginErr = ZwoAsiNative.ASIBeginVideoCapture(camId);
            if (beginErr != ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
            {
                StreamFaulted?.Invoke($"ZWO ASIBeginVideoCapture failed ({beginErr}).");
                return;
            }

            int frameIdx = 0;
            int consecutiveErrors = 0;
            while (!ct.IsCancellationRequested)
            {
                double expMs = Volatile.Read(ref _currentExposureMs);
                int waitMs = Math.Clamp((int)(expMs * 2.5) + 100, 200, 2000);
                ZwoAsiNative.ASI_ERROR_CODE status;

                fixed (byte* pBuf = rawBuffer)
                {
                    status = ZwoAsiNative.ASIGetVideoData(camId, pBuf, new CLong(bufSize), waitMs);
                }

                if (status == ZwoAsiNative.ASI_ERROR_CODE.ASI_SUCCESS)
                {
                    consecutiveErrors = 0;
                    frameIdx++;
                    var frame = new AstroFrame(width, height, 1, is16 ? 16 : 8)
                    {
                        FrameIndex = frameIdx,
                        IsBayerRaw = cam.IsColor,
                        BayerPattern = cam.BayerPattern,
                        TimestampUtc = DateTime.UtcNow
                    };

                    int pixelCount = width * height;
                    fixed (byte* pSrc = rawBuffer)
                    fixed (ushort* pDst = frame.Data)
                    {
                        if (is16)
                        {
                            Buffer.MemoryCopy(pSrc, pDst, pixelCount * sizeof(ushort), pixelCount * sizeof(ushort));
                        }
                        else
                        {
                            for (int i = 0; i < pixelCount; i++)
                            {
                                pDst[i] = (ushort)(pSrc[i] * 257);
                            }
                        }
                    }

                    onFrameCaptured(frame);
                }
                else if (status == ZwoAsiNative.ASI_ERROR_CODE.ASI_ERROR_TIMEOUT)
                {
                    continue;
                }
                else if (status is ZwoAsiNative.ASI_ERROR_CODE.ASI_ERROR_CAMERA_REMOVED
                      or ZwoAsiNative.ASI_ERROR_CODE.ASI_ERROR_CAMERA_CLOSED
                      or ZwoAsiNative.ASI_ERROR_CODE.ASI_ERROR_BUFFER_TOO_SMALL)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        StreamFaulted?.Invoke($"ZWO camera stream error: {status}");
                    }
                    break;
                }
                else
                {
                    consecutiveErrors++;
                    if (consecutiveErrors >= 20)
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            StreamFaulted?.Invoke($"ZWO camera stream aborted after repeated errors ({status}).");
                        }
                        break;
                    }
                    Thread.Sleep(5);
                }
            }
        }
        finally
        {
            try
            {
                ZwoAsiNative.ASIEndVideoCapture(camId);
            }
            catch
            {
                // Ignorer
            }
            ArrayPool<byte>.Shared.Return(rawBuffer);
        }
    }

    public void Dispose()
    {
        Disconnect();
    }
}
