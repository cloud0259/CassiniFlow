using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CassiniFlow.Application.UseCases;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CassiniFlow.Tests;

public sealed class LiveStackingLot4Tests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Requests { get; } = new();

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri?.PathAndQuery}");
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class FakeLiveStackingForSequence : ILiveStackingUseCase
    {
        public List<SerCaptureOptions> CapturedOptions { get; } = new();

#pragma warning disable CS0067
        public event Action<AstroFrame, LiveStackingTelemetry>? FrameStacked;
        public event Action<LiveDisplayOutput>? DisplayUpdated;
        public event Action<string>? SessionError;
        public event Action<SerRecordingStatus>? SerStatusChanged;
        public event Action<LiveCalibrationProgress>? CalibrationProgressChanged;
#pragma warning restore CS0067

        public ILocalVideoPlaybackControl? LocalVideoControl => null;
        public ICameraThermalControl? ThermalControl => null;
        public bool IsConnected => false;
        public bool IsRunning => false;
        public bool IsRecordingSer => false;
        public bool IsStackingPaused => false;
        public LiveCalibrationMode CalibrationCaptureMode => LiveCalibrationMode.None;
        public bool HasMasterDark => false;
        public bool HasMasterFlat => false;
        public bool HasGhostFrame => false;
        public CameraDeviceInfo? ConnectedCamera => null;

        public IReadOnlyList<CameraDeviceInfo> DiscoverCameras() => Array.Empty<CameraDeviceInfo>();
        public bool ConnectCamera(string cameraId) => false;
        public void DisconnectCamera() { }
        public void StartSession(CameraStreamConfig streamConfig, LiveStackingOptions stackingOptions) { }
        public void StopSession() { }
        public void ResetStack() { }
        public void UpdateStackingOptions(LiveStackingOptions options) { }
        public void UpdateCameraControls(double exposureMs, int gain, int offset, int wbR, int wbB, bool autoExp = false, bool autoGain = false) { }
        public LiveSnapshotResult TakeSnapshot(string outputDirectory, string filePrefix = "LiveStack", bool preferFitsOverTiff = true, bool exportSharpened16Bit = false)
            => throw new NotImplementedException();
        public string StartBackgroundSerRecording(string outputDirectory, string filePrefix = "Capture") => string.Empty;
        public string? StopBackgroundSerRecording() => null;
        public void SetStackingPaused(bool paused) { }
        public Task StartLiveDarkCaptureAsync(int frameCount) => Task.CompletedTask;
        public Task StartLiveFlatCaptureAsync(int frameCount) => Task.CompletedTask;
        public void CancelLiveCalibrationCapture() { }
        public void ClearLiveMasterDark() { }
        public void ClearLiveMasterFlat() { }
        public AutoStretchResult ComputeAndApplyAutoStretch() => throw new NotImplementedException();
        public AutoWhiteBalanceResult ComputeAndApplyAutoWhiteBalance(AutoWhiteBalanceMode? mode = null) => throw new NotImplementedException();
        public void ResetDisplayHistogramAndWb() { }
        public void ResetFocusAssistantPeak() { }
        public void ResetSeeingMonitor() { }
        public bool CaptureCurrentAsGhostFrame() => false;
        public void ClearGhostFrame() { }
        public void ResetDriftGraph() { }
        public Task EmergencySaveAsync() => Task.CompletedTask;
        public void EmergencySave() { }
        public void Dispose() { }

        public Task<IReadOnlyList<string>> StartAdvancedSerRecordingAsync(SerCaptureOptions options, CancellationToken cancellationToken = default)
        {
            CapturedOptions.Add(options);
            return Task.FromResult<IReadOnlyList<string>>([$"{options.FilePrefix}_001.ser"]);
        }
    }

    [Fact]
    public void FeatureTrackingController_RespectsDeadbandAndComputesProportionalPulses()
    {
        var cfg = new FeatureTrackingConfig(IsEnabled: true, DeadbandPixels: 1.5, Aggressiveness: 1.0, MillisecondsPerPixel: 50, MaxPulseMs: 400);

        Assert.Null(FeatureTrackingController.ComputePulse(1.0, -1.4, cfg));

        FeatureTrackingPulse? pulse = FeatureTrackingController.ComputePulse(4.0, -10.0, cfg);
        Assert.NotNull(pulse);
        Assert.Equal(GuideDirection.East, pulse!.RaDirection);
        Assert.Equal(200, pulse.RaDurationMs);
        Assert.Equal(GuideDirection.South, pulse.DecDirection);
        Assert.Equal(400, pulse.DecDurationMs);
    }

    [Fact]
    public void AutofocusVCurveFitter_FindsParabolicVertex()
    {
        // Peak at 12500
        var samples = Enumerable.Range(0, 7)
            .Select(i => 12200 + i * 100)
            .Select(pos => new AutofocusSample(pos, 100.0 - 0.0005 * Math.Pow(pos - 12500, 2)))
            .ToArray();

        (int bestPos, double predicted, double r2) = AutofocusVCurveFitter.FitBestFocus(samples);

        Assert.InRange(bestPos, 12495, 12505);
        Assert.True(predicted > 99.0);
        Assert.True(r2 > 0.99);
    }

    [Fact]
    public void MosaicGridPlanner_BuildsSerpentineGrid()
    {
        var grid = MosaicGridPlanner.BuildGrid(new MosaicGridConfig(10.0, 20.0, Columns: 3, Rows: 2, OverlapPercent: 20));
        Assert.Equal(6, grid.Count);
        Assert.Equal((0, 0), (grid[0].Row, grid[0].Column));
        Assert.Equal((0, 2), (grid[2].Row, grid[2].Column));
        Assert.Equal((1, 2), (grid[3].Row, grid[3].Column));
        Assert.Equal((1, 0), (grid[5].Row, grid[5].Column));
    }

    [Fact]
    public async Task CompositeHardwareDrivers_HideSimulatedDevicesWhenDisabled()
    {
        var mount = new CompositeMountDriver([new SimulatedMountDriver()]);
        var focuser = new CompositeFocuserDriver([new SimulatedFocuserDriver()]);
        var wheel = new CompositeFilterWheelDriver([new SimulatedFilterWheelDriver()]);

        Assert.Empty(await mount.DiscoverAsync(includeSimulated: false));
        Assert.Empty(await focuser.DiscoverAsync(includeSimulated: false));
        Assert.Empty(await wheel.DiscoverAsync(includeSimulated: false));

        var mounts = await mount.DiscoverAsync(includeSimulated: true);
        var focusers = await focuser.DiscoverAsync(includeSimulated: true);
        var wheels = await wheel.DiscoverAsync(includeSimulated: true);

        Assert.Single(mounts);
        Assert.Single(focusers);
        Assert.Single(wheels);

        MountStatus ms = await mount.ConnectAsync(mounts[0].Id);
        Assert.True(ms.IsConnected);

        await focuser.ConnectAsync(focusers[0].Id);
        await focuser.MoveToAsync(14000);
        Assert.Equal(14000, (await focuser.GetStatusAsync()).Position);

        await wheel.ConnectAsync(wheels[0].Id);
        await wheel.SelectSlotAsync(2);
        Assert.Equal("G", (await wheel.GetStatusAsync()).CurrentFilterName);
    }

    [Fact]
    public async Task AscomAlpacaHardwareDrivers_DiscoverAndOperateViaRest()
    {
        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/management/v1/configureddevices", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """
                {
                  "Value": [
                    { "DeviceType": "Telescope", "DeviceNumber": 0, "DeviceName": "EQ6-R" },
                    { "DeviceType": "Focuser", "DeviceNumber": 0, "DeviceName": "EAF" },
                    { "DeviceType": "FilterWheel", "DeviceNumber": 0, "DeviceName": "EFW" }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }

            if (path.EndsWith("/names", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Value":["L","R","G","B"],"ErrorNumber":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"Value":1,"ErrorNumber":0}""", Encoding.UTF8, "application/json")
            };
        });

        using var mount = new AscomAlpacaMountDriver("127.0.0.1", 11111, handler);
        using var focuser = new AscomAlpacaFocuserDriver("127.0.0.1", 11111, handler);
        using var wheel = new AscomAlpacaFilterWheelDriver("127.0.0.1", 11111, handler);

        var mounts = await mount.DiscoverAsync(includeSimulated: false);
        var focusers = await focuser.DiscoverAsync(includeSimulated: false);
        var wheels = await wheel.DiscoverAsync(includeSimulated: false);

        Assert.Single(mounts);
        Assert.Single(focusers);
        Assert.Single(wheels);

        await mount.ConnectAsync(mounts[0].Id);
        await mount.PulseGuideAsync(GuideDirection.North, 150);

        await focuser.ConnectAsync(focusers[0].Id);
        await focuser.MoveToAsync(1500);

        await wheel.ConnectAsync(wheels[0].Id);
        await wheel.SelectSlotAsync(3);

        Assert.Contains(handler.Requests, r => r.Contains("pulseguide", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.Requests, r => r.Contains("focuser/0/move", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.Requests, r => r.Contains("filterwheel/0/position", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ObservatoryAutomationUseCase_RunsAutofocusAndPlanetarySequence()
    {
        var mount = new SimulatedMountDriver();
        var focuser = new SimulatedFocuserDriver();
        var wheel = new SimulatedFilterWheelDriver();
        var fakeLive = new FakeLiveStackingForSequence();

        var useCase = new ObservatoryAutomationUseCase(mount, focuser, wheel, fakeLive);
        await useCase.ConnectFocuserAsync(SimulatedFocuserDriver.SimulatedId);
        await useCase.ConnectFilterWheelAsync(SimulatedFilterWheelDriver.SimulatedId);

        AutofocusResult afResult = await useCase.RunAutofocusVCurveAsync(
            new AutofocusConfig(StepRange: 300, StepCount: 7, SettleMs: 0, SamplesPerStep: 1),
            async ct =>
            {
                FocuserStatus s = await useCase.GetFocuserStatusAsync(ct);
                return 100.0 - 0.0005 * Math.Pow(s.Position - 12560, 2);
            });

        Assert.True(afResult.Success);
        Assert.InRange(afResult.BestPosition, 12550, 12570);
        Assert.Equal(afResult.BestPosition, (await useCase.GetFocuserStatusAsync()).Position);

        var files = await useCase.RunPlanetarySequenceAsync(
            [
                new PlanetarySequenceStep(1, "R", 10),
                new PlanetarySequenceStep(2, "G", 10),
                new PlanetarySequenceStep(3, "B", 10)
            ],
            new SerCaptureOptions { OutputDirectory = Path.GetTempPath(), FilePrefix = "Jupiter" });

        Assert.Equal(3, files.Count);
        Assert.Equal("B", (await useCase.GetFilterWheelStatusAsync()).CurrentFilterName);
        Assert.Contains("Jupiter_R", fakeLive.CapturedOptions[0].FilePrefix);
        Assert.Contains("Jupiter_G", fakeLive.CapturedOptions[1].FilePrefix);
        Assert.Contains("Jupiter_B", fakeLive.CapturedOptions[2].FilePrefix);
    }

    [Fact]
    public void LocaleFiles_HaveCompleteParityForLot4Keys()
    {
        string frPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CassiniFlow.Domain", "Localization", "Languages", "fr.json");
        string enPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CassiniFlow.Domain", "Localization", "Languages", "en.json");
        if (!File.Exists(frPath))
        {
            frPath = @"e:\CassiniFlow\src\CassiniFlow.Domain\Localization\Languages\fr.json";
            enPath = @"e:\CassiniFlow\src\CassiniFlow.Domain\Localization\Languages\en.json";
        }

        using var frDoc = JsonDocument.Parse(File.ReadAllText(frPath));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(enPath));

        var frKeys = frDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet();
        var enKeys = enDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet();

        Assert.Equal(frKeys, enKeys);
        Assert.Contains("TabHardware", frKeys);
        Assert.Contains("PlanetarySequenceTitle", frKeys);
        Assert.Contains("MosaicPlannerTitle", frKeys);
    }

    [Fact]
    public void ServiceProvider_ResolvesHardwareCompositesAndAutomationWithoutCircularDependency()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILiveStackingUseCase, FakeLiveStackingForSequence>();

        services.AddSingleton<AscomAlpacaMountDriver>();
        services.AddSingleton<SimulatedMountDriver>();
        services.AddSingleton<IMountDriver>(sp => new CompositeMountDriver(
        [
            sp.GetRequiredService<AscomAlpacaMountDriver>(),
            sp.GetRequiredService<SimulatedMountDriver>()
        ]));

        services.AddSingleton<AscomAlpacaFocuserDriver>();
        services.AddSingleton<SimulatedFocuserDriver>();
        services.AddSingleton<IFocuserDriver>(sp => new CompositeFocuserDriver(
        [
            sp.GetRequiredService<AscomAlpacaFocuserDriver>(),
            sp.GetRequiredService<SimulatedFocuserDriver>()
        ]));

        services.AddSingleton<ZwoEfwFilterWheelDriver>();
        services.AddSingleton<AscomAlpacaFilterWheelDriver>();
        services.AddSingleton<SimulatedFilterWheelDriver>();
        services.AddSingleton<IFilterWheelDriver>(sp => new CompositeFilterWheelDriver(
        [
            sp.GetRequiredService<ZwoEfwFilterWheelDriver>(),
            sp.GetRequiredService<AscomAlpacaFilterWheelDriver>(),
            sp.GetRequiredService<SimulatedFilterWheelDriver>()
        ]));

        services.AddSingleton<IObservatoryAutomationUseCase, ObservatoryAutomationUseCase>();

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.IsType<CompositeMountDriver>(provider.GetRequiredService<IMountDriver>());
        Assert.IsType<CompositeFocuserDriver>(provider.GetRequiredService<IFocuserDriver>());
        Assert.IsType<CompositeFilterWheelDriver>(provider.GetRequiredService<IFilterWheelDriver>());
        Assert.IsType<ObservatoryAutomationUseCase>(provider.GetRequiredService<IObservatoryAutomationUseCase>());
    }

    [Fact]
    public void AllAxamlTranslationKeys_ExistInBothFrenchAndEnglishLocales()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (!Directory.Exists(Path.Combine(repoRoot, "src")))
        {
            repoRoot = @"e:\CassiniFlow";
        }

        string frPath = Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "fr.json");
        string enPath = Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "en.json");
        using var frDoc = JsonDocument.Parse(File.ReadAllText(frPath));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(enPath));

        static bool HasPath(JsonElement root, string dottedKey)
        {
            JsonElement current = root;
            foreach (string part in dottedKey.Split('.'))
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out JsonElement next))
                {
                    return false;
                }
                current = next;
            }
            return current.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(current.GetString());
        }

        string desktopDir = Path.Combine(repoRoot, "src", "CassiniFlow.Desktop");
        var regex = new System.Text.RegularExpressions.Regex(@"\{loc:Tr\s+([A-Za-z0-9_.]+)\}");
        var missing = new List<string>();

        foreach (string axamlFile in Directory.EnumerateFiles(desktopDir, "*.axaml", SearchOption.AllDirectories))
        {
            string content = File.ReadAllText(axamlFile);
            foreach (System.Text.RegularExpressions.Match match in regex.Matches(content))
            {
                string key = match.Groups[1].Value;
                if (!HasPath(frDoc.RootElement, key))
                {
                    missing.Add($"fr.json missing '{key}' (from {Path.GetFileName(axamlFile)})");
                }
                if (!HasPath(enDoc.RootElement, key))
                {
                    missing.Add($"en.json missing '{key}' (from {Path.GetFileName(axamlFile)})");
                }
            }
        }

        Assert.Empty(missing);
    }
}
