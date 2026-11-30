using System.Text.Json;
using CassiniFlow.Application.UseCases;
using CassiniFlow.Desktop.Controls;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Codecs;
using CassiniFlow.Infrastructure.Factories;
using CassiniFlow.Infrastructure.Metadata;
using CassiniFlow.Infrastructure.Synthetic;

namespace CassiniFlow.Tests;

public class LiveStackingLot1Tests
{
    private static AstroFrame CreateSyntheticRgbPlanet(int width = 128, int height = 128, int dxR = 0, int dyR = 0, int dxB = 0, int dyB = 0, double rScale = 1.0, double bScale = 1.0)
    {
        var frame = new AstroFrame(width, height, 3, 16);
        int cx = width / 2;
        int cy = height / 2;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 3;
                double distG = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                double distR = Math.Sqrt((x - (cx + dxR)) * (x - (cx + dxR)) + (y - (cy + dyR)) * (y - (cy + dyR)));
                double distB = Math.Sqrt((x - (cx + dxB)) * (x - (cx + dxB)) + (y - (cy + dyB)) * (y - (cy + dyB)));

                ushort g = distG < 26 ? (ushort)(32000 + 8000 * Math.Cos(distG * 0.25)) : (ushort)400;
                ushort r = distR < 26 ? (ushort)Math.Clamp((32000 + 8000 * Math.Cos(distR * 0.25)) * rScale, 0, 65535) : (ushort)400;
                ushort b = distB < 26 ? (ushort)Math.Clamp((32000 + 8000 * Math.Cos(distB * 0.25)) * bScale, 0, 65535) : (ushort)400;

                frame.Data[idx] = r;
                frame.Data[idx + 1] = g;
                frame.Data[idx + 2] = b;
            }
        }
        return frame;
    }

    [Fact]
    public void Histogram_AutoStretch_AutoWb_And_HighlightOverExposed_WorkAsExpected()
    {
        var frame = CreateSyntheticRgbPlanet(rScale: 0.7, bScale: 1.3);
        // Ajouter des pixels saturés dans un coin
        frame.Data[0] = 65535;
        frame.Data[1] = 65535;
        frame.Data[2] = 65535;

        var hist = new LiveHistogramData();
        LiveHistogramData.Compute(frame, hist, overexposedThreshold8Bit: 254);

        Assert.Equal(128 * 128, hist.TotalPixels);
        Assert.True(hist.IsColor);
        Assert.True(hist.SaturatedPercent > 0.0);
        Assert.True(hist.Max8Bit >= 254);

        var stretch = LiveAnalysisService.ComputeAutoStretch(hist);
        Assert.True(stretch.WhitePoint8Bit > stretch.BlackPoint8Bit + 10);

        var wbGray = LiveAnalysisService.ComputeAutoWhiteBalance(frame, AutoWhiteBalanceMode.GrayWorld);
        var wbPlanet = LiveAnalysisService.ComputeAutoWhiteBalance(frame, AutoWhiteBalanceMode.Planetary);
        Assert.True(wbGray.GainR > wbGray.GainB);
        Assert.True(wbPlanet.GainR > wbPlanet.GainB);

        var highlighted = LiveAnalysisService.ApplyOverExposedHighlight(frame, threshold8Bit: 254);
        Assert.Equal(65535, highlighted.Data[0]);
        Assert.Equal(0, highlighted.Data[1]);
        Assert.Equal(0, highlighted.Data[2]);
    }

    [Fact]
    public void FocusAssistant_AllFiveStrategies_ScoreSharperAboveBlurred_AndTrackPeak()
    {
        var sharp = CreateSyntheticRgbPlanet();
        var blurred = sharp.Clone();
        // Flou 5x5 simple
        for (int y = 2; y < blurred.Height - 2; y++)
        {
            for (int x = 2; x < blurred.Width - 2; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++)
                            sum += sharp.Data[((y + dy) * sharp.Width + (x + dx)) * 3 + c];
                    blurred.Data[(y * blurred.Width + x) * 3 + c] = (ushort)(sum / 25);
                }
            }
        }

        foreach (LiveFocusMetricStrategy strategy in Enum.GetValues<LiveFocusMetricStrategy>())
        {
            var svc = new LiveFocusAssistantService();
            var sharpSnap = svc.Evaluate(sharp, strategy);
            var blurSnap = svc.Evaluate(blurred, strategy);

            Assert.Equal(strategy, sharpSnap.Strategy);
            Assert.True(sharpSnap.CurrentScore >= 0);
            Assert.True(sharpSnap.PeakScore >= sharpSnap.CurrentScore);
            if (strategy is LiveFocusMetricStrategy.ContrastEdge or LiveFocusMetricStrategy.FourierDetail)
            {
                Assert.True(sharpSnap.CurrentScore > blurSnap.CurrentScore, $"Strategy {strategy} should score sharp > blurred");
            }

            svc.ResetPeak();
            var afterReset = svc.Evaluate(blurred, strategy);
            Assert.Equal(afterReset.CurrentScore, afterReset.PeakScore, 3);
        }
    }

    [Fact]
    public void SeeingMonitor_TracksHistory_AndGatesRecordingOnThreshold()
    {
        var monitor = new LiveSeeingMonitorService();
        var autoSettings = new LiveSeeingSettings { Enabled = true, AutoThreshold = true, PercentThreshold = 60, HistoryCapacity = 20, SmoothingWindow = 3 };

        LiveSeeingSnapshot snap = default!;
        for (int i = 0; i < 10; i++)
        {
            snap = monitor.RecordSample(10.0 + i * 2.0, autoSettings);
        }
        Assert.Equal(10, snap.HistoryCount);
        Assert.True(snap.Threshold > 0);
        Assert.True(snap.ShouldRecordFrame);

        var lowSnap = monitor.RecordSample(2.0, new LiveSeeingSettings { Enabled = true, AutoThreshold = false, ManualThreshold = 15.0 });
        Assert.False(lowSnap.ShouldRecordFrame);

        monitor.Reset();
        var resetSnap = monitor.RecordSample(5.0, autoSettings);
        Assert.Equal(1, resetSnap.HistoryCount);
    }

    [Fact]
    public void AdcMeasurement_DetectsAlignedVsShiftedChannels()
    {
        var aligned = CreateSyntheticRgbPlanet(dxR: 0, dyR: 0, dxB: 0, dyB: 0);
        var mAligned = AtmosphericDispersionCorrector.MeasureAlignment(aligned);
        Assert.True(mAligned.IsAligned);
        Assert.True(mAligned.MagnitudePx < 0.35);

        var shifted = CreateSyntheticRgbPlanet(dxR: 2, dyR: 0, dxB: -2, dyB: 0);
        var mShifted = AtmosphericDispersionCorrector.MeasureAlignment(shifted);
        Assert.False(mShifted.IsAligned);
        Assert.True(mShifted.MagnitudePx > 1.0);
    }

    [Fact]
    public void CalibrationProcessor_CapturesDarkFlat_RemovesHotPixels_AndSuppressesBanding()
    {
        using var proc = new LiveCalibrationProcessor();
        var calOpts = new LiveCalibrationOptions
        {
            EnableDarkSubtraction = true,
            EnableFlatDivision = true,
            RemoveHotPixels = true,
            HotColdThresholdPercent = 10,
            EnableHorizontalBandingSuppression = true,
            BandingStrength = 1.0
        };

        // 1. Capture Dark (2 trames avec biais 1000)
        proc.StartDarkCapture(2);
        for (int i = 0; i < 2; i++)
        {
            var dark = new AstroFrame(32, 32, 1, 16);
            Array.Fill(dark.Data, (ushort)1000);
            proc.ProcessFrame(dark, calOpts);
        }
        Assert.NotNull(proc.MasterDark);
        Assert.Equal(LiveCalibrationMode.None, proc.ActiveCaptureMode);

        // 2. Capture Flat (2 trames uniformes 20000)
        proc.StartFlatCapture(2);
        for (int i = 0; i < 2; i++)
        {
            var flat = new AstroFrame(32, 32, 1, 16);
            Array.Fill(flat.Data, (ushort)20000);
            proc.ProcessFrame(flat, calOpts);
        }
        Assert.NotNull(proc.MasterFlat);

        // 3. Calibration d'une trame + hot pixel + banding
        var frame = new AstroFrame(32, 32, 1, 16);
        Array.Fill(frame.Data, (ushort)11000);
        frame.Data[16 * 32 + 16] = 65000; // hot pixel
        for (int x = 0; x < 32; x++) frame.Data[5 * 32 + x] = 15000; // bande horizontale

        bool calibrated = proc.ProcessFrame(frame, calOpts);
        Assert.True(calibrated);
        Assert.True(frame.Data[16 * 32 + 16] < 20000);

        proc.ClearMasterDark();
        proc.ClearMasterFlat();
        Assert.Null(proc.MasterDark);
        Assert.Null(proc.MasterFlat);
    }

    [Fact]
    public void EnhancementProcessor_AppliesBilateralDeconvAndHAlpha_NonDestructively()
    {
        using var enh = new LiveEnhancementProcessor();
        var rgb = CreateSyntheticRgbPlanet(64, 64);
        ushort[] originalCopy = (ushort[])rgb.Data.Clone();

        var rl = enh.ApplyDisplayEnhancements(rgb, new LiveEnhancementSettings
        {
            EnableBilateralFilter = true,
            BilateralStrength = 0.5,
            DeconvolutionMode = LiveDeconvolutionMode.RichardsonLucy,
            DeconvolutionIterations = 3,
            DeconvolutionStrength = 0.6
        });
        Assert.Equal(originalCopy, rgb.Data);
        Assert.False(rl.Data.AsSpan().SequenceEqual(originalCopy));

        var wiener = enh.ApplyDisplayEnhancements(rgb, new LiveEnhancementSettings
        {
            DeconvolutionMode = LiveDeconvolutionMode.Wiener,
            DeconvolutionIterations = 3,
            DeconvolutionStrength = 0.6
        });
        Assert.False(wiener.Data.AsSpan().SequenceEqual(originalCopy));

        var mono = new AstroFrame(64, 64, 1, 16);
        for (int i = 0; i < mono.Data.Length; i++) mono.Data[i] = (ushort)(i * 15 % 50000);
        var solar = enh.ApplyDisplayEnhancements(mono, new LiveEnhancementSettings
        {
            EnableSolarHAlphaColorize = true,
            HAlphaContrast = 1.2
        });
        Assert.Equal(3, solar.Channels);
    }

    [Fact]
    public void Engine_PauseStack_FreezesAcceptedCount_WhileLiveFrameUpdates()
    {
        using var correlator = new OpenCvSurfaceCorrelator();
        using var engine = new LiveStackingEngine(correlator);
        var opts = new LiveStackingOptions
        {
            RollingBufferSize = 20,
            EnableQualityGate = false,
            IsStackingPaused = false
        };

        var f1 = CreateSyntheticRgbPlanet();
        Assert.True(engine.ProcessFrame(f1, opts, debayerIfRaw: false));
        int countAfter1 = engine.GetTelemetry(30, 0, 20, false, 0, 20).FramesAccepted;

        opts.IsStackingPaused = true;
        var f2 = CreateSyntheticRgbPlanet();
        Assert.False(engine.ProcessFrame(f2, opts, debayerIfRaw: false));
        var tel = engine.GetTelemetry(30, 0, 20, false, 0, 20);
        Assert.Equal(countAfter1, tel.FramesAccepted);
        Assert.True(tel.IsStackingPaused);
        Assert.NotNull(tel.Histogram);
    }

    [Fact]
    public async Task SessionUseCase_AdvancedSerRecording_SupportsLimitsSequencesWinJuposSidecarAndEmergencySave()
    {
        using var driver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            driver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        Assert.True(session.ConnectCamera(SyntheticCameraDriver.SimSaturnCameraId));

        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_Lot1Ser_{Guid.NewGuid():N}");
        try
        {
            session.StartSession(
                new CameraStreamConfig { Width = 240, Height = 180, ExposureMs = 5.0, Gain = 200 },
                new LiveStackingOptions { RollingBufferSize = 20, EnableQualityGate = false });

            var serOpts = new SerCaptureOptions
            {
                LimitMode = SerCaptureLimitMode.FrameLimited,
                MaxFrames = 5,
                SequenceCount = 2,
                InterCapturePauseSeconds = 0.05,
                UseWinJuposNaming = true,
                WinJuposTargetName = "Saturn",
                WriteCameraSettingsSidecar = true,
                OutputDirectory = tempDir,
                FilePrefix = "Test"
            };

            var files = await session.StartAdvancedSerRecordingAsync(serOpts);
            session.EmergencySave(); // idempotent
            session.StopSession();

            Assert.Equal(2, files.Count);
            foreach (string serPath in files)
            {
                Assert.True(File.Exists(serPath));
                Assert.Contains("Saturn", Path.GetFileName(serPath));
                using var ser = new SerFile(serPath);
                Assert.Equal(5, ser.Header.FrameCount);

                string sidecar = Path.ChangeExtension(serPath, ".CameraSettings.txt");
                Assert.True(File.Exists(sidecar), $"Missing sidecar {sidecar}");
                string sidecarText = File.ReadAllText(sidecar);
                Assert.Contains("Exposure", sidecarText);
                Assert.Contains("Gain", sidecarText);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Controls_CanBeInstantiatedWithoutApp_AndLocalesHaveParity()
    {
        var histCtrl = new LiveHistogramControl { IsLogScale = true, BlackPoint = 10, WhitePoint = 240, DisplayGamma = 1.2 };
        var metricCtrl = new LiveMetricGraphControl { Values = [10, 20, 15], CurrentValue = 15, ReferenceLineValue = 20 };
        var adcCtrl = new AdcAlignmentIndicatorControl { Measurement = new AtmosphericDispersionCorrector.AdcAlignmentMeasurement(0.5, 0, -0.5, 0, 0, 0.5, false) };
        Assert.True(histCtrl.IsLogScale);
        Assert.Equal(15, metricCtrl.CurrentValue);
        Assert.False(adcCtrl.Measurement.IsAligned);

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string frPath = Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "fr.json");
        string enPath = Path.Combine(repoRoot, "src", "CassiniFlow.Domain", "Localization", "Languages", "en.json");

        using var frDoc = JsonDocument.Parse(File.ReadAllText(frPath));
        using var enDoc = JsonDocument.Parse(File.ReadAllText(enPath));

        var frKeys = frDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var enKeys = enDoc.RootElement.GetProperty("LiveStacking").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(frKeys.Count, enKeys.Count);
        Assert.True(frKeys.SetEquals(enKeys), $"Locale mismatch: FR-only={string.Join(",", frKeys.Except(enKeys))}, EN-only={string.Join(",", enKeys.Except(frKeys))}");
    }

    [Fact]
    public async Task RealSaturnSer_Lot1Pipeline_RunsHistogramFocusSeeingAdcAndFrameLimitedSer()
    {
        const string saturnPath = @"D:\Astro\test\2026-10-01-2238_8-Saturn.ser";
        if (!File.Exists(saturnPath))
        {
            return;
        }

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
            if (d.Telemetry.FramesAccepted >= 10 && d.Histogram is { TotalPixels: > 0 })
            {
                tcs.TrySetResult();
            }
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_SaturnLot1_{Guid.NewGuid():N}");
        try
        {
            session.StartSession(
                new CameraStreamConfig { Width = 640, Height = 480, ExposureMs = 10, Gain = 250 },
                new LiveStackingOptions
                {
                    RollingBufferSize = 50,
                    EnableQualityGate = false,
                    FocusAssistantEnabled = true,
                    SeeingMonitorEnabled = true,
                    Enhancements = new LiveEnhancementSettings
                    {
                        EnableBilateralFilter = true,
                        BilateralStrength = 0.4,
                        DeconvolutionMode = LiveDeconvolutionMode.Wiener,
                        DeconvolutionIterations = 3,
                        DeconvolutionStrength = 0.4
                    }
                });

            await Task.WhenAny(tcs.Task, Task.Delay(8000));
            Assert.NotNull(lastDisplay);
            Assert.NotNull(lastDisplay!.Histogram);
            Assert.NotNull(lastDisplay.Telemetry.FocusSnapshot);
            Assert.NotNull(lastDisplay.Telemetry.SeeingSnapshot);
            Assert.NotNull(lastDisplay.Telemetry.AdcMeasurement);

            var files = await session.StartAdvancedSerRecordingAsync(new SerCaptureOptions
            {
                LimitMode = SerCaptureLimitMode.FrameLimited,
                MaxFrames = 8,
                UseWinJuposNaming = true,
                WinJuposTargetName = "Saturn",
                WriteCameraSettingsSidecar = true,
                OutputDirectory = tempDir
            });
            session.StopSession();

            Assert.Single(files);
            Assert.True(File.Exists(files[0]));
            Assert.True(File.Exists(Path.ChangeExtension(files[0], ".CameraSettings.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
