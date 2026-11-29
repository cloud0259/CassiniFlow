using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Processeur d'améliorations visuelles non destructives pour l'affichage Live :
/// déconvolution de luminance (Richardson-Lucy / Wiener régularisé Tikhonov),
/// filtre bilatéral rapide préservant les contours (guidé par luminance sur RVB),
/// et colorisation fausse couleur Solaire H-Alpha.
/// Thread-safe et sans allocation de buffers internes en régime permanent via <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed unsafe class LiveEnhancementProcessor : IDisposable
{
    private const int HAlphaLutSize = 1024;

    private readonly object _lock = new();
    private bool _disposed;

    private float[]? _luma;
    private float[]? _cb;
    private float[]? _cr;
    private float[]? _workA;
    private float[]? _workB;
    private float[]? _workC;
    private float[]? _tempH;
    private int _allocatedPixels;

    private readonly ushort[] _hAlphaLut = new ushort[HAlphaLutSize * 3];
    private double _cachedHAlphaContrast = double.NaN;

    /// <summary>
    /// Applique les améliorations non destructives configurées dans <paramref name="settings"/> sans modifier <paramref name="displayFrame"/>.
    /// Retourne <paramref name="displayFrame"/> sans allocation si aucun traitement n'est actif.
    /// </summary>
    public AstroFrame ApplyDisplayEnhancements(AstroFrame displayFrame, LiveEnhancementSettings settings)
    {
        ArgumentNullException.ThrowIfNull(displayFrame);
        ArgumentNullException.ThrowIfNull(settings);

        bool runDeconv = settings.DeconvolutionMode != LiveDeconvolutionMode.None
            && settings.DeconvolutionStrength > 0.001
            && settings.DeconvolutionIterations >= 1;
        bool runBilateral = settings.EnableBilateralFilter && settings.BilateralStrength > 0.001;
        bool runHAlpha = settings.EnableSolarHAlphaColorize;

        if (!runDeconv && !runBilateral && !runHAlpha)
        {
            return displayFrame;
        }

        int w = displayFrame.Width;
        int h = displayFrame.Height;
        int ch = displayFrame.Channels;
        int pixelCount = w > 0 && h > 0 ? w * h : 0;
        if (w < 8 || h < 8 || (ch != 1 && ch != 3) || displayFrame.Data.Length < pixelCount * ch)
        {
            return displayFrame;
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!runDeconv && !runBilateral && runHAlpha)
            {
                return ApplySolarHAlphaColorizeLocked(displayFrame, settings.HAlphaContrast);
            }

            EnsureBuffers(pixelCount, ch == 3 && !runHAlpha);

            ExtractLuminanceAndChroma(displayFrame.Data, pixelCount, ch, !runHAlpha);

            if (runDeconv)
            {
                if (settings.DeconvolutionMode == LiveDeconvolutionMode.RichardsonLucy)
                {
                    RunRichardsonLucy(w, h, pixelCount, settings.DeconvolutionIterations, settings.DeconvolutionStrength);
                }
                else
                {
                    RunSpatialWiener(w, h, pixelCount, settings.DeconvolutionIterations, settings.DeconvolutionStrength);
                }
            }

            if (runHAlpha)
            {
                float[] lumaSource = _luma!;
                if (runBilateral)
                {
                    RunBilateralMono(w, h, settings.BilateralSpatialRadius, settings.BilateralStrength, _luma!, _workA!);
                    lumaSource = _workA!;
                }

                return RenderHAlphaFromLuma(displayFrame, w, h, pixelCount, lumaSource, settings.HAlphaContrast);
            }

            var dst = new AstroFrame(w, h, ch, displayFrame.OriginalBitDepth)
            {
                FrameIndex = displayFrame.FrameIndex,
                IsBayerRaw = displayFrame.IsBayerRaw,
                BayerPattern = displayFrame.BayerPattern,
                TimestampUtc = displayFrame.TimestampUtc,
                QualityScore = displayFrame.QualityScore,
                DetectedCentroidX = displayFrame.DetectedCentroidX,
                DetectedCentroidY = displayFrame.DetectedCentroidY
            };

            if (ch == 1)
            {
                float[] srcLuma = _luma!;
                if (runBilateral)
                {
                    RunBilateralMono(w, h, settings.BilateralSpatialRadius, settings.BilateralStrength, _luma!, _workA!);
                    srcLuma = _workA!;
                }

                fixed (float* pSrc = srcLuma)
                fixed (ushort* pDst = dst.Data)
                {
                    for (int p = 0; p < pixelCount; p++)
                    {
                        int iv = (int)(pSrc[p] + 0.5f);
                        pDst[p] = (ushort)(iv < 0 ? 0 : (iv > 65535 ? 65535 : iv));
                    }
                }
            }
            else
            {
                if (runBilateral)
                {
                    if (runDeconv)
                    {
                        ReconstructRgbPlanesFromYCbCr(pixelCount, _luma!, _cb!, _cr!, _workA!, _workB!, _workC!);
                    }
                    else
                    {
                        ExtractRgbPlanes(displayFrame.Data, pixelCount, _workA!, _workB!, _workC!);
                    }

                    RunJointBilateralRgb(w, h, settings.BilateralSpatialRadius, settings.BilateralStrength,
                        _luma!, _workA!, _workB!, _workC!, dst.Data);
                }
                else
                {
                    ReconstructRgbToUshort(pixelCount, _luma!, _cb!, _cr!, dst.Data);
                }
            }

            return dst;
        }
    }

    /// <summary>
    /// Applique une colorisation fausse couleur Solaire H-Alpha sans modifier <paramref name="frame"/>.
    /// Promeut automatiquement les trames 1 canal en RVB 3 canaux (<c>IsBayerRaw = false</c>).
    /// </summary>
    public AstroFrame ApplySolarHAlphaColorize(AstroFrame frame, double contrast = 1.0)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int pixelCount = w > 0 && h > 0 ? w * h : 0;
        if (pixelCount <= 0 || (ch != 1 && ch != 3) || frame.Data.Length < pixelCount * ch)
        {
            return frame;
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ApplySolarHAlphaColorizeLocked(frame, contrast);
        }
    }

    private AstroFrame ApplySolarHAlphaColorizeLocked(AstroFrame frame, double contrast)
    {
        EnsureHAlphaLut(contrast);

        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int pixelCount = w * h;

        var dst = new AstroFrame(w, h, 3, frame.OriginalBitDepth)
        {
            FrameIndex = frame.FrameIndex,
            IsBayerRaw = false,
            BayerPattern = frame.BayerPattern,
            TimestampUtc = frame.TimestampUtc,
            QualityScore = frame.QualityScore,
            DetectedCentroidX = frame.DetectedCentroidX,
            DetectedCentroidY = frame.DetectedCentroidY
        };

        fixed (ushort* pSrc = frame.Data)
        fixed (ushort* pDst = dst.Data)
        fixed (ushort* pLut = _hAlphaLut)
        {
            if (ch == 1)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int lutIdx = ((pSrc[p] * (HAlphaLutSize - 1)) / 65535) * 3;
                    int dstIdx = p * 3;
                    pDst[dstIdx] = pLut[lutIdx];
                    pDst[dstIdx + 1] = pLut[lutIdx + 1];
                    pDst[dstIdx + 2] = pLut[lutIdx + 2];
                }
            }
            else
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int srcIdx = p * 3;
                    int luma16 = (pSrc[srcIdx] * 77 + pSrc[srcIdx + 1] * 150 + pSrc[srcIdx + 2] * 29) >> 8;
                    if (luma16 > 65535) luma16 = 65535;
                    int lutIdx = ((luma16 * (HAlphaLutSize - 1)) / 65535) * 3;
                    pDst[srcIdx] = pLut[lutIdx];
                    pDst[srcIdx + 1] = pLut[lutIdx + 1];
                    pDst[srcIdx + 2] = pLut[lutIdx + 2];
                }
            }
        }

        return dst;
    }

    private AstroFrame RenderHAlphaFromLuma(AstroFrame srcFrame, int w, int h, int pixelCount, float[] lumaSource, double contrast)
    {
        EnsureHAlphaLut(contrast);

        var dst = new AstroFrame(w, h, 3, srcFrame.OriginalBitDepth)
        {
            FrameIndex = srcFrame.FrameIndex,
            IsBayerRaw = false,
            BayerPattern = srcFrame.BayerPattern,
            TimestampUtc = srcFrame.TimestampUtc,
            QualityScore = srcFrame.QualityScore,
            DetectedCentroidX = srcFrame.DetectedCentroidX,
            DetectedCentroidY = srcFrame.DetectedCentroidY
        };

        const float scale = (HAlphaLutSize - 1) / 65535.0f;
        fixed (float* pLuma = lumaSource)
        fixed (ushort* pDst = dst.Data)
        fixed (ushort* pLut = _hAlphaLut)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                float v = pLuma[p];
                int lutBin = (int)(v * scale + 0.5f);
                if (lutBin < 0) lutBin = 0;
                else if (lutBin >= HAlphaLutSize) lutBin = HAlphaLutSize - 1;
                int lutIdx = lutBin * 3;
                int dstIdx = p * 3;
                pDst[dstIdx] = pLut[lutIdx];
                pDst[dstIdx + 1] = pLut[lutIdx + 1];
                pDst[dstIdx + 2] = pLut[lutIdx + 2];
            }
        }

        return dst;
    }

    private void EnsureHAlphaLut(double contrast)
    {
        if (!double.IsFinite(contrast))
        {
            contrast = 1.0;
        }

        double clamped = Math.Clamp(contrast, 0.4, 2.5);
        if (Math.Abs(clamped - _cachedHAlphaContrast) < 1e-4)
        {
            return;
        }

        _cachedHAlphaContrast = clamped;
        double gamma = 1.0 / clamped;

        for (int i = 0; i < HAlphaLutSize; i++)
        {
            double t = i / (double)(HAlphaLutSize - 1);
            if (t <= 0.0)
            {
                _hAlphaLut[0] = 0;
                _hAlphaLut[1] = 0;
                _hAlphaLut[2] = 0;
                continue;
            }

            double tc = Math.Pow(t, gamma);

            // Palette H-Alpha solaire : noir -> cramoisi profond -> orange-rouge H-Alpha -> jaune doré -> blanc chaud
            double r, g, b;
            if (tc < 0.35)
            {
                double u = tc / 0.35;
                r = 0.85 * u;
                g = 0.08 * u * u;
                b = 0.01 * u;
            }
            else if (tc < 0.72)
            {
                double u = (tc - 0.35) / 0.37;
                r = 0.85 + 0.15 * u;
                g = 0.08 + 0.54 * u;
                b = 0.01 + 0.09 * u;
            }
            else
            {
                double u = (tc - 0.72) / 0.28;
                r = 1.0;
                g = 0.62 + 0.38 * u;
                b = 0.10 + 0.82 * u * u;
            }

            int idx = i * 3;
            _hAlphaLut[idx] = (ushort)Math.Clamp((int)(r * 65535.0 + 0.5), 0, 65535);
            _hAlphaLut[idx + 1] = (ushort)Math.Clamp((int)(g * 65535.0 + 0.5), 0, 65535);
            _hAlphaLut[idx + 2] = (ushort)Math.Clamp((int)(b * 65535.0 + 0.5), 0, 65535);
        }
    }

    private void ExtractLuminanceAndChroma(ushort[] data, int pixelCount, int ch, bool keepChroma)
    {
        fixed (ushort* pSrc = data)
        fixed (float* pLuma = _luma)
        {
            if (ch == 1)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    pLuma[p] = pSrc[p];
                }
                return;
            }

            if (!keepChroma)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    pLuma[p] = 0.2126f * pSrc[idx] + 0.7152f * pSrc[idx + 1] + 0.0722f * pSrc[idx + 2];
                }
                return;
            }

            fixed (float* pCb = _cb)
            fixed (float* pCr = _cr)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    float r = pSrc[idx];
                    float g = pSrc[idx + 1];
                    float b = pSrc[idx + 2];
                    float y = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    pLuma[p] = y;
                    pCb[p] = b - y;
                    pCr[p] = r - y;
                }
            }
        }
    }

    private static void ExtractRgbPlanes(ushort[] data, int pixelCount, float[] rPlane, float[] gPlane, float[] bPlane)
    {
        fixed (ushort* pSrc = data)
        fixed (float* pR = rPlane)
        fixed (float* pG = gPlane)
        fixed (float* pB = bPlane)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                int idx = p * 3;
                pR[p] = pSrc[idx];
                pG[p] = pSrc[idx + 1];
                pB[p] = pSrc[idx + 2];
            }
        }
    }

    private static void ReconstructRgbPlanesFromYCbCr(
        int pixelCount,
        float[] luma,
        float[] cb,
        float[] cr,
        float[] rPlane,
        float[] gPlane,
        float[] bPlane)
    {
        const float invG = 1.0f / 0.7152f;
        fixed (float* pY = luma)
        fixed (float* pCb = cb)
        fixed (float* pCr = cr)
        fixed (float* pR = rPlane)
        fixed (float* pG = gPlane)
        fixed (float* pB = bPlane)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                float y = pY[p];
                float r = y + pCr[p];
                float b = y + pCb[p];
                float g = (y - 0.2126f * r - 0.0722f * b) * invG;
                pR[p] = Math.Clamp(r, 0f, 65535f);
                pG[p] = Math.Clamp(g, 0f, 65535f);
                pB[p] = Math.Clamp(b, 0f, 65535f);
            }
        }
    }

    private static void ReconstructRgbToUshort(int pixelCount, float[] luma, float[] cb, float[] cr, ushort[] dstData)
    {
        const float invG = 1.0f / 0.7152f;
        fixed (float* pY = luma)
        fixed (float* pCb = cb)
        fixed (float* pCr = cr)
        fixed (ushort* pDst = dstData)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                float y = pY[p];
                float r = y + pCr[p];
                float b = y + pCb[p];
                float g = (y - 0.2126f * r - 0.0722f * b) * invG;

                int ir = (int)(r + 0.5f);
                int ig = (int)(g + 0.5f);
                int ib = (int)(b + 0.5f);

                int idx = p * 3;
                pDst[idx] = (ushort)(ir < 0 ? 0 : (ir > 65535 ? 65535 : ir));
                pDst[idx + 1] = (ushort)(ig < 0 ? 0 : (ig > 65535 ? 65535 : ig));
                pDst[idx + 2] = (ushort)(ib < 0 ? 0 : (ib > 65535 ? 65535 : ib));
            }
        }
    }

    private void RunRichardsonLucy(int w, int h, int pixelCount, int iterations, double strength)
    {
        int iters = Math.Clamp(iterations, 1, 15);
        float blend = (float)Math.Clamp(strength, 0.0, 2.0);

        float[] obs = _luma!;
        float[] est = _workA!;
        float[] blur = _workB!;
        float[] ratio = _workC!;

        Array.Copy(obs, est, pixelCount);

        fixed (float* pObs = obs)
        fixed (float* pEst = est)
        fixed (float* pBlur = blur)
        fixed (float* pRatio = ratio)
        fixed (float* pTemp = _tempH)
        {
            for (int it = 0; it < iters; it++)
            {
                ConvolvePsf5x5(pEst, pTemp, pBlur, w, h);

                for (int p = 0; p < pixelCount; p++)
                {
                    float r = pObs[p] / (pBlur[p] + 1.0f);
                    pRatio[p] = r > 4.0f ? 4.0f : r;
                }

                ConvolvePsf5x5(pRatio, pTemp, pBlur, w, h); // réutilise pBlur pour corr

                for (int p = 0; p < pixelCount; p++)
                {
                    float next = pEst[p] * pBlur[p];
                    pEst[p] = next < 0f ? 0f : (next > 65535f ? 65535f : next);
                }
            }

            for (int p = 0; p < pixelCount; p++)
            {
                float blended = pObs[p] + (pEst[p] - pObs[p]) * blend;
                pObs[p] = blended < 0f ? 0f : (blended > 65535f ? 65535f : blended);
            }
        }
    }

    private void RunSpatialWiener(int w, int h, int pixelCount, int iterations, double strength)
    {
        int iters = Math.Clamp(iterations, 1, 15);
        float blend = (float)Math.Clamp(strength, 0.0, 2.0);
        // Régularisation Tikhonov inversement proportionnelle à la force (plus de force -> moins d'amortissement, tout en bornant le bruit)
        float lambda = Math.Clamp(0.32f - 0.14f * Math.Min(1.5f, blend), 0.04f, 0.35f);
        const float alpha = 0.65f;

        float[] obs = _luma!;
        float[] est = _workA!;
        float[] blur = _workB!;
        float[] residual = _workC!;

        Array.Copy(obs, est, pixelCount);

        fixed (float* pObs = obs)
        fixed (float* pEst = est)
        fixed (float* pBlur = blur)
        fixed (float* pRes = residual)
        fixed (float* pTemp = _tempH)
        {
            for (int it = 0; it < iters; it++)
            {
                ConvolvePsf5x5(pEst, pTemp, pBlur, w, h);

                for (int p = 0; p < pixelCount; p++)
                {
                    pRes[p] = pObs[p] - pBlur[p];
                }

                // Adjoint PSF (symétrique) sur le résidu
                ConvolvePsf5x5(pRes, pTemp, pRes, w, h);

                for (int p = 0; p < pixelCount; p++)
                {
                    float lap = pEst[p] - pBlur[p];
                    float next = pEst[p] + alpha * (pRes[p] - lambda * lap);
                    pEst[p] = next < 0f ? 0f : (next > 65535f ? 65535f : next);
                }
            }

            for (int p = 0; p < pixelCount; p++)
            {
                float blended = pObs[p] + (pEst[p] - pObs[p]) * blend;
                pObs[p] = blended < 0f ? 0f : (blended > 65535f ? 65535f : blended);
            }
        }
    }

    /// <summary>
    /// Convolution séparable 5x5 B3-spline / Gaussienne <c>[1, 4, 6, 4, 1] / 16</c> accélérée SIMD avec gestion miroir aux bords.
    /// </summary>
    private static void ConvolvePsf5x5(float* src, float* tempH, float* dst, int w, int h)
    {
        const float k0 = 1.0f / 16.0f;
        const float k1 = 4.0f / 16.0f;
        const float k2 = 6.0f / 16.0f;

        // Passe horizontale
        for (int y = 0; y < h; y++)
        {
            float* sRow = src + y * w;
            float* tRow = tempH + y * w;

            int x = 0;
            for (; x < 2 && x < w; x++)
            {
                tRow[x] = k0 * (sRow[MirrorIndex(x - 2, w)] + sRow[MirrorIndex(x + 2, w)])
                        + k1 * (sRow[MirrorIndex(x - 1, w)] + sRow[MirrorIndex(x + 1, w)])
                        + k2 * sRow[x];
            }

            int interiorEnd = w - 2;
            if (Vector.IsHardwareAccelerated && interiorEnd - x >= Vector<float>.Count)
            {
                int vecSize = Vector<float>.Count;
                var vk0 = new Vector<float>(k0);
                var vk1 = new Vector<float>(k1);
                var vk2 = new Vector<float>(k2);

                for (; x <= interiorEnd - vecSize; x += vecSize)
                {
                    var vm2 = Unsafe.ReadUnaligned<Vector<float>>(sRow + x - 2);
                    var vm1 = Unsafe.ReadUnaligned<Vector<float>>(sRow + x - 1);
                    var vc = Unsafe.ReadUnaligned<Vector<float>>(sRow + x);
                    var vp1 = Unsafe.ReadUnaligned<Vector<float>>(sRow + x + 1);
                    var vp2 = Unsafe.ReadUnaligned<Vector<float>>(sRow + x + 2);

                    var sum = vk0 * (vm2 + vp2) + vk1 * (vm1 + vp1) + vk2 * vc;
                    Unsafe.WriteUnaligned(tRow + x, sum);
                }
            }

            for (; x < interiorEnd; x++)
            {
                tRow[x] = k0 * (sRow[x - 2] + sRow[x + 2])
                        + k1 * (sRow[x - 1] + sRow[x + 1])
                        + k2 * sRow[x];
            }

            for (; x < w; x++)
            {
                tRow[x] = k0 * (sRow[MirrorIndex(x - 2, w)] + sRow[MirrorIndex(x + 2, w)])
                        + k1 * (sRow[MirrorIndex(x - 1, w)] + sRow[MirrorIndex(x + 1, w)])
                        + k2 * sRow[x];
            }
        }

        // Passe verticale
        for (int y = 0; y < h; y++)
        {
            float* rM2 = tempH + MirrorIndex(y - 2, h) * w;
            float* rM1 = tempH + MirrorIndex(y - 1, h) * w;
            float* rC = tempH + y * w;
            float* rP1 = tempH + MirrorIndex(y + 1, h) * w;
            float* rP2 = tempH + MirrorIndex(y + 2, h) * w;
            float* dRow = dst + y * w;

            int x = 0;
            if (Vector.IsHardwareAccelerated && w >= Vector<float>.Count)
            {
                int vecSize = Vector<float>.Count;
                var vk0 = new Vector<float>(k0);
                var vk1 = new Vector<float>(k1);
                var vk2 = new Vector<float>(k2);

                for (; x <= w - vecSize; x += vecSize)
                {
                    var vm2 = Unsafe.ReadUnaligned<Vector<float>>(rM2 + x);
                    var vm1 = Unsafe.ReadUnaligned<Vector<float>>(rM1 + x);
                    var vc = Unsafe.ReadUnaligned<Vector<float>>(rC + x);
                    var vp1 = Unsafe.ReadUnaligned<Vector<float>>(rP1 + x);
                    var vp2 = Unsafe.ReadUnaligned<Vector<float>>(rP2 + x);

                    var sum = vk0 * (vm2 + vp2) + vk1 * (vm1 + vp1) + vk2 * vc;
                    Unsafe.WriteUnaligned(dRow + x, sum);
                }
            }

            for (; x < w; x++)
            {
                dRow[x] = k0 * (rM2[x] + rP2[x])
                        + k1 * (rM1[x] + rP1[x])
                        + k2 * rC[x];
            }
        }
    }

    private static void RunBilateralMono(int w, int h, int radius, double strength, float[] src, float[] dst)
    {
        int r = Math.Clamp(radius, 1, 4);
        int diam = r * 2 + 1;
        float str = (float)Math.Clamp(strength, 0.0, 2.0);
        float sigmaSpace = Math.Max(0.75f, r * 0.85f);
        float sigmaRange = 800.0f + 12000.0f * str;

        Span<float> spatialWeights = stackalloc float[81];
        BuildSpatialWeights(r, sigmaSpace, spatialWeights);

        Span<float> rangeLut = stackalloc float[256];
        BuildRangeLut(sigmaRange, rangeLut);

        fixed (float* pSrc = src)
        fixed (float* pDst = dst)
        fixed (float* pSpace = spatialWeights)
        fixed (float* pRange = rangeLut)
        {
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float center = pSrc[row + x];
                    float sumW = 0f;
                    float sumVal = 0f;

                    for (int ky = -r; ky <= r; ky++)
                    {
                        int sy = Math.Clamp(y + ky, 0, h - 1);
                        int sRow = sy * w;
                        int kRow = (ky + r) * diam;

                        for (int kx = -r; kx <= r; kx++)
                        {
                            int sx = Math.Clamp(x + kx, 0, w - 1);
                            float sample = pSrc[sRow + sx];
                            int diff8 = ((int)MathF.Abs(sample - center)) >> 8;
                            if (diff8 > 255) diff8 = 255;

                            float wt = pSpace[kRow + (kx + r)] * pRange[diff8];
                            sumW += wt;
                            sumVal += wt * sample;
                        }
                    }

                    pDst[row + x] = sumW > 1e-6f ? (sumVal / sumW) : center;
                }
            }
        }
    }

    private static void RunJointBilateralRgb(
        int w,
        int h,
        int radius,
        double strength,
        float[] lumaGuide,
        float[] rPlane,
        float[] gPlane,
        float[] bPlane,
        ushort[] dstData)
    {
        int r = Math.Clamp(radius, 1, 4);
        int diam = r * 2 + 1;
        float str = (float)Math.Clamp(strength, 0.0, 2.0);
        float sigmaSpace = Math.Max(0.75f, r * 0.85f);
        float sigmaRange = 800.0f + 12000.0f * str;

        Span<float> spatialWeights = stackalloc float[81];
        BuildSpatialWeights(r, sigmaSpace, spatialWeights);

        Span<float> rangeLut = stackalloc float[256];
        BuildRangeLut(sigmaRange, rangeLut);

        fixed (float* pY = lumaGuide)
        fixed (float* pR = rPlane)
        fixed (float* pG = gPlane)
        fixed (float* pB = bPlane)
        fixed (ushort* pDst = dstData)
        fixed (float* pSpace = spatialWeights)
        fixed (float* pRange = rangeLut)
        {
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int centerIdx = row + x;
                    float centerY = pY[centerIdx];
                    float sumW = 0f;
                    float sumR = 0f;
                    float sumG = 0f;
                    float sumB = 0f;

                    for (int ky = -r; ky <= r; ky++)
                    {
                        int sy = Math.Clamp(y + ky, 0, h - 1);
                        int sRow = sy * w;
                        int kRow = (ky + r) * diam;

                        for (int kx = -r; kx <= r; kx++)
                        {
                            int sx = Math.Clamp(x + kx, 0, w - 1);
                            int sIdx = sRow + sx;
                            int diff8 = ((int)MathF.Abs(pY[sIdx] - centerY)) >> 8;
                            if (diff8 > 255) diff8 = 255;

                            float wt = pSpace[kRow + (kx + r)] * pRange[diff8];
                            sumW += wt;
                            sumR += wt * pR[sIdx];
                            sumG += wt * pG[sIdx];
                            sumB += wt * pB[sIdx];
                        }
                    }

                    int outIdx = centerIdx * 3;
                    if (sumW > 1e-6f)
                    {
                        float invW = 1.0f / sumW;
                        int ir = (int)(sumR * invW + 0.5f);
                        int ig = (int)(sumG * invW + 0.5f);
                        int ib = (int)(sumB * invW + 0.5f);
                        pDst[outIdx] = (ushort)(ir < 0 ? 0 : (ir > 65535 ? 65535 : ir));
                        pDst[outIdx + 1] = (ushort)(ig < 0 ? 0 : (ig > 65535 ? 65535 : ig));
                        pDst[outIdx + 2] = (ushort)(ib < 0 ? 0 : (ib > 65535 ? 65535 : ib));
                    }
                    else
                    {
                        pDst[outIdx] = (ushort)Math.Clamp((int)(pR[centerIdx] + 0.5f), 0, 65535);
                        pDst[outIdx + 1] = (ushort)Math.Clamp((int)(pG[centerIdx] + 0.5f), 0, 65535);
                        pDst[outIdx + 2] = (ushort)Math.Clamp((int)(pB[centerIdx] + 0.5f), 0, 65535);
                    }
                }
            }
        }
    }

    private static void BuildSpatialWeights(int radius, float sigmaSpace, Span<float> weights)
    {
        int diam = radius * 2 + 1;
        float invTwoSigmaSq = 1.0f / (2.0f * sigmaSpace * sigmaSpace);
        for (int ky = -radius; ky <= radius; ky++)
        {
            int kRow = (ky + radius) * diam;
            for (int kx = -radius; kx <= radius; kx++)
            {
                weights[kRow + (kx + radius)] = MathF.Exp(-(kx * kx + ky * ky) * invTwoSigmaSq);
            }
        }
    }

    private static void BuildRangeLut(float sigmaRange, Span<float> rangeLut)
    {
        float invTwoSigmaSq = 1.0f / (2.0f * sigmaRange * sigmaRange);
        for (int i = 0; i < 256; i++)
        {
            float d16 = i * 257.0f;
            rangeLut[i] = MathF.Exp(-(d16 * d16) * invTwoSigmaSq);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MirrorIndex(int idx, int size)
    {
        if (idx < 0) return -idx < size ? -idx : size - 1;
        if (idx >= size)
        {
            int m = 2 * size - 2 - idx;
            return m >= 0 ? m : 0;
        }
        return idx;
    }

    private void EnsureBuffers(int pixelCount, bool needChroma)
    {
        if (pixelCount > _allocatedPixels)
        {
            ReturnPoolArray(ref _luma);
            ReturnPoolArray(ref _cb);
            ReturnPoolArray(ref _cr);
            ReturnPoolArray(ref _workA);
            ReturnPoolArray(ref _workB);
            ReturnPoolArray(ref _workC);
            ReturnPoolArray(ref _tempH);

            _luma = ArrayPool<float>.Shared.Rent(pixelCount);
            _workA = ArrayPool<float>.Shared.Rent(pixelCount);
            _workB = ArrayPool<float>.Shared.Rent(pixelCount);
            _workC = ArrayPool<float>.Shared.Rent(pixelCount);
            _tempH = ArrayPool<float>.Shared.Rent(pixelCount);
            if (needChroma)
            {
                _cb = ArrayPool<float>.Shared.Rent(pixelCount);
                _cr = ArrayPool<float>.Shared.Rent(pixelCount);
            }
            _allocatedPixels = pixelCount;
            return;
        }

        if (_luma is null) _luma = ArrayPool<float>.Shared.Rent(_allocatedPixels);
        if (_workA is null) _workA = ArrayPool<float>.Shared.Rent(_allocatedPixels);
        if (_workB is null) _workB = ArrayPool<float>.Shared.Rent(_allocatedPixels);
        if (_workC is null) _workC = ArrayPool<float>.Shared.Rent(_allocatedPixels);
        if (_tempH is null) _tempH = ArrayPool<float>.Shared.Rent(_allocatedPixels);
        if (needChroma)
        {
            _cb ??= ArrayPool<float>.Shared.Rent(_allocatedPixels);
            _cr ??= ArrayPool<float>.Shared.Rent(_allocatedPixels);
        }
    }

    private static void ReturnPoolArray(ref float[]? array)
    {
        if (array is not null)
        {
            ArrayPool<float>.Shared.Return(array);
            array = null;
        }
    }

    /// <summary>
    /// Libère tous les buffers temporaires loués dans <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReturnPoolArray(ref _luma);
            ReturnPoolArray(ref _cb);
            ReturnPoolArray(ref _cr);
            ReturnPoolArray(ref _workA);
            ReturnPoolArray(ref _workB);
            ReturnPoolArray(ref _workC);
            ReturnPoolArray(ref _tempH);
            _allocatedPixels = 0;
        }
    }
}
