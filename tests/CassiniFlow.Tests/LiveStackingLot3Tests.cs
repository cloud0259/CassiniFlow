using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CassiniFlow.Application.UseCases;
using CassiniFlow.Desktop.Services;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Serialization;

namespace CassiniFlow.Tests;

public class LiveStackingLot3Tests
{
    private sealed class MockAlpacaHandler : HttpMessageHandler
    {
        public bool Connected { get; private set; }
        public bool CoolerOn { get; private set; }
        public double TargetTempC { get; private set; } = -10.0;
        public bool IsRgb { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath.ToLowerInvariant() ?? string.Empty;
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;

            if (path.EndsWith("/management/v1/configureddevices"))
            {
                return JsonResp("""{"Value":[{"DeviceName":"MockAlpacaCam","DeviceType":"Camera","DeviceNumber":0}]}""");
            }
            if (path.EndsWith("/cameraxsize")) return JsonResp("""{"Value":4}""");
            if (path.EndsWith("/cameraysize")) return JsonResp("""{"Value":2}""");
            if (path.EndsWith("/pixelsizex")) return JsonResp("""{"Value":3.76}""");
            if (path.EndsWith("/sensortype")) return JsonResp(IsRgb ? """{"Value":1}""" : """{"Value":0}""");
            if (path.EndsWith("/cansetccdtemperature")) return JsonResp("""{"Value":true}""");
            if (path.EndsWith("/cooleron"))
            {
                if (request.Method == HttpMethod.Put) CoolerOn = body.Contains("CoolerOn=true", StringComparison.OrdinalIgnoreCase);
                return JsonResp(CoolerOn ? """{"Value":true}""" : """{"Value":false}""");
            }
            if (path.EndsWith("/ccdtemperature")) return JsonResp("""{"Value":-9.8}""");
            if (path.EndsWith("/setccdtemperature"))
            {
                if (request.Method == HttpMethod.Put && body.Contains("SetCCDTemperature="))
                {
                    var val = body.Split("SetCCDTemperature=")[1].Split('&')[0];
                    if (double.TryParse(Uri.UnescapeDataString(val), System.Globalization.CultureInfo.InvariantCulture, out double t))
                        TargetTempC = t;
                }
                return JsonResp($$"""{"Value":{{TargetTempC.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
            }
            if (path.EndsWith("/coolerpower")) return JsonResp("""{"Value":42.0}""");
            if (path.EndsWith("/connected"))
            {
                if (request.Method == HttpMethod.Put) Connected = body.Contains("Connected=true", StringComparison.OrdinalIgnoreCase);
                return JsonResp("""{"Value":true}""");
            }
            if (path.EndsWith("/startexposure") || path.EndsWith("/gain")) return JsonResp("""{"Value":null}""");
            if (path.EndsWith("/imageready")) return JsonResp("""{"Value":true}""");
            if (path.EndsWith("/imagearray"))
            {
                if (IsRgb)
                {
                    return JsonResp("""{"Value":[[[100,50,25],[100,50,25]],[[100,50,25],[100,50,25]],[[100,50,25],[100,50,25]],[[100,50,25],[100,50,25]]]}""");
                }
                return JsonResp("""{"Value":[[100,110],[120,130],[140,150],[160,170]]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResp(string json)
            => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class FaultingReconnectCameraDriver : ICameraDriver
    {
        private int _connectAttempts;
        private int _failuresRemaining;
        private Action<AstroFrame>? _callback;

        public FaultingReconnectCameraDriver(int failuresBeforeSuccess)
        {
            _failuresRemaining = failuresBeforeSuccess;
        }

        public int ConnectAttempts => _connectAttempts;
        public event Action<string>? StreamFaulted;
        public bool IsConnected { get; private set; }
        public CameraDeviceInfo? ConnectedCamera { get; private set; }
        public bool IsStreaming { get; private set; }

        public IReadOnlyList<CameraDeviceInfo> DiscoverCameras() =>
            [new("fault-cam", "Fault Test Cam", 0, 64, 64, false, BayerPattern.Rggb, 16, 3.75, true, false)];

        public bool Connect(string cameraId)
        {
            int attempt = Interlocked.Increment(ref _connectAttempts);
            if (attempt > 1 && _failuresRemaining > 0)
            {
                _failuresRemaining--;
                return false;
            }
            IsConnected = true;
            ConnectedCamera = DiscoverCameras()[0];
            return true;
        }

        public void Disconnect()
        {
            IsStreaming = false;
            IsConnected = false;
            ConnectedCamera = null;
        }

        public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
        {
            _callback = onFrameCaptured;
            IsStreaming = true;
            var f = new AstroFrame(64, 64, 1, 16);
            Array.Fill(f.Data, (ushort)20000);
            _callback(f);
        }

        public void TriggerFault(string reason) => StreamFaulted?.Invoke(reason);
        public void StopVideoStream() => IsStreaming = false;
        public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false) { }
        public void UpdateWhiteBalance(int wbR, int wbB) { }
        public double GetSensorTemperatureCelsius() => 20.0;
        public int GetDroppedFramesCount() => 0;
        public void Dispose() => Disconnect();
    }

    [Fact]
    public void UserSettings_ShowSimulatedCameras_DefaultsToFalse_AndPersists()
    {
        var defaults = new UserSettings();
        Assert.False(defaults.ShowSimulatedCameras);
        Assert.True(defaults.AutoReconnectLiveCamera);
        Assert.Equal("127.0.0.1", defaults.AlpacaHost);
        Assert.Equal(11111, defaults.AlpacaPort);

        string tempFile = Path.Combine(Path.GetTempPath(), $"CassiniFlow_Settings_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new JsonUserSettingsService(tempFile);
            Assert.False(svc.Current.ShowSimulatedCameras);
            svc.UpdateLiveCameraSettings(true, false, "192.168.1.50", 12345);

            var reloaded = new JsonUserSettingsService(tempFile);
            Assert.True(reloaded.Current.ShowSimulatedCameras);
            Assert.False(reloaded.Current.AutoReconnectLiveCamera);
            Assert.Equal("192.168.1.50", reloaded.Current.AlpacaHost);
            Assert.Equal(12345, reloaded.Current.AlpacaPort);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task AscomAlpacaDriver_DiscoversConnectsControlsThermalAndStreamsFrames()
    {
        var handler = new MockAlpacaHandler { IsRgb = true };
        using var driver = new AscomAlpacaCameraDriver("127.0.0.1", 11111, handler);

        var cams = driver.DiscoverCameras();
        Assert.Single(cams);
        Assert.True(cams[0].IsCoolerCam);
        Assert.Equal("alpaca://127.0.0.1:11111/camera/0", cams[0].Id);

        Assert.True(driver.Connect(cams[0].Id));
        Assert.True(handler.Connected);

        driver.SetCoolerEnabled(true);
        driver.SetTargetTemperatureCelsius(-15.0);
        var thermal = driver.GetThermalState();
        Assert.True(thermal.IsSupported);
        Assert.True(thermal.CoolerEnabled);
        Assert.Equal(42.0, thermal.CoolerPowerPercent);

        var tcs = new TaskCompletionSource<AstroFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.StartVideoStream(new CameraStreamConfig { Width = 4, Height = 2, BitDepth = 8, ExposureMs = 5 }, f => tcs.TrySetResult(f));
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        driver.StopVideoStream();

        Assert.Same(tcs.Task, completed);
        var frame = await tcs.Task;
        Assert.Equal(4, frame.Width);
        Assert.Equal(2, frame.Height);
        Assert.Equal(3, frame.Channels);
        Assert.Equal((ushort)(100 << 8), frame.Data[0]);

        driver.Disconnect();
        Assert.False(handler.Connected);
    }

    [Fact]
    public void OptionalNativeSdkDriver_HandlesMissingLibrariesSafely()
    {
        using var driver = new OptionalNativeSdkCameraDriver();
        var cams = driver.DiscoverCameras();
        Assert.Empty(cams);
        Assert.True(driver.CanHandle("p1://cam0"));
        Assert.True(driver.CanHandle("qhy://cam0"));
        Assert.False(driver.Connect("p1://cam0"));
    }

    [Fact]
    public void SyntheticCameraDriver_SupportsThermalControlRamp()
    {
        using var driver = new SyntheticCameraDriver();
        Assert.True(driver.Connect(SyntheticCameraDriver.SimSaturnCameraId));
        driver.SetCoolerEnabled(true);
        driver.SetTargetTemperatureCelsius(-10.0);

        double initial = driver.GetSensorTemperatureCelsius();
        double after = driver.GetSensorTemperatureCelsius();
        var state = driver.GetThermalState();

        Assert.True(state.IsSupported);
        Assert.True(state.CoolerEnabled);
        Assert.True(after < initial);
        Assert.True(state.CoolerPowerPercent > 0);
    }

    [Fact]
    public void JsonLiveCaptureProfileStore_ListsBuiltInsAndPersistsCustomProfiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_Profiles_{Guid.NewGuid():N}");
        try
        {
            var store = new JsonLiveCaptureProfileStore(tempDir);
            var builtIns = store.ListProfiles();
            Assert.True(builtIns.Count >= 4);
            Assert.All(builtIns, p => Assert.True(p.IsBuiltIn));

            store.SaveProfile(new LiveCaptureProfile
            {
                Name = "Mars_Test",
                TargetName = "Mars",
                StreamConfig = new CameraStreamConfig { ExposureMs = 6.5, Gain = 310 }
            });

            var loaded = store.LoadProfile("Mars_Test");
            Assert.NotNull(loaded);
            Assert.False(loaded!.IsBuiltIn);
            Assert.Equal(6.5, loaded.StreamConfig.ExposureMs);
            Assert.True(store.DeleteProfile("Mars_Test"));
            Assert.Null(store.LoadProfile("Mars_Test"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SessionUseCase_AutoReconnectsOnStreamFault_AndRaisesErrorIfExhausted()
    {
        // Cas 1 : échec transitoire -> reconnexion réussie au 2e essai
        using var driverOk = new FaultingReconnectCameraDriver(failuresBeforeSuccess: 1);
        using var corrOk = new OpenCvSurfaceCorrelator();
        using var sessionOk = new LiveStackingSessionUseCase(
            driverOk, corrOk, new LiveSnapshotExporterAdapter(), new SerRecorderFactoryAdapter(), reconnectBaseDelayMs: 15);

        bool errored = false;
        sessionOk.SessionError += _ => errored = true;
        Assert.True(sessionOk.ConnectCamera("fault-cam"));
        sessionOk.StartSession(new CameraStreamConfig { Width = 64, Height = 64 }, new LiveStackingOptions { AutoReconnectCamera = true });

        driverOk.TriggerFault("USB drop");
        await Task.Delay(350);
        Assert.False(errored);
        Assert.True(driverOk.ConnectAttempts >= 3);
        Assert.True(sessionOk.IsRunning);
        sessionOk.StopSession();

        // Cas 2 : échecs permanents -> SessionError déclenchée après épuisement
        using var driverFail = new FaultingReconnectCameraDriver(failuresBeforeSuccess: 10);
        using var corrFail = new OpenCvSurfaceCorrelator();
        using var sessionFail = new LiveStackingSessionUseCase(
            driverFail, corrFail, new LiveSnapshotExporterAdapter(), new SerRecorderFactoryAdapter(), reconnectBaseDelayMs: 10);

        var errTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionFail.SessionError += msg => errTcs.TrySetResult(msg);
        Assert.True(sessionFail.ConnectCamera("fault-cam"));
        sessionFail.StartSession(new CameraStreamConfig { Width = 64, Height = 64 }, new LiveStackingOptions { AutoReconnectCamera = true });

        driverFail.TriggerFault("Permanent disconnect");
        var finished = await Task.WhenAny(errTcs.Task, Task.Delay(3000));
        Assert.Same(errTcs.Task, finished);
    }

    [Fact]
    public void Lot3_Locales_SettingsAndLiveStacking_HaveFullParity()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        using var frDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "fr.json")));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "en.json")));

        foreach (string section in new[] { "LiveStacking", "Settings" })
        {
            var frKeys = frDoc.RootElement.GetProperty(section).EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var enKeys = enDoc.RootElement.GetProperty(section).EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.True(frKeys.SetEquals(enKeys), $"Section {section} mismatch");
        }
    }
}
