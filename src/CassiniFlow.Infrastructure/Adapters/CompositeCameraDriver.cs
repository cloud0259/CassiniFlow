using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Pilote composite agrégeant tous les <see cref="ICameraProvider"/> enregistrés (ZWO, vidéo locale, simulateurs).
/// </summary>
public sealed class CompositeCameraDriver : ICameraDriver, ILocalVideoPlaybackControl, ICameraThermalControl
{
    private readonly IReadOnlyList<ICameraProvider> _providers;
    private readonly ILocalVideoPlaybackControl? _localVideoControl;
    private readonly bool _ownsProviders;
    private readonly object _lock = new();
    private ICameraProvider? _activeDriver;

    public event Action<string>? StreamFaulted;
    public event Action? VideoLooped;

    public CompositeCameraDriver(IEnumerable<ICameraProvider> providers)
        : this(providers, ownsProviders: false)
    {
    }

    private CompositeCameraDriver(IEnumerable<ICameraProvider> providers, bool ownsProviders)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.OrderBy(p => p.Priority).ToArray();
        _ownsProviders = ownsProviders;
        _localVideoControl = _providers.OfType<ILocalVideoPlaybackControl>().FirstOrDefault();

        foreach (var provider in _providers)
        {
            provider.StreamFaulted += msg => StreamFaulted?.Invoke(msg);
        }

        if (_localVideoControl is not null)
        {
            _localVideoControl.VideoLooped += () => VideoLooped?.Invoke();
        }
    }

    /// <summary>
    /// Crée un pilote composite autonome (utile pour les tests unitaires hors conteneur DI).
    /// </summary>
    public static CompositeCameraDriver CreateDefault(IMediaReaderFactory mediaReaderFactory)
    {
        ICameraProvider[] providers =
        [
            new ZwoAsiHardwareCameraDriver(),
            new OptionalNativeSdkCameraDriver(),
            new LocalVideoCameraDriver(mediaReaderFactory),
            new SyntheticCameraDriver()
        ];
        return new CompositeCameraDriver(providers, ownsProviders: true);
    }

    public bool IsConnected
    {
        get { lock (_lock) return _activeDriver?.IsConnected ?? false; }
    }

    public CameraDeviceInfo? ConnectedCamera
    {
        get { lock (_lock) return _activeDriver?.ConnectedCamera; }
    }

    public bool IsStreaming
    {
        get { lock (_lock) return _activeDriver?.IsStreaming ?? false; }
    }

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras()
    {
        var all = new List<CameraDeviceInfo>();
        foreach (var provider in _providers)
        {
            all.AddRange(provider.DiscoverCameras());
        }
        return all;
    }

    public bool Connect(string cameraId)
    {
        if (string.IsNullOrWhiteSpace(cameraId)) return false;

        Disconnect();

        var target = _providers.FirstOrDefault(p => p.CanHandle(cameraId));
        if (target is null || !target.Connect(cameraId))
        {
            return false;
        }

        lock (_lock)
        {
            _activeDriver = target;
        }
        return true;
    }

    public void Disconnect()
    {
        ICameraProvider? current;
        lock (_lock)
        {
            current = _activeDriver;
            _activeDriver = null;
        }
        current?.Disconnect();
    }

    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        if (current is null) throw new InvalidOperationException("No camera is currently connected.");
        current.StartVideoStream(config, onFrameCaptured);
    }

    public void StopVideoStream()
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        current?.StopVideoStream();
    }

    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        current?.UpdateExposureAndGain(exposureMs, gain, offset, autoExposure, autoGain);
    }

    public void UpdateWhiteBalance(int wbR, int wbB)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        current?.UpdateWhiteBalance(wbR, wbB);
    }

    public double GetSensorTemperatureCelsius()
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        return current?.GetSensorTemperatureCelsius() ?? 0.0;
    }

    public int GetDroppedFramesCount()
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        return current?.GetDroppedFramesCount() ?? 0;
    }

    public CameraThermalState GetThermalState()
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        return (current as ICameraThermalControl)?.GetThermalState()
            ?? new CameraThermalState(false, false, 20.0, 20.0, 0.0, false, 0, true);
    }

    public void SetCoolerEnabled(bool enabled)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        (current as ICameraThermalControl)?.SetCoolerEnabled(enabled);
    }

    public void SetTargetTemperatureCelsius(double targetTempC)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        (current as ICameraThermalControl)?.SetTargetTemperatureCelsius(targetTempC);
    }

    public void SetFanEnabled(bool enabled)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        (current as ICameraThermalControl)?.SetFanEnabled(enabled);
    }

    public void SetDewHeaterPercent(int percent)
    {
        ICameraProvider? current;
        lock (_lock) current = _activeDriver;
        (current as ICameraThermalControl)?.SetDewHeaterPercent(percent);
    }

    // ILocalVideoPlaybackControl — délégué au fournisseur vidéo local
    public bool LoadVideoFile(string filePath, out string? errorMessage)
    {
        if (_localVideoControl is null)
        {
            errorMessage = "Local video provider is not registered.";
            return false;
        }
        return _localVideoControl.LoadVideoFile(filePath, out errorMessage);
    }

    public LocalVideoPlaybackState GetPlaybackState()
        => _localVideoControl?.GetPlaybackState() ?? new LocalVideoPlaybackState(null, false, 0, 0, 30, 30, LocalVideoPlaybackMode.NativeFps, true, false, false, LocalVideoBayerOverride.Auto, 0, 0, 8, false);

    public void SetPaused(bool paused) => _localVideoControl?.SetPaused(paused);
    public void SetLoop(bool loop, bool resetStackOnLoop) => _localVideoControl?.SetLoop(loop, resetStackOnLoop);
    public void SetPlaybackSpeed(LocalVideoPlaybackMode mode, double customFps) => _localVideoControl?.SetPlaybackSpeed(mode, customFps);
    public void SetBayerOverride(LocalVideoBayerOverride bayerOverride) => _localVideoControl?.SetBayerOverride(bayerOverride);
    public void SeekFrame(int frameIndex) => _localVideoControl?.SeekFrame(frameIndex);
    public void StepFrame(int delta) => _localVideoControl?.StepFrame(delta);
    public void Rewind() => _localVideoControl?.Rewind();

    public void Dispose()
    {
        Disconnect();
        if (_ownsProviders)
        {
            foreach (var provider in _providers)
            {
                provider.Dispose();
            }
        }
    }
}
