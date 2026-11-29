using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Pilote caméra ASCOM Alpaca REST (HTTP/JSON multiplateforme Windows/Linux/macOS)
/// avec découverte courte non-bloquante, capture ImageArray 2D/3D et contrôle thermique TEC.
/// </summary>
public sealed class AscomAlpacaCameraDriver : ICameraProvider, ICameraThermalControl
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly object _stateLock = new();
    private string _host;
    private int _port;
    private int _clientTransactionId;

    private CameraDeviceInfo? _connectedCamera;
    private int _connectedDeviceNumber;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private double _exposureMs = 20.0;
    private int _gain = 200;
    private int _offset = 10;
    private bool _coolerEnabled;
    private double _targetTempC = -10.0;

    public int Priority => 5;

    public event Action<string>? StreamFaulted;

    public AscomAlpacaCameraDriver()
        : this("127.0.0.1", 11111, null)
    {
    }

    public AscomAlpacaCameraDriver(string host, int port, HttpMessageHandler? httpMessageHandler = null)
    {
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _port = Math.Clamp(port, 1, 65535);
        _ownsHttpClient = httpMessageHandler is null;
        _http = httpMessageHandler is null
            ? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromMilliseconds(250) })
            : new HttpClient(httpMessageHandler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMilliseconds(450);
    }

    public void ConfigureEndpoint(string host, int port)
    {
        lock (_stateLock)
        {
            _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            _port = Math.Clamp(port, 1, 65535);
        }
    }

    public bool CanHandle(string cameraId) =>
        !string.IsNullOrWhiteSpace(cameraId) && cameraId.StartsWith("alpaca://", StringComparison.OrdinalIgnoreCase);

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
        string host;
        int port;
        lock (_stateLock)
        {
            host = _host;
            port = _port;
        }

        try
        {
            using var resp = _http.GetAsync($"http://{host}:{port}/management/v1/configureddevices").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return [];

            using var doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            if (!doc.RootElement.TryGetProperty("Value", out var val) || val.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<CameraDeviceInfo>();
            foreach (var item in val.EnumerateArray())
            {
                string? type = item.TryGetProperty("DeviceType", out var dt) ? dt.GetString() : null;
                if (!string.Equals(type, "Camera", StringComparison.OrdinalIgnoreCase)) continue;

                string name = (item.TryGetProperty("DeviceName", out var dn) ? dn.GetString() : null) ?? "ASCOM Alpaca Camera";
                int devNum = item.TryGetProperty("DeviceNumber", out var numEl) && numEl.TryGetInt32(out int parsedNum) ? parsedNum : 0;

                int maxW = TryGetIntProperty(host, port, devNum, "cameraxsize", 1920);
                int maxH = TryGetIntProperty(host, port, devNum, "cameraysize", 1080);
                double pixelSize = TryGetDoubleProperty(host, port, devNum, "pixelsizex", 3.75);
                int sensorType = TryGetIntProperty(host, port, devNum, "sensortype", 0);
                bool hasCooler = TryGetBoolProperty(host, port, devNum, "cansetccdtemperature", false);
                bool isColor = sensorType >= 1;

                list.Add(new CameraDeviceInfo(
                    Id: $"alpaca://{host}:{port}/camera/{devNum}",
                    Name: $"{name} (Alpaca)",
                    CameraIndex: devNum,
                    MaxWidth: maxW,
                    MaxHeight: maxH,
                    IsColor: isColor,
                    BayerPattern: BayerPattern.Rggb,
                    MaxBitDepth: 16,
                    PixelSizeMicrons: pixelSize,
                    IsUsb3: true,
                    IsCoolerCam: hasCooler,
                    IsSimulated: false,
                    IsLocalVideo: false));
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    public bool Connect(string cameraId)
    {
        if (!TryParseCameraId(cameraId, out string host, out int port, out int devNum))
        {
            return false;
        }

        Disconnect();
        ConfigureEndpoint(host, port);

        if (!TryPutForm(host, port, devNum, "connected", new Dictionary<string, string> { ["Connected"] = "true" }))
        {
            return false;
        }

        var discovered = DiscoverCameras().FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase))
            ?? new CameraDeviceInfo(cameraId, $"ASCOM Alpaca Camera #{devNum}", devNum, 1920, 1080, true, BayerPattern.Rggb, 16, 3.75, true, true);

        lock (_stateLock)
        {
            _connectedCamera = discovered;
            _connectedDeviceNumber = devNum;
        }
        return true;
    }

    public void Disconnect()
    {
        StopVideoStream();

        string host;
        int port;
        int devNum;
        bool wasConnected;
        lock (_stateLock)
        {
            wasConnected = _connectedCamera is not null;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
            _connectedCamera = null;
        }

        if (wasConnected)
        {
            TryPutForm(host, port, devNum, "connected", new Dictionary<string, string> { ["Connected"] = "false" });
        }
    }

    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(onFrameCaptured);

        StopVideoStream();

        lock (_stateLock)
        {
            if (_connectedCamera is null) throw new InvalidOperationException("No ASCOM Alpaca camera connected.");
            _exposureMs = Math.Clamp(config.ExposureMs, 1.0, 60000.0);
            _gain = config.Gain;
            _offset = config.Offset;
            var cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamTask = Task.Run(() => StreamLoopAsync(config.Clone(), onFrameCaptured, cts.Token), cts.Token);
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
            cts.Cancel();
            try { task?.Wait(1500); } catch { }
            cts.Dispose();
        }
    }

    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false)
    {
        string host;
        int port;
        int devNum;
        lock (_stateLock)
        {
            _exposureMs = Math.Clamp(exposureMs, 1.0, 60000.0);
            _gain = gain;
            _offset = offset;
            if (_connectedCamera is null) return;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
        }

        TryPutForm(host, port, devNum, "gain", new Dictionary<string, string> { ["Gain"] = gain.ToString(CultureInfo.InvariantCulture) });
    }

    public void UpdateWhiteBalance(int wbR, int wbB) { }

    public double GetSensorTemperatureCelsius()
    {
        string host;
        int port;
        int devNum;
        lock (_stateLock)
        {
            if (_connectedCamera is null) return 20.0;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
        }
        return TryGetDoubleProperty(host, port, devNum, "ccdtemperature", 20.0);
    }

    public int GetDroppedFramesCount() => 0;

    public CameraThermalState GetThermalState()
    {
        string host;
        int port;
        int devNum;
        bool supported;
        lock (_stateLock)
        {
            if (_connectedCamera is null)
            {
                return new CameraThermalState(false, false, 20.0, 20.0, 0.0, false, 0, true);
            }
            supported = _connectedCamera.IsCoolerCam;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
        }

        if (!supported)
        {
            double temp = TryGetDoubleProperty(host, port, devNum, "ccdtemperature", 20.0);
            return new CameraThermalState(false, false, temp, temp, 0.0, false, 0, true);
        }

        bool coolerOn = TryGetBoolProperty(host, port, devNum, "cooleron", _coolerEnabled);
        double curT = TryGetDoubleProperty(host, port, devNum, "ccdtemperature", 20.0);
        double tgtT = TryGetDoubleProperty(host, port, devNum, "setccdtemperature", _targetTempC);
        double power = TryGetDoubleProperty(host, port, devNum, "coolerpower", 0.0);
        bool stabilized = !coolerOn || Math.Abs(curT - tgtT) <= 0.6;
        return new CameraThermalState(true, coolerOn, curT, tgtT, power, coolerOn, 0, stabilized);
    }

    public void SetCoolerEnabled(bool enabled)
    {
        string host;
        int port;
        int devNum;
        lock (_stateLock)
        {
            _coolerEnabled = enabled;
            if (_connectedCamera is null) return;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
        }
        TryPutForm(host, port, devNum, "cooleron", new Dictionary<string, string> { ["CoolerOn"] = enabled ? "true" : "false" });
    }

    public void SetTargetTemperatureCelsius(double targetTempC)
    {
        string host;
        int port;
        int devNum;
        lock (_stateLock)
        {
            _targetTempC = Math.Clamp(targetTempC, -45.0, 35.0);
            if (_connectedCamera is null) return;
            host = _host;
            port = _port;
            devNum = _connectedDeviceNumber;
        }
        TryPutForm(host, port, devNum, "setccdtemperature", new Dictionary<string, string> { ["SetCCDTemperature"] = targetTempC.ToString("F1", CultureInfo.InvariantCulture) });
    }

    public void SetFanEnabled(bool enabled) { }
    public void SetDewHeaterPercent(int percent) { }

    private async Task StreamLoopAsync(CameraStreamConfig cfg, Action<AstroFrame> onFrame, CancellationToken ct)
    {
        int consecutiveFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            string host;
            int port;
            int devNum;
            double expSec;
            lock (_stateLock)
            {
                if (_connectedCamera is null) break;
                host = _host;
                port = _port;
                devNum = _connectedDeviceNumber;
                expSec = Math.Max(0.001, _exposureMs / 1000.0);
            }

            try
            {
                bool started = await PutFormAsync(host, port, devNum, "startexposure", new Dictionary<string, string>
                {
                    ["Duration"] = expSec.ToString("F4", CultureInfo.InvariantCulture),
                    ["Light"] = "true"
                }, ct).ConfigureAwait(false);

                if (!started)
                {
                    throw new IOException("Alpaca startexposure failed.");
                }

                while (!ct.IsCancellationRequested)
                {
                    bool ready = await GetBoolPropertyAsync(host, port, devNum, "imageready", false, ct).ConfigureAwait(false);
                    if (ready) break;
                    await Task.Delay(15, ct).ConfigureAwait(false);
                }

                var frame = await FetchImageArrayAsync(host, port, devNum, cfg.BitDepth, ct).ConfigureAwait(false);
                if (frame is not null)
                {
                    consecutiveFailures = 0;
                    onFrame(frame);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                if (consecutiveFailures >= 3)
                {
                    StreamFaulted?.Invoke($"ASCOM Alpaca stream fault: {ex.Message}");
                    break;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<AstroFrame?> FetchImageArrayAsync(string host, int port, int devNum, int bitDepth, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"http://{host}:{port}/api/v1/camera/{devNum}/imagearray", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Value", out var val) || val.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int width = val.GetArrayLength();
        if (width <= 0) return null;
        var col0 = val[0];
        if (col0.ValueKind != JsonValueKind.Array) return null;
        int height = col0.GetArrayLength();
        if (height <= 0) return null;

        var firstSample = col0[0];
        int channels = firstSample.ValueKind == JsonValueKind.Array && firstSample.GetArrayLength() >= 3 ? 3 : 1;
        var frame = new AstroFrame(width, height, channels, bitDepth == 8 ? 8 : 16)
        {
            TimestampUtc = DateTime.UtcNow
        };

        int shift = bitDepth <= 8 ? 8 : 0;
        for (int x = 0; x < width; x++)
        {
            var col = val[x];
            for (int y = 0; y < height; y++)
            {
                if (channels == 1)
                {
                    int v = col[y].GetInt32();
                    frame.Data[y * width + x] = (ushort)Math.Clamp(v << shift, 0, 65535);
                }
                else
                {
                    var px = col[y];
                    int dst = (y * width + x) * 3;
                    frame.Data[dst] = (ushort)Math.Clamp(px[0].GetInt32() << shift, 0, 65535);
                    frame.Data[dst + 1] = (ushort)Math.Clamp(px[1].GetInt32() << shift, 0, 65535);
                    frame.Data[dst + 2] = (ushort)Math.Clamp(px[2].GetInt32() << shift, 0, 65535);
                }
            }
        }
        return frame;
    }

    private int NextTxId() => Interlocked.Increment(ref _clientTransactionId);

    private int TryGetIntProperty(string host, int port, int devNum, string prop, int fallback)
    {
        try
        {
            using var resp = _http.GetAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{prop}?ClientID=1&ClientTransactionID={NextTxId()}").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return doc.RootElement.TryGetProperty("Value", out var v) && v.TryGetInt32(out int res) ? res : fallback;
        }
        catch { return fallback; }
    }

    private double TryGetDoubleProperty(string host, int port, int devNum, string prop, double fallback)
    {
        try
        {
            using var resp = _http.GetAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{prop}?ClientID=1&ClientTransactionID={NextTxId()}").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return doc.RootElement.TryGetProperty("Value", out var v) && v.TryGetDouble(out double res) ? res : fallback;
        }
        catch { return fallback; }
    }

    private bool TryGetBoolProperty(string host, int port, int devNum, string prop, bool fallback)
    {
        try
        {
            using var resp = _http.GetAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{prop}?ClientID=1&ClientTransactionID={NextTxId()}").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return doc.RootElement.TryGetProperty("Value", out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;
        }
        catch { return fallback; }
    }

    private async Task<bool> GetBoolPropertyAsync(string host, int port, int devNum, string prop, bool fallback, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{prop}?ClientID=1&ClientTransactionID={NextTxId()}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("Value", out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;
        }
        catch (OperationCanceledException) { throw; }
        catch { return fallback; }
    }

    private bool TryPutForm(string host, int port, int devNum, string action, Dictionary<string, string> fields)
    {
        try
        {
            fields["ClientID"] = "1";
            fields["ClientTransactionID"] = NextTxId().ToString(CultureInfo.InvariantCulture);
            using var content = new FormUrlEncodedContent(fields);
            using var resp = _http.PutAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{action}", content).GetAwaiter().GetResult();
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private async Task<bool> PutFormAsync(string host, int port, int devNum, string action, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["ClientID"] = "1";
        fields["ClientTransactionID"] = NextTxId().ToString(CultureInfo.InvariantCulture);
        using var content = new FormUrlEncodedContent(fields);
        using var resp = await _http.PutAsync($"http://{host}:{port}/api/v1/camera/{devNum}/{action}", content, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static bool TryParseCameraId(string cameraId, out string host, out int port, out int deviceNumber)
    {
        host = "127.0.0.1";
        port = 11111;
        deviceNumber = 0;
        if (!Uri.TryCreate(cameraId, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "alpaca", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        host = uri.Host;
        port = uri.Port > 0 ? uri.Port : 11111;
        string[] segs = uri.AbsolutePath.Trim('/').Split('/');
        if (segs.Length >= 2 && string.Equals(segs[0], "camera", StringComparison.OrdinalIgnoreCase) && int.TryParse(segs[1], out int dev))
        {
            deviceNumber = dev;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        Disconnect();
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
