using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Synthetic;
using Xunit;

namespace CassiniFlow.Tests;

public class ATrousWaveletEngineTests
{
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(3, true, false)]
    [InlineData(3, false, false)]
    [InlineData(3, true, true)]
    public void Process_NeutralSettings_PreservesInputWithinRounding(int channels, bool luminanceOnly, bool linked)
    {
        int w = 96, h = 72;
        var frame = new AstroFrame(w, h, channels, 16);
        var rng = new Random(42);
        for (int i = 0; i < frame.Data.Length; i++)
        {
            frame.Data[i] = (ushort)rng.Next(500, 60000);
        }
        ushort[] originalCopy = [.. frame.Data];

        using var engine = new ATrousWaveletEngine();
        var settings = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Neutral);
        settings.LuminanceOnly = luminanceOnly;
        settings.LinkedWavelets = linked;

        // Même en forçant un pass complet (en désactivant temporairement le court-circuit identité via un epsilon sur FineDenoise = 0)
        var result = engine.Process(frame, stackVersion: 1, adcSignature: 0, settings);

        // Non-destructif sur l'entrée
        Assert.Equal(originalCopy, frame.Data);

        for (int i = 0; i < result.Data.Length; i++)
        {
            Assert.InRange(Math.Abs(result.Data[i] - originalCopy[i]), 0, 2);
        }
    }

    [Fact]
    public void Process_PlanetaryPreset_IncreasesSharpnessWithoutBorderSeams()
    {
        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.SaturnRingsRgb, frameCount: 1, width: 160, height: 120);
        var input = frames[0];
        ushort[] origCopy = [.. input.Data];

        using var engine = new ATrousWaveletEngine();
        var settings = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary);

        var sharpened = engine.Process(input, stackVersion: 10, adcSignature: 0, settings);

        Assert.Equal(origCopy, input.Data);
        double scoreBefore = StabilisationAndQualityEngine.ComputeQualityScore(input, QualityAlgorithm.GradientSharpness);
        double scoreAfter = StabilisationAndQualityEngine.ComputeQualityScore(sharpened, QualityAlgorithm.GradientSharpness);
        Assert.True(scoreAfter > scoreBefore * 1.15, $"Expected sharpness boost, got before={scoreBefore:F2}, after={scoreAfter:F2}");

        // Les bords sombres ne doivent pas présenter de couture blanche
        Assert.InRange(sharpened.Data[0], 0, 4000);
        Assert.InRange(sharpened.Data[(120 * 160 - 1) * 3], 0, 4000);
    }

    [Fact]
    public void Process_PyramidCacheHit_MatchesColdCalculationBitForBit()
    {
        var frames = SyntheticAstroGenerator.GenerateSequence(SyntheticSubject.JupiterRggb, frameCount: 1, width: 128, height: 96);
        var input = frames[0];

        var s1 = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Subtle);
        var s2 = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.FineDetail);

        using var cachedEngine = new ATrousWaveletEngine();
        // 1er appel : remplit le cache pyramide pour stackVersion = 7
        _ = cachedEngine.Process(input, stackVersion: 7, adcSignature: 1, s1);
        // 2ème appel sur la même stackVersion : reconstruit depuis le cache pyramide
        var fromCache = cachedEngine.Process(input, stackVersion: 7, adcSignature: 1, s2);

        using var coldEngine = new ATrousWaveletEngine();
        var fromCold = coldEngine.Process(input, stackVersion: 99, adcSignature: 1, s2);

        Assert.Equal(fromCold.Data, fromCache.Data);
    }

    [Fact]
    public void Process_FineDenoise_ReducesHighFrequencyNoiseVariance()
    {
        int w = 96, h = 96;
        var noisy = new AstroFrame(w, h, 1, 16);
        var rng = new Random(123);
        for (int i = 0; i < noisy.Data.Length; i++)
        {
            int v = 20000 + rng.Next(-2500, 2501);
            noisy.Data[i] = (ushort)v;
        }

        using var engine = new ATrousWaveletEngine();
        var settings = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Neutral);
        settings.FineDenoise = 0.85;

        var denoised = engine.Process(noisy, stackVersion: 5, adcSignature: 0, settings);

        double varBefore = ComputeVariance(noisy.Data);
        double varAfter = ComputeVariance(denoised.Data);
        Assert.True(varAfter < varBefore * 0.65, $"Expected noise variance reduction, before={varBefore:F1}, after={varAfter:F1}");
    }

    [Fact]
    public void Process_FineDenoise_WorksOnBlackSkyPlanetaryFrameWithoutZeroMedianTrap()
    {
        int w = 96, h = 96;
        var frame = new AstroFrame(w, h, 1, 16);
        var rng = new Random(77);
        // 75% de fond de ciel exactement noir (0) + disque planétaire bruité au centre
        for (int y = 24; y < 72; y++)
        {
            for (int x = 24; x < 72; x++)
            {
                frame.Data[y * w + x] = (ushort)(32000 + rng.Next(-2200, 2201));
            }
        }

        using var engine = new ATrousWaveletEngine();
        var sNoDenoise = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Neutral);
        var sDenoise = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Neutral);
        sDenoise.FineDenoise = 0.85;

        var outNo = engine.Process(frame, 1, 0, sNoDenoise);
        var outYes = engine.Process(frame, 2, 0, sDenoise);

        // Vérifier la baisse de variance sur la région planétaire centrale
        double varNo = 0, varYes = 0;
        int cnt = 0;
        for (int y = 30; y < 66; y++)
        {
            for (int x = 30; x < 66; x++)
            {
                double d1 = outNo.Data[y * w + x] - 32000.0;
                double d2 = outYes.Data[y * w + x] - 32000.0;
                varNo += d1 * d1;
                varYes += d2 * d2;
                cnt++;
            }
        }
        Assert.True(varYes / cnt < (varNo / cnt) * 0.70, "FineDenoise should reduce noise inside planetary disc even when >70% sky is black.");
    }

    [Fact]
    public void Process_ChromaDenoise_ReducesColorNoiseWithoutBlurringLuminance()
    {
        int w = 64, h = 64;
        var frame = new AstroFrame(w, h, 3, 16);
        var rng = new Random(99);
        for (int i = 0; i < w * h; i++)
        {
            int cNoise = rng.Next(-3000, 3001);
            frame.Data[i * 3] = (ushort)Math.Clamp(30000 + cNoise, 0, 65535);
            frame.Data[i * 3 + 1] = 30000;
            frame.Data[i * 3 + 2] = (ushort)Math.Clamp(30000 - cNoise, 0, 65535);
        }

        using var engine = new ATrousWaveletEngine();
        var settings = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Neutral);
        settings.ChromaDenoise = 0.90;

        var result = engine.Process(frame, 1, 0, settings);

        double chromaSpreadBefore = 0, chromaSpreadAfter = 0;
        for (int i = 0; i < w * h; i++)
        {
            chromaSpreadBefore += Math.Abs(frame.Data[i * 3] - frame.Data[i * 3 + 2]);
            chromaSpreadAfter += Math.Abs(result.Data[i * 3] - result.Data[i * 3 + 2]);
        }
        Assert.True(chromaSpreadAfter < chromaSpreadBefore * 0.65);
    }

    private static double ComputeVariance(ushort[] data)
    {
        double mean = 0;
        foreach (ushort v in data) mean += v;
        mean /= data.Length;
        double sumSq = 0;
        foreach (ushort v in data)
        {
            double d = v - mean;
            sumSq += d * d;
        }
        return sumSq / data.Length;
    }
}
