using System.Text.Json;
using CassiniFlow.Application.UseCases;
using CassiniFlow.Desktop.Controls;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Factories;

namespace CassiniFlow.Tests;

public class LiveStackingLot2Tests
{
    private static AstroFrame CreatePlanetFrame(int w = 160, int h = 160, int cx = 80, int cy = 80)
    {
        var f = new AstroFrame(w, h, 3, 16);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                int idx = (y * w + x) * 3;
                if (d < 18)
                {
                    f.Data[idx] = 45000;
                    f.Data[idx + 1] = 30000;
                    f.Data[idx + 2] = 15000;
                }
                else
                {
                    f.Data[idx] = 200;
                    f.Data[idx + 1] = 200;
                    f.Data[idx + 2] = 200;
                }
            }
        }
        return f;
    }

    private static AstroFrame CreateDefocusedStar(int w = 128, int h = 128, double outerCx = 64, double outerCy = 64, double holeCx = 64, double holeCy = 64)
    {
        var f = new AstroFrame(w, h, 1, 16);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double dOuter = Math.Sqrt((x - outerCx) * (x - outerCx) + (y - outerCy) * (y - outerCy));
                double dHole = Math.Sqrt((x - holeCx) * (x - holeCx) + (y - holeCy) * (y - holeCy));
                ushort v = 200;
                if (dOuter <= 28 && dHole >= 8)
                {
                    v = 45000;
                }
                f.Data[y * w + x] = v;
            }
        }
        return f;
    }

    [Fact]
    public void SoftwareRoiCrop_PreservesBayerParity_And_PixelReadoutSamplesAccurately()
    {
        var bayer = new AstroFrame(100, 100, 1, 16) { IsBayerRaw = true, BayerPattern = BayerPattern.Rggb };
        var cropped = LiveDisplayFxProcessor.ApplySoftwareRoiCrop(bayer, 11, 13, 41, 41);
        Assert.True(cropped.IsBayerRaw);
        Assert.Equal(40, cropped.Width);
        Assert.Equal(40, cropped.Height);

        var rgb = CreatePlanetFrame(64, 64, 32, 32);
        var center = LiveDisplayFxProcessor.SamplePixelReadout(rgb, 32, 32);
        Assert.True(center.IsColor);
        Assert.Equal(45000, center.R16);
        Assert.Equal(30000, center.G16);
        Assert.Equal(15000, center.B16);
        Assert.True(center.Mean3x3Percent > 40.0);

        var clamped = LiveDisplayFxProcessor.SamplePixelReadout(rgb, -10, 999);
        Assert.Equal(0, clamped.X);
        Assert.Equal(63, clamped.Y);
    }

    [Fact]
    public void DisplayFxProcessor_AppliesAllChannelModesNegativeFlipRotationAndGhost_NonDestructively()
    {
        var src = new AstroFrame(24, 16, 3, 16);
        src.Data[0] = 40000;
        src.Data[1] = 20000;
        src.Data[2] = 10000;
        ushort[] snapshot = (ushort[])src.Data.Clone();

        foreach (LiveChannelDisplayMode mode in Enum.GetValues<LiveChannelDisplayMode>())
        {
            var res = LiveDisplayFxProcessor.ApplyDisplayFx(src, new LiveDisplayFxSettings { ChannelMode = mode });
            if (mode == LiveChannelDisplayMode.RedOnly)
            {
                Assert.Equal(40000, res.Data[0]);
                Assert.Equal(0, res.Data[1]);
                Assert.Equal(0, res.Data[2]);
            }
            else if (mode == LiveChannelDisplayMode.GreenAsMono)
            {
                Assert.Equal(20000, res.Data[0]);
                Assert.Equal(20000, res.Data[1]);
                Assert.Equal(20000, res.Data[2]);
            }
        }

        var neg = LiveDisplayFxProcessor.ApplyDisplayFx(src, new LiveDisplayFxSettings { InvertNegative = true });
        Assert.Equal((ushort)(65535 - 40000), neg.Data[0]);

        var rot90 = LiveDisplayFxProcessor.ApplyDisplayFx(src, new LiveDisplayFxSettings { Rotation = LiveDisplayRotation.Rotate90, FlipHorizontal = true, FlipVertical = true });
        Assert.Equal(16, rot90.Width);
        Assert.Equal(24, rot90.Height);

        var ghost = new AstroFrame(12, 8, 1, 16);
        Array.Fill(ghost.Data, (ushort)60000);
        var blended = LiveDisplayFxProcessor.ApplyDisplayFx(src, new LiveDisplayFxSettings { EnableGhostOverlay = true, GhostOpacityPercent = 50 }, ghost);
        Assert.True(blended.Data[(8 * 24 + 12) * 3] > 25000);

        Assert.Equal(snapshot, src.Data);
    }

    [Fact]
    public void CollimationAnalyzer_DistinguishesConcentricFromMisalignedStar()
    {
        var aligned = CreateDefocusedStar(outerCx: 64, outerCy: 64, holeCx: 64, holeCy: 64);
        var mAligned = LiveCollimationAnalyzer.Measure(aligned);
        Assert.True(mAligned.IsValid);
        Assert.True(mAligned.ScorePercent >= 90.0);

        var skewed = CreateDefocusedStar(outerCx: 64, outerCy: 64, holeCx: 71, holeCy: 64);
        var mSkewed = LiveCollimationAnalyzer.Measure(skewed);
        Assert.True(mSkewed.IsValid);
        Assert.True(mSkewed.ConcentricityErrorPx > mAligned.ConcentricityErrorPx);
        Assert.True(mSkewed.ScorePercent < mAligned.ScorePercent);
    }

    [Fact]
    public void Engine_AutoRoiTracking_And_DriftTracker_TrackDriftingPlanet()
    {
        using var correlator = new OpenCvSurfaceCorrelator();
        using var engine = new LiveStackingEngine(correlator);
        var opts = new LiveStackingOptions
        {
            RollingBufferSize = 20,
            EnableQualityGate = false,
            EnableDriftGraph = true,
            Roi = new LiveRoiSettings { Enabled = true, X = 10, Y = 10, Width = 80, Height = 80, AutoTrack = true, AutoTrackDeadbandPx = 1 }
        };

        for (int i = 0; i < 6; i++)
        {
            var f = CreatePlanetFrame(160, 160, 70 + i * 4, 70 + i * 3);
            engine.ProcessFrame(f, opts, debayerIfRaw: false);
        }

        var tel = engine.GetTelemetry(30, 30, 20, false, 0, 20);
        Assert.Equal(80, tel.ActiveRoiWidth);
        Assert.Equal(80, tel.ActiveRoiHeight);
        Assert.True(tel.ActiveRoiX > 10, $"Expected Auto-ROI X to shift > 10, got {tel.ActiveRoiX}");
        Assert.NotNull(tel.DriftSnapshot);
        Assert.True(tel.DriftSnapshot!.SampleCount >= 5);

        engine.ResetDriftTracker();
        var afterReset = engine.GetTelemetry(30, 30, 20, false, 0, 20);
        Assert.Equal(0, afterReset.DriftSnapshot!.SampleCount);
    }

    [Fact]
    public async Task SessionUseCase_GhostOverlay_And_DriftControlAndLocalesWork()
    {
        using var driver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            driver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        Assert.True(session.ConnectCamera(SyntheticCameraDriver.SimSaturnCameraId));
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DisplayUpdated += d => { if (d.Telemetry.FramesAccepted >= 2) tcs.TrySetResult(); };

        session.StartSession(
            new CameraStreamConfig { Width = 240, Height = 180, ExposureMs = 5, Gain = 200 },
            new LiveStackingOptions { RollingBufferSize = 20, EnableQualityGate = false });

        await Task.WhenAny(tcs.Task, Task.Delay(5000));
        Assert.True(session.CaptureCurrentAsGhostFrame());
        Assert.True(session.HasGhostFrame);
        session.ClearGhostFrame();
        Assert.False(session.HasGhostFrame);
        session.StopSession();

        var driftCtrl = new LiveDriftGraphControl { HistoryX = [0, 1, 2], HistoryY = [0, -1, -2], CurrentDx = 2, CurrentDy = -2 };
        Assert.Equal(2, driftCtrl.CurrentDx);

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        using var frDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "fr.json")));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "en.json")));
        var frKeys = frDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var enKeys = enDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(frKeys.SetEquals(enKeys));
    }

    [Fact]
    public async Task RealSaturnSer_Lot2Pipeline_RunsAutoRoiDriftAndDisplayFx()
    {
        const string saturnPath = @"D:\Astro\test\2026-10-01-2238_8-Saturn.ser";
        if (!File.Exists(saturnPath)) return;

        using var driver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            driver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        var lvc = session.LocalVideoControl!;
        Assert.True(lvc.LoadVideoFile(saturnPath, out string? err), err);
        lvc.SetPlaybackSpeed(LocalVideoPlaybackMode.MaxSpeed, 60.0);
        Assert.True(session.ConnectCamera(LocalVideoCameraDriver.LocalVideoCameraId));

        LiveDisplayOutput? lastDisplay = null;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DisplayUpdated += d =>
        {
            lastDisplay = d;
            if (d.Telemetry.FramesAccepted >= 8 && d.Telemetry.DriftSnapshot is { SampleCount: >= 5 })
            {
                tcs.TrySetResult();
            }
        };

        session.StartSession(
            new CameraStreamConfig { Width = 640, Height = 480, ExposureMs = 10, Gain = 250 },
            new LiveStackingOptions
            {
                RollingBufferSize = 40,
                EnableQualityGate = false,
                EnableDriftGraph = true,
                Roi = new LiveRoiSettings { Enabled = true, X = 120, Y = 80, Width = 320, Height = 320, AutoTrack = true },
                DisplayFx = new LiveDisplayFxSettings { ChannelMode = LiveChannelDisplayMode.AllRgb, FlipHorizontal = true }
            });

        await Task.WhenAny(tcs.Task, Task.Delay(8000));
        session.StopSession();

        Assert.NotNull(lastDisplay);
        Assert.Equal(320, lastDisplay!.PrimaryFrame.Width);
        Assert.Equal(320, lastDisplay.PrimaryFrame.Height);
        Assert.NotNull(lastDisplay.Telemetry.DriftSnapshot);
        Assert.True(lastDisplay.Telemetry.DriftSnapshot!.SampleCount >= 5);
    }
}
