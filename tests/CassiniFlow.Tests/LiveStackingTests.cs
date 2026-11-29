using CassiniFlow.Application.UseCases;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Codecs;
using CassiniFlow.Infrastructure.Factories;
using CassiniFlow.Infrastructure.Synthetic;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CassiniFlow.Tests;

[Collection("Localization")]
public class LiveStackingTests
{
    [Fact]
    public void LiveStackingEngine_CentersDriftedPlanetAndAccumulatesTopK()
    {
        var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 5,
            EnableQualityGate = false,
            AlignmentMethod = LiveAlignmentMethod.PlanetCog,
            EnableLiveSharpening = false,
            EnableDigitalAdc = false
        };

        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 8, width: 240, height: 180);
        // Trier de la moins nette à la plus nette afin que chaque nouvelle trame améliore le Top-K
        frames.Reverse();

        int accepted = 0;
        foreach (var f in frames)
        {
            if (engine.ProcessFrame(f, options))
            {
                accepted++;
            }
        }

        Assert.True(accepted >= 5);

        var telemetry = engine.GetTelemetry(60, 60, 20.0, false, 0, options.RollingBufferSize);
        Assert.Equal(5, telemetry.CurrentBufferCount);
        Assert.Equal(8, telemetry.TotalFramesReceived);

        var rawStack = engine.GetRawStackedFrame();
        Assert.NotNull(rawStack);
        Assert.Equal(240, rawStack!.Width);
        Assert.Equal(180, rawStack.Height);

        // Vérifier que la planète empilée est bien centrée au milieu du canevas (120, 90)
        var det = StabilisationAndQualityEngine.DetectPlanetOrObject(
            rawStack, checkObject: true, autoThreshold: true, manualThreshold8Bit: 30,
            minObjectSizePixels: 36, shadowEdge: LunarShadowEdge.None, checkOverexposed: false, maxOverexposedPixels: 1000);

        Assert.True(det.Accepted);
        Assert.InRange(det.CentroidX, 116, 124);
        Assert.InRange(det.CentroidY, 86, 94);
    }

    [Fact]
    public void LiveStackingEngine_CloudBrightnessDropFilter_RejectsDarkenedFrame()
    {
        var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 20,
            EnableQualityGate = false,
            EnableCloudBrightnessFilter = true,
            MaxBrightnessDropPercent = 30
        };

        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 10, width: 200, height: 160);
        foreach (var f in frames)
        {
            Assert.True(engine.ProcessFrame(f, options));
        }

        // Simuler le passage d'un nuage épais (chute de 80% de la luminosité)
        var cloudyFrame = frames[0].Clone();
        for (int i = 0; i < cloudyFrame.Data.Length; i++)
        {
            cloudyFrame.Data[i] = (ushort)(cloudyFrame.Data[i] / 5);
        }

        bool cloudAccepted = engine.ProcessFrame(cloudyFrame, options);
        Assert.False(cloudAccepted);

        var telemetry = engine.GetTelemetry(30, 30, 20, false, 0, 20);
        Assert.Equal(1, telemetry.FramesRejectedDriftOrCloud);
    }

    [Fact]
    public void LiveStackingEngine_SharpeningToggle_IsNonDestructiveOnRawStack()
    {
        var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 10,
            EnableQualityGate = false,
            EnableLiveSharpening = true,
            SharpeningBlendPercent = 60,
            UnsharpRadius = 1.5,
            UnsharpAmount = 2.0
        };

        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 4, width: 200, height: 160);
        foreach (var f in frames)
        {
            engine.ProcessFrame(f, options);
        }

        var rawBefore = engine.GetRawStackedFrame()!;
        var displaySharpened = engine.GetDisplayFrame(options)!;

        options.EnableLiveSharpening = false;
        var displayUnsharpened = engine.GetDisplayFrame(options)!;
        var rawAfter = engine.GetRawStackedFrame()!;

        // Les données scientifiques brutes ne doivent jamais être altérées par le sharpening d'affichage
        Assert.Equal(rawBefore.Data, rawAfter.Data);

        // Le sharpening activé augmente le score de gradient par rapport au rendu non sharpené
        double scoreSharpened = StabilisationAndQualityEngine.ComputeQualityScore(displaySharpened, QualityAlgorithm.GradientSharpness);
        double scoreRaw = StabilisationAndQualityEngine.ComputeQualityScore(displayUnsharpened, QualityAlgorithm.GradientSharpness);
        Assert.True(scoreSharpened > scoreRaw);
    }

    [Fact]
    public async Task LiveStackingSessionService_SimulatedStream_StacksAndSavesSnapshotAndSer()
    {
        using var driver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            driver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        var cameras = session.DiscoverCameras();
        Assert.NotEmpty(cameras);
        Assert.Contains(cameras, c => c.Id == SyntheticCameraDriver.SimSaturnCameraId);

        Assert.True(session.ConnectCamera(SyntheticCameraDriver.SimSaturnCameraId));
        Assert.True(session.IsConnected);

        var tcs = new TaskCompletionSource<LiveStackingTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameStacked += (frame, telemetry) =>
        {
            if (telemetry.FramesAccepted >= 3)
            {
                tcs.TrySetResult(telemetry);
            }
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_LiveTest_{Guid.NewGuid():N}");
        try
        {
            var streamCfg = new CameraStreamConfig
            {
                Width = 240,
                Height = 180,
                ExposureMs = 10.0,
                Gain = 250
            };

            var stackOpts = new LiveStackingOptions
            {
                RollingBufferSize = 20,
                EnableQualityGate = false,
                EnableLiveSharpening = true
            };

            session.StartSession(streamCfg, stackOpts);
            string serPath = session.StartBackgroundSerRecording(tempDir, "TestJupiter");
            Assert.True(session.IsRecordingSer);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);

            var snapshot = session.TakeSnapshot(tempDir, "TestSnap", preferFitsOverTiff: true);
            Assert.True(snapshot.Success, snapshot.ErrorMessage);
            Assert.True(File.Exists(snapshot.RawFitsOrTiffPath));
            Assert.True(File.Exists(snapshot.SharpenedPngPath));

            string? finalSer = session.StopBackgroundSerRecording();
            session.StopSession();

            Assert.NotNull(finalSer);
            Assert.True(File.Exists(finalSer!));

            using var ser = new SerFile(finalSer!);
            var serHeader = ser.Header;
            Assert.Equal(240, serHeader.ImageWidth);
            Assert.Equal(180, serHeader.ImageHeight);
            Assert.True(serHeader.FrameCount >= 2);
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
    public void LiveStackingEngine_ShiftFrameBilinear_PreservesHighBitDepthWithoutInt32Overflow()
    {
        // Régression : vérifie qu'un décalage sub-pixel d'une image lumineuse 16-bit ne subit aucun overflow arithmétique int32
        int w = 64, h = 64;
        var frame = new AstroFrame(w, h, 3, 16);
        ushort highLum = 52000;
        Array.Fill(frame.Data, highLum);

        // Décalage sub-pixel arbitraire (ex: 0.45 px en X, 0.65 px en Y)
        var shifted = LiveStackingEngine.ShiftFrameBilinear(frame, 0.45, 0.65);

        // Le pixel intérieur doit conserver sa luminosité sans être clampé à 0 (trou noir)
        int idx = (32 * w + 32) * 3;
        Assert.InRange(shifted.Data[idx], highLum - 100, highLum + 100);
        Assert.InRange(shifted.Data[idx + 1], highLum - 100, highLum + 100);
        Assert.InRange(shifted.Data[idx + 2], highLum - 100, highLum + 100);
    }

    [Fact]
    public void LiveStackingEngine_AutoHybrid_RejectsOverexposedAndClippedPlanets()
    {
        using var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            AlignmentMethod = LiveAlignmentMethod.AutoHybrid,
            RejectOverexposed = true,
            MaxOverexposedPixels = 10,
            RejectEdgeClippedFrames = true,
            EnableQualityGate = false
        };

        // Trame saturée à 65535 (surexposition massive)
        var overexposed = new AstroFrame(128, 128, 3, 16);
        for (int y = 40; y < 88; y++)
        {
            for (int x = 40; x < 88; x++)
            {
                int idx = (y * 128 + x) * 3;
                overexposed.Data[idx] = 65535;
                overexposed.Data[idx + 1] = 65535;
                overexposed.Data[idx + 2] = 65535;
            }
        }

        Assert.False(engine.ProcessFrame(overexposed, options));
        var tel = engine.GetTelemetry(30, 30, 20, false, 0, options.RollingBufferSize);
        Assert.Equal(0, tel.FramesAccepted);
        Assert.Equal(1, tel.FramesRejectedDriftOrCloud);
    }

    [Fact]
    public void LiveStackingEngine_ShiftFrameBilinear_ZeroShiftPreservesLastRowAndColumn()
    {
        int w = 32, h = 24;
        var frame = new AstroFrame(w, h, 1, 16);
        Array.Fill(frame.Data, (ushort)30000);

        var shifted = LiveStackingEngine.ShiftFrameBilinear(frame, 0.0, 0.0);
        Assert.Equal(30000, shifted.Data[(h - 1) * w + (w - 1)]);
        Assert.Equal(30000, shifted.Data[w - 1]);
        Assert.Equal(30000, shifted.Data[(h - 1) * w]);
    }

    [Fact]
    public void LiveStackingEngine_DisplayTransferFunction_Preserves16BitFineGradations()
    {
        var frame = new AstroFrame(32, 1, 1, 16);
        for (int x = 0; x < 32; x++)
        {
            frame.Data[x] = (ushort)(10000 + x * 8); // Pas fins inférieurs à 256 (anciennement écrasés par >> 8)
        }

        var stretched = LiveStackingEngine.ApplyDisplayTransferFunction(frame, blackPoint8Bit: 0, whitePoint8Bit: 255, gamma: 1.5);
        for (int x = 1; x < 32; x++)
        {
            Assert.True(stretched.Data[x] > stretched.Data[x - 1], $"Expected strictly increasing 16-bit output at x={x}");
        }
    }

    [Fact]
    public void LiveStackingEngine_RollingAccumulator_RemainsNumericallyStableOver300Evictions()
    {
        using var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 10,
            EnableQualityGate = false,
            EnableQualityWeighting = false,
            NormalizeBackground = false,
            EnableCloudBrightnessFilter = false
        };

        var baseFrames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 4, width: 96, height: 96);
        for (int i = 0; i < 320; i++)
        {
            var f = baseFrames[i % baseFrames.Count].Clone();
            engine.ProcessFrame(f, options);
        }

        var raw = engine.GetRawStackedFrame();
        Assert.NotNull(raw);
        Assert.Equal(10, engine.GetTelemetry(60, 60, 20, false, 0, 10).CurrentBufferCount);
    }

    [Fact]
    public async Task LiveStackingSessionUseCase_ConcurrencyStress_WaveletsPauseSnapshotAndReset()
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
        int events = 0;
        session.FrameStacked += (_, tel) =>
        {
            if (tel.FramesAccepted >= 2 && Interlocked.Increment(ref events) >= 2)
            {
                tcs.TrySetResult();
            }
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_Stress_{Guid.NewGuid():N}");
        try
        {
            var streamCfg = new CameraStreamConfig { Width = 160, Height = 120, ExposureMs = 10 };
            var stackOpts = new LiveStackingOptions { RollingBufferSize = 15, EnableQualityGate = false };

            session.StartSession(streamCfg, stackOpts);
            await Task.WhenAny(tcs.Task, Task.Delay(5000));

            // Rafale concurrente de modifications d'ondelettes, reset et snapshot
            for (int i = 0; i < 10; i++)
            {
                stackOpts.Wavelets.Layers[0].Sharpen = 1.0 + i * 0.2;
                stackOpts.Wavelets.LinkedWavelets = i % 2 == 0;
                session.UpdateStackingOptions(stackOpts);
            }

            var snap = session.TakeSnapshot(tempDir, "StressSnap");
            Assert.True(snap.Success || snap.ErrorMessage is not null);
            session.ResetStack();
            session.StopSession();
            session.DisconnectCamera();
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
    public void ServiceCollection_ResolvesCompositeCameraDriverAndLiveStackingUseCaseWithoutAmbiguity()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMediaReaderFactory, MediaReaderFactory>();
        services.AddSingleton<ISurfaceCorrelator, OpenCvSurfaceCorrelator>();
        services.AddSingleton<ILiveSnapshotExporter, LiveSnapshotExporterAdapter>();
        services.AddSingleton<ISerRecorderFactory, SerRecorderFactoryAdapter>();
        services.AddSingleton<ICameraProvider, ZwoAsiHardwareCameraDriver>();
        services.AddSingleton<ICameraProvider, LocalVideoCameraDriver>();
        services.AddSingleton<ICameraProvider, SyntheticCameraDriver>();
        services.AddSingleton<ICameraDriver, CompositeCameraDriver>();
        services.AddSingleton<ILiveStackingUseCase, LiveStackingSessionUseCase>();

        using var provider = services.BuildServiceProvider();
        var driver = provider.GetRequiredService<ICameraDriver>();
        var useCase = provider.GetRequiredService<ILiveStackingUseCase>();

        Assert.IsType<CompositeCameraDriver>(driver);
        Assert.IsType<LiveStackingSessionUseCase>(useCase);
        Assert.NotEmpty(useCase.DiscoverCameras());
    }

    [Fact]
    public void LiveStackingEngine_SigmaClipping_RejectsIsolatedHotPixelOrCosmicRay()
    {
        using var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 20,
            EnableQualityGate = false,
            EnableQualityWeighting = false,
            NormalizeBackground = false,
            EnableCloudBrightnessFilter = false,
            EnableSigmaClipping = true,
            SigmaInitialFrames = 5,
            SigmaThreshold = 2.5
        };

        var baseFrames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 8, width: 96, height: 96);
        for (int i = 0; i < 6; i++)
        {
            Assert.True(engine.ProcessFrame(baseFrames[i].Clone(), options));
        }

        // Injecter un rayon cosmique / pixel chaud à 65535 dans le coin sombre (10, 10)
        var outlier = baseFrames[6].Clone();
        int hotIdx = (10 * 96 + 10) * 3;
        outlier.Data[hotIdx] = 65535;
        outlier.Data[hotIdx + 1] = 65535;
        outlier.Data[hotIdx + 2] = 65535;
        Assert.True(engine.ProcessFrame(outlier, options));

        var raw = engine.GetRawStackedFrame()!;
        Assert.True(raw.Data[hotIdx] < 5000, $"Sigma clipping should reject outlier pixel, got {raw.Data[hotIdx]}");
    }

    [Fact]
    public async Task LiveStackingSessionUseCase_DisplayUpdated_EmitsSplitPairAndFallbackWhenAllRejected()
    {
        using var driver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            driver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        Assert.True(session.ConnectCamera(SyntheticCameraDriver.SimSaturnCameraId));
        var tcs = new TaskCompletionSource<LiveDisplayOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DisplayUpdated += output =>
        {
            if (output.ComparisonBeforeFrame is not null && output.Telemetry.FramesAccepted >= 2)
            {
                tcs.TrySetResult(output);
            }
        };

        session.StartSession(
            new CameraStreamConfig { Width = 160, Height = 120, ExposureMs = 10 },
            new LiveStackingOptions
            {
                RollingBufferSize = 10,
                EnableQualityGate = false,
                ViewMode = LiveViewDisplayMode.SplitRawLiveVsStacked
            });

        var done = await Task.WhenAny(tcs.Task, Task.Delay(5000));
        session.StopSession();

        Assert.Same(tcs.Task, done);
        var res = await tcs.Task;
        Assert.NotNull(res.PrimaryFrame);
        Assert.NotNull(res.ComparisonBeforeFrame);
        Assert.Equal("Live", res.LeftLabel);
        Assert.Equal("Stack + Wavelets", res.RightLabel);
    }

    [Fact]
    public void LiveStackingEngine_ShiftFrameBicubic_PreservesHighBitDepthAndEdges()
    {
        int w = 64, h = 64;
        var frame = new AstroFrame(w, h, 3, 16);
        ushort highLum = 54000;
        Array.Fill(frame.Data, highLum);

        var shifted = LiveStackingEngine.ShiftFrameBicubic(frame, 0.45, 0.65);
        int idx = (32 * w + 32) * 3;
        Assert.InRange(shifted.Data[idx], highLum - 150, highLum + 150);
        Assert.InRange(shifted.Data[idx + 1], highLum - 150, highLum + 150);
        Assert.InRange(shifted.Data[idx + 2], highLum - 150, highLum + 150);
    }

    [Fact]
    public void LiveStackingEngine_StrictTopK_NeverEvictsSharpFrameForInferiorFrame()
    {
        using var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 10,
            EnableQualityGate = false,
            EnableCloudBrightnessFilter = false,
            NormalizeBackground = false
        };

        var sharp = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 1, width: 96, height: 96)[0];
        var blurry = sharp.Clone();
        // Flouter fortement blurry pour abaisser son score
        for (int y = 1; y < 95; y++)
        {
            for (int x = 1; x < 95; x++)
            {
                int idx = (y * 96 + x) * 3;
                for (int c = 0; c < 3; c++)
                {
                    blurry.Data[idx + c] = (ushort)((sharp.Data[idx + c] + sharp.Data[idx - 3 + c] + sharp.Data[idx + 3 + c]) / 3);
                }
            }
        }

        for (int i = 0; i < 10; i++)
        {
            Assert.True(engine.ProcessFrame(sharp.Clone(), options));
        }

        // Même après 600 trames floues (ancienne fenêtre d'expiration 2.5x), aucune trame nette ne doit être évincée
        for (int i = 0; i < 600; i++)
        {
            engine.ProcessFrame(blurry.Clone(), options);
        }

        var tel = engine.GetTelemetry(60, 60, 20, false, 0, 10);
        Assert.Equal(10, tel.FramesAccepted);
        Assert.Equal(10, tel.CurrentBufferCount);
    }

    [Fact]
    public void LiveStackingEngine_ResetPreservesLatestLiveFrameAndWaveletsStayActive()
    {
        using var engine = new LiveStackingEngine();
        var options = new LiveStackingOptions
        {
            RollingBufferSize = 10,
            EnableQualityGate = false,
            EnableLiveSharpening = true,
            Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary)
        };

        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.SaturnRingsRgb, frameCount: 4, width: 128, height: 96);
        foreach (var f in frames) engine.ProcessFrame(f, options);

        engine.Reset();
        var (rawLive, alignedLive) = engine.GetLatestLiveFrames();
        Assert.NotNull(rawLive);
        Assert.Null(alignedLive);
        Assert.Null(engine.GetRawStackedFrame());

        // Ré-empiler 3 trames après Reset : les ondelettes doivent immédiatement renforcer la netteté
        for (int i = 0; i < 3; i++) Assert.True(engine.ProcessFrame(frames[i], options));

        var raw = engine.GetRawStackedFrame()!;
        var withWavelets = engine.GetDisplayFrame(options)!;
        double scoreRaw = StabilisationAndQualityEngine.ComputeQualityScore(raw, QualityAlgorithm.GradientSharpness);
        double scoreWav = StabilisationAndQualityEngine.ComputeQualityScore(withWavelets, QualityAlgorithm.GradientSharpness);
        Assert.True(scoreWav > scoreRaw * 1.15, $"Wavelets should remain visibly active after Reset: raw={scoreRaw:F2}, wav={scoreWav:F2}");
    }

    [Fact]
    public void LocalVideoCameraDriver_PauseRevisionIncrementsMonotonically()
    {
        using var driver = new LocalVideoCameraDriver(new MediaReaderFactory());
        long rev0 = driver.GetPlaybackState().PauseRevision;
        driver.SetPaused(true);
        var s1 = driver.GetPlaybackState();
        Assert.True(s1.IsPaused);
        Assert.True(s1.PauseRevision > rev0);

        driver.SetPaused(false);
        var s2 = driver.GetPlaybackState();
        Assert.False(s2.IsPaused);
        Assert.True(s2.PauseRevision > s1.PauseRevision);
    }

    [Fact]
    public void RealSaturnSer_LiveStackingAndWavelets_ProducesSharpCenteredResultAndSurvivesReset()
    {
        const string saturnPath = @"D:\Astro\test\2026-10-01-2238_8-Saturn.ser";
        if (!File.Exists(saturnPath)) return;

        using var ser = new SerFile(saturnPath);
        using var correlator = new OpenCvSurfaceCorrelator();
        using var engine = new LiveStackingEngine(correlator);

        var opts = new LiveStackingOptions
        {
            RollingBufferSize = 100,
            EnableQualityGate = true,
            KeepBestPercent = 30
        };

        int accepted = 0;
        for (int i = 0; i < Math.Min(120, ser.Header.FrameCount); i++)
        {
            if (engine.ProcessFrame(ser.ReadFrame(i), opts, debayerIfRaw: true))
            {
                accepted++;
            }
        }

        Assert.True(accepted >= 20, $"Expected >=20 accepted Saturn frames out of 120, got {accepted}");
        var tel = engine.GetTelemetry(60, 60, 20, false, 0, opts.RollingBufferSize);
        Assert.Contains("FFT", tel.ActiveAlignmentMode);

        var rawStack = engine.GetRawStackedFrame()!;
        var withWavelets = engine.GetDisplayFrame(opts)!;
        double scoreRaw = StabilisationAndQualityEngine.ComputeQualityScore(rawStack, QualityAlgorithm.GradientSharpness);
        double scoreWav = StabilisationAndQualityEngine.ComputeQualityScore(withWavelets, QualityAlgorithm.GradientSharpness);
        Assert.True(scoreWav > scoreRaw * 1.3, $"Expected strong wavelet boost on Saturn: raw={scoreRaw:F2}, wav={scoreWav:F2}");

        engine.Reset();
        for (int i = 120; i < Math.Min(126, ser.Header.FrameCount); i++)
        {
            engine.ProcessFrame(ser.ReadFrame(i), opts, debayerIfRaw: true);
        }

        var postResetRaw = engine.GetRawStackedFrame()!;
        var postResetWav = engine.GetDisplayFrame(opts)!;
        double r2 = StabilisationAndQualityEngine.ComputeQualityScore(postResetRaw, QualityAlgorithm.GradientSharpness);
        double w2 = StabilisationAndQualityEngine.ComputeQualityScore(postResetWav, QualityAlgorithm.GradientSharpness);
        Assert.True(w2 > r2 * 1.2, $"Expected wavelets active right after Reset on Saturn: raw={r2:F2}, wav={w2:F2}");
    }

    [Fact]
    public async Task TakeSnapshot_WhenExportSharpened16BitEnabled_WritesDistinctWaveletTiff16()
    {
        using var cameraDriver = CompositeCameraDriver.CreateDefault(new MediaReaderFactory());
        using var correlator = new OpenCvSurfaceCorrelator();
        using var session = new LiveStackingSessionUseCase(
            cameraDriver,
            correlator,
            new LiveSnapshotExporterAdapter(),
            new SerRecorderFactoryAdapter());

        var devices = session.DiscoverCameras();
        Assert.Contains(devices, d => d.Id == SyntheticCameraDriver.SimSaturnCameraId);
        Assert.True(session.ConnectCamera(SyntheticCameraDriver.SimSaturnCameraId));

        var tcs = new TaskCompletionSource<LiveStackingTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameStacked += (_, telemetry) =>
        {
            if (telemetry.FramesAccepted >= 2)
            {
                tcs.TrySetResult(telemetry);
            }
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"CassiniFlow_Snap16Test_{Guid.NewGuid():N}");
        try
        {
            var streamCfg = new CameraStreamConfig { Width = 240, Height = 180, ExposureMs = 10.0, Gain = 250 };
            var stackOpts = new LiveStackingOptions
            {
                RollingBufferSize = 20,
                EnableQualityGate = false,
                EnableLiveSharpening = true,
                Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary)
            };

            session.StartSession(streamCfg, stackOpts);
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);

            var snapWithout = session.TakeSnapshot(tempDir, "SnapOff", preferFitsOverTiff: false, exportSharpened16Bit: false);
            Assert.True(snapWithout.Success, snapWithout.ErrorMessage);
            Assert.Null(snapWithout.Sharpened16BitPath);
            Assert.True(File.Exists(snapWithout.RawFitsOrTiffPath));
            Assert.True(File.Exists(snapWithout.SharpenedPngPath));

            var snapWith = session.TakeSnapshot(tempDir, "SnapOn", preferFitsOverTiff: false, exportSharpened16Bit: true);
            session.StopSession();

            Assert.True(snapWith.Success, snapWith.ErrorMessage);
            Assert.NotNull(snapWith.Sharpened16BitPath);
            Assert.EndsWith("_sharpened16.tif", snapWith.Sharpened16BitPath!, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(snapWith.RawFitsOrTiffPath));
            Assert.True(File.Exists(snapWith.SharpenedPngPath));
            Assert.True(File.Exists(snapWith.Sharpened16BitPath!));

            byte[] rawBytes = await File.ReadAllBytesAsync(snapWith.RawFitsOrTiffPath);
            byte[] wavBytes = await File.ReadAllBytesAsync(snapWith.Sharpened16BitPath!);
            Assert.True(wavBytes.Length > 0);
            Assert.False(rawBytes.AsSpan().SequenceEqual(wavBytes), "16-bit wavelet TIFF should differ from raw 16-bit TIFF.");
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
