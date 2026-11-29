using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Shared lightweight ASCOM Alpaca REST client with short non-blocking timeout (800 ms)
/// and zero-throw discovery when no Alpaca server is reachable.
/// </summary>
internal sealed class AlpacaHardwareClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private int _clientTransactionId;

    public string Host { get; private set; }
    public int Port { get; private set; }

    public AlpacaHardwareClient(string host = "127.0.0.1", int port = 11111, HttpMessageHandler? httpMessageHandler = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        Port = Math.Clamp(port, 1, 65535);
        _ownsHttpClient = httpMessageHandler is null;
        _http = httpMessageHandler is null
            ? new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromMilliseconds(250) })
            : new HttpClient(httpMessageHandler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMilliseconds(450);
    }

    public void ConfigureEndpoint(string host, int port)
    {
        if (!string.IsNullOrWhiteSpace(host))
        {
            Host = host.Trim();
        }

        if (port is > 0 and <= 65535)
        {
            Port = port;
        }
    }

    public string BaseUrl => $"http://{Host}:{Port}";

    public async Task<IReadOnlyList<(int DeviceNumber, string Name)>> DiscoverDevicesAsync(
        string deviceType,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/management/v1/configureddevices", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<(int, string)>();
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("Value", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<(int, string)>();
            }

            var list = new List<(int, string)>();
            foreach (var item in value.EnumerateArray())
            {
                string? type = item.TryGetProperty("DeviceType", out var dt) ? dt.GetString() : null;
                if (!string.Equals(type, deviceType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int devNum = item.TryGetProperty("DeviceNumber", out var dn) && dn.TryGetInt32(out int parsed) ? parsed : 0;
                string name = item.TryGetProperty("DeviceName", out var dname) && !string.IsNullOrWhiteSpace(dname.GetString())
                    ? dname.GetString()!
                    : $"Alpaca {deviceType} #{devNum}";
                list.Add((devNum, name));
            }

            return list;
        }
        catch
        {
            return Array.Empty<(int, string)>();
        }
    }

    public async Task<JsonElement?> GetValueAsync(string deviceType, int deviceNumber, string property, CancellationToken cancellationToken)
    {
        try
        {
            int tx = Interlocked.Increment(ref _clientTransactionId);
            string url = $"{BaseUrl}/api/v1/{deviceType}/{deviceNumber}/{property}?ClientID=42&ClientTransactionID={tx}";
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("ErrorNumber", out var err) && err.TryGetInt32(out int errCode) && errCode != 0)
            {
                return null;
            }

            return doc.RootElement.TryGetProperty("Value", out var val) ? val.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> PutAsync(
        string deviceType,
        int deviceNumber,
        string action,
        IEnumerable<KeyValuePair<string, string>> parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            int tx = Interlocked.Increment(ref _clientTransactionId);
            var form = new List<KeyValuePair<string, string>>(parameters)
            {
                new("ClientID", "42"),
                new("ClientTransactionID", tx.ToString(CultureInfo.InvariantCulture))
            };
            using var content = new FormUrlEncodedContent(form);
            string url = $"{BaseUrl}/api/v1/{deviceType}/{deviceNumber}/{action}";
            using var response = await _http.PutAsync(url, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("ErrorNumber", out var err) && err.TryGetInt32(out int errCode) && errCode != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseDeviceNumber(string id, string prefix, out int deviceNumber)
    {
        deviceNumber = 0;
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return int.TryParse(id[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out deviceNumber);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}

/// <summary>
/// ASCOM Alpaca REST adapter for telescope mounts (<see cref="IMountDriver"/>).
/// </summary>
public sealed class AscomAlpacaMountDriver : IMountDriver, IDisposable
{
    private const string IdPrefix = "alpaca-telescope:";
    private readonly AlpacaHardwareClient _client;
    private int? _connectedDeviceNumber;

    public AscomAlpacaMountDriver()
        : this("127.0.0.1", 11111, null)
    {
    }

    public AscomAlpacaMountDriver(string host, int port, HttpMessageHandler? httpMessageHandler = null)
    {
        _client = new AlpacaHardwareClient(host, port, httpMessageHandler);
    }

    public void ConfigureEndpoint(string host, int port) => _client.ConfigureEndpoint(host, port);

    public async Task<IReadOnlyList<MountDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        var devices = await _client.DiscoverDevicesAsync("Telescope", cancellationToken).ConfigureAwait(false);
        return devices
            .Select(d => new MountDescriptor(
                $"{IdPrefix}{d.DeviceNumber}",
                $"{d.Name} (Alpaca)",
                "ASCOM Alpaca",
                IsSimulated: false,
                CanPulseGuide: true,
                CanSlew: true))
            .ToArray();
    }

    public async Task<MountStatus> ConnectAsync(string mountId, CancellationToken cancellationToken = default)
    {
        if (!AlpacaHardwareClient.TryParseDeviceNumber(mountId, IdPrefix, out int devNum))
        {
            throw new InvalidOperationException($"Unsupported mount id '{mountId}'.");
        }

        bool ok = await _client.PutAsync("telescope", devNum, "connected", [new("Connected", "true")], cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return new MountStatus(false, 0, 0, false, false, false, "Connection refused or Alpaca error.");
        }

        _connectedDeviceNumber = devNum;
        return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is int devNum)
        {
            await _client.PutAsync("telescope", devNum, "connected", [new("Connected", "false")], cancellationToken).ConfigureAwait(false);
            _connectedDeviceNumber = null;
        }
    }

    public async Task<MountStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return new MountStatus(false, 0, 0, false, false, false);
        }

        var raTask = _client.GetValueAsync("telescope", devNum, "rightascension", cancellationToken);
        var decTask = _client.GetValueAsync("telescope", devNum, "declination", cancellationToken);
        var trackTask = _client.GetValueAsync("telescope", devNum, "tracking", cancellationToken);
        var slewTask = _client.GetValueAsync("telescope", devNum, "slewing", cancellationToken);
        var guideTask = _client.GetValueAsync("telescope", devNum, "ispulseguiding", cancellationToken);

        await Task.WhenAll(raTask, decTask, trackTask, slewTask, guideTask).ConfigureAwait(false);

        double ra = raTask.Result is { ValueKind: JsonValueKind.Number } r ? r.GetDouble() : 0.0;
        double dec = decTask.Result is { ValueKind: JsonValueKind.Number } d ? d.GetDouble() : 0.0;
        bool tracking = trackTask.Result is { ValueKind: JsonValueKind.True };
        bool slewing = slewTask.Result is { ValueKind: JsonValueKind.True };
        bool guiding = guideTask.Result is { ValueKind: JsonValueKind.True };

        return new MountStatus(true, ra, dec, tracking, slewing, guiding);
    }

    public async Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return;
        }

        int alpacaDir = (int)direction;
        int clamped = Math.Clamp(durationMs, 1, 5000);
        await _client.PutAsync(
            "telescope",
            devNum,
            "pulseguide",
            [
                new("Direction", alpacaDir.ToString(CultureInfo.InvariantCulture)),
                new("Duration", clamped.ToString(CultureInfo.InvariantCulture))
            ],
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SlewToAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return;
        }

        await _client.PutAsync(
            "telescope",
            devNum,
            "slewtocoordinatesasync",
            [
                new("RightAscension", raHours.ToString(CultureInfo.InvariantCulture)),
                new("Declination", decDegrees.ToString(CultureInfo.InvariantCulture))
            ],
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// ASCOM Alpaca REST adapter for motorized focusers (<see cref="IFocuserDriver"/>).
/// </summary>
public sealed class AscomAlpacaFocuserDriver : IFocuserDriver, IDisposable
{
    private const string IdPrefix = "alpaca-focuser:";
    private readonly AlpacaHardwareClient _client;
    private int? _connectedDeviceNumber;
    private int _maxStep = 50000;

    public AscomAlpacaFocuserDriver()
        : this("127.0.0.1", 11111, null)
    {
    }

    public AscomAlpacaFocuserDriver(string host, int port, HttpMessageHandler? httpMessageHandler = null)
    {
        _client = new AlpacaHardwareClient(host, port, httpMessageHandler);
    }

    public void ConfigureEndpoint(string host, int port) => _client.ConfigureEndpoint(host, port);

    public async Task<IReadOnlyList<FocuserDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        var devices = await _client.DiscoverDevicesAsync("Focuser", cancellationToken).ConfigureAwait(false);
        return devices
            .Select(d => new FocuserDescriptor(
                $"{IdPrefix}{d.DeviceNumber}",
                $"{d.Name} (Alpaca)",
                "ASCOM Alpaca",
                IsSimulated: false))
            .ToArray();
    }

    public async Task<FocuserStatus> ConnectAsync(string focuserId, CancellationToken cancellationToken = default)
    {
        if (!AlpacaHardwareClient.TryParseDeviceNumber(focuserId, IdPrefix, out int devNum))
        {
            throw new InvalidOperationException($"Unsupported focuser id '{focuserId}'.");
        }

        bool ok = await _client.PutAsync("focuser", devNum, "connected", [new("Connected", "true")], cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return new FocuserStatus(false, 0, _maxStep, false);
        }

        _connectedDeviceNumber = devNum;
        var maxStepVal = await _client.GetValueAsync("focuser", devNum, "maxstep", cancellationToken).ConfigureAwait(false);
        if (maxStepVal is { ValueKind: JsonValueKind.Number } m && m.TryGetInt32(out int parsedMax) && parsedMax > 0)
        {
            _maxStep = parsedMax;
        }

        return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is int devNum)
        {
            await _client.PutAsync("focuser", devNum, "connected", [new("Connected", "false")], cancellationToken).ConfigureAwait(false);
            _connectedDeviceNumber = null;
        }
    }

    public async Task<FocuserStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return new FocuserStatus(false, 0, _maxStep, false);
        }

        var posTask = _client.GetValueAsync("focuser", devNum, "position", cancellationToken);
        var movingTask = _client.GetValueAsync("focuser", devNum, "ismoving", cancellationToken);
        var tempTask = _client.GetValueAsync("focuser", devNum, "temperature", cancellationToken);
        await Task.WhenAll(posTask, movingTask, tempTask).ConfigureAwait(false);

        int pos = posTask.Result is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out int parsedPos) ? parsedPos : 0;
        bool moving = movingTask.Result is { ValueKind: JsonValueKind.True };
        double? temp = tempTask.Result is { ValueKind: JsonValueKind.Number } t ? t.GetDouble() : null;
        return new FocuserStatus(true, pos, _maxStep, moving, temp);
    }

    public async Task MoveToAsync(int targetPosition, CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return;
        }

        int clamped = Math.Clamp(targetPosition, 0, _maxStep);
        await _client.PutAsync(
            "focuser",
            devNum,
            "move",
            [new("Position", clamped.ToString(CultureInfo.InvariantCulture))],
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// ASCOM Alpaca REST adapter for motorized filter wheels (<see cref="IFilterWheelDriver"/>).
/// </summary>
public sealed class AscomAlpacaFilterWheelDriver : IFilterWheelDriver, IDisposable
{
    private const string IdPrefix = "alpaca-filterwheel:";
    private readonly AlpacaHardwareClient _client;
    private int? _connectedDeviceNumber;
    private IReadOnlyList<string> _filterNames = ["L", "R", "G", "B"];

    public AscomAlpacaFilterWheelDriver()
        : this("127.0.0.1", 11111, null)
    {
    }

    public AscomAlpacaFilterWheelDriver(string host, int port, HttpMessageHandler? httpMessageHandler = null)
    {
        _client = new AlpacaHardwareClient(host, port, httpMessageHandler);
    }

    public void ConfigureEndpoint(string host, int port) => _client.ConfigureEndpoint(host, port);

    public async Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        var devices = await _client.DiscoverDevicesAsync("FilterWheel", cancellationToken).ConfigureAwait(false);
        return devices
            .Select(d => new FilterWheelDescriptor(
                $"{IdPrefix}{d.DeviceNumber}",
                $"{d.Name} (Alpaca)",
                "ASCOM Alpaca",
                _filterNames,
                IsSimulated: false))
            .ToArray();
    }

    public async Task<FilterWheelStatus> ConnectAsync(string wheelId, CancellationToken cancellationToken = default)
    {
        if (!AlpacaHardwareClient.TryParseDeviceNumber(wheelId, IdPrefix, out int devNum))
        {
            throw new InvalidOperationException($"Unsupported filter wheel id '{wheelId}'.");
        }

        bool ok = await _client.PutAsync("filterwheel", devNum, "connected", [new("Connected", "true")], cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return new FilterWheelStatus(false, 0, _filterNames[0], _filterNames, false);
        }

        _connectedDeviceNumber = devNum;

        var namesVal = await _client.GetValueAsync("filterwheel", devNum, "names", cancellationToken).ConfigureAwait(false);
        if (namesVal is { ValueKind: JsonValueKind.Array } arr)
        {
            var names = arr.EnumerateArray()
                .Select((x, idx) => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())
                    ? x.GetString()!
                    : $"Filter {idx + 1}")
                .ToArray();
            if (names.Length > 0)
            {
                _filterNames = names;
            }
        }

        return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is int devNum)
        {
            await _client.PutAsync("filterwheel", devNum, "connected", [new("Connected", "false")], cancellationToken).ConfigureAwait(false);
            _connectedDeviceNumber = null;
        }
    }

    public async Task<FilterWheelStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return new FilterWheelStatus(false, 0, _filterNames[0], _filterNames, false);
        }

        var posVal = await _client.GetValueAsync("filterwheel", devNum, "position", cancellationToken).ConfigureAwait(false);
        int slot = posVal is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out int parsed) ? parsed : 0;
        bool isMoving = slot < 0;
        int safeSlot = slot >= 0 && slot < _filterNames.Count ? slot : 0;
        return new FilterWheelStatus(true, safeSlot, _filterNames[safeSlot], _filterNames, isMoving);
    }

    public async Task SelectSlotAsync(int slotIndex, CancellationToken cancellationToken = default)
    {
        if (_connectedDeviceNumber is not int devNum)
        {
            return;
        }

        int clamped = Math.Clamp(slotIndex, 0, Math.Max(0, _filterNames.Count - 1));
        await _client.PutAsync(
            "filterwheel",
            devNum,
            "position",
            [new("Position", clamped.ToString(CultureInfo.InvariantCulture))],
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();
}
