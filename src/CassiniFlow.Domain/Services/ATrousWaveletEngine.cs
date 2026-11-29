using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Moteur d'ondelettes À Trous dyadique haute performance (noyau séparable B3-spline [1, 4, 6, 4, 1]/16)
/// avec cache de pyramide zero-allocation pour une réponse instantanée (&lt; 1 ms) aux curseurs,
/// débruitage adaptatif MAD/Wiener, mode Luminance Rec.709 YCbCr et mode Linked/Unlinked.
/// </summary>
public sealed unsafe class ATrousWaveletEngine : IDisposable
{
    private const int Layers = LiveWaveletSettings.LayerCount;

    // Facteurs théoriques de propagation du bruit blanc gaussien pour B3-spline À Trous
    private static readonly float[] B3NoiseFactors = [0.8907f, 0.2007f, 0.0855f, 0.0412f, 0.0205f, 0.0102f];

    private readonly object _lock = new();
    private bool _disposed;

    // Buffers réutilisables loués dans ArrayPool<float>.Shared
    private float[]? _lumaOrPlane;
    private float[]? _cbPlane;
    private float[]? _crPlane;
    private float[]? _cbWork;
    private float[]? _crWork;
    private float[]? _tempH;
    private float[]? _smooth;
    private float[]? _recon;
    private readonly float[]?[] _detailPlanes = new float[Layers][];
    private float[]? _residualPlane;
    private readonly float[] _madScratch = new float[2048];
    private int _allocatedSamples;
    private int _allocatedPixelCount;

    // Signature du cache pyramide (Unlinked)
    private bool _cacheValid;
    private long _cachedStackVersion = -1;
    private int _cachedWidth;
    private int _cachedHeight;
    private int _cachedChannels;
    private int _cachedPlaneCount;
    private bool _cachedLuminanceOnly;
    private long _cachedAdcSignature;
    private float _cachedSigma0;

    public void InvalidateCache()
    {
        lock (_lock)
        {
            _cacheValid = false;
            _cachedStackVersion = -1;
        }
    }

    public AstroFrame Process(AstroFrame input, long stackVersion, long adcSignature, LiveWaveletSettings settings)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled || settings.BypassForCompare || input.Width < 8 || input.Height < 8)
        {
            return input;
        }

        // Court-circuit identité si tous les curseurs sont neutres et aucun débruitage actif
        if (IsIdentitySettings(settings))
        {
            return input;
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int w = input.Width;
            int h = input.Height;
            int ch = input.Channels;
            int pixelCount = w * h;
            bool lumaOnly = ch == 3 && settings.LuminanceOnly;
            int planeCount = lumaOnly ? 1 : ch;
            int totalSamples = pixelCount * planeCount;

            EnsureBuffers(pixelCount, totalSamples);

            var dst = input.Clone();

            if (settings.LinkedWavelets)
            {
                // Le mode Linked cascade les détails modifiés dans le signal avant l'échelle suivante
                _cacheValid = false;
                ExtractInputPlanes(input.Data, w, h, ch, lumaOnly);
                RunLinkedWavelets(w, h, planeCount, totalSamples, settings);
                ApplyChromaDenoiseIfNeeded(w, h, ch, lumaOnly, settings);
                ReconstructOutputData(dst.Data, input.Data, w, h, ch, lumaOnly, settings);
                return dst;
            }

            // Mode Unlinked avec cache de pyramide sur (StackVersion, géométrie, AdcSignature)
            bool hit = _cacheValid
                    && stackVersion > 0
                    && _cachedStackVersion == stackVersion
                    && _cachedWidth == w
                    && _cachedHeight == h
                    && _cachedChannels == ch
                    && _cachedPlaneCount == planeCount
                    && _cachedLuminanceOnly == lumaOnly
                    && _cachedAdcSignature == adcSignature;

            if (!hit)
            {
                ExtractInputPlanes(input.Data, w, h, ch, lumaOnly);
                DecomposeUnlinkedPyramid(w, h, planeCount, totalSamples);
                _cachedSigma0 = EstimateSigmaFromFirstDetail(totalSamples);

                _cachedStackVersion = stackVersion;
                _cachedWidth = w;
                _cachedHeight = h;
                _cachedChannels = ch;
                _cachedPlaneCount = planeCount;
                _cachedLuminanceOnly = lumaOnly;
                _cachedAdcSignature = adcSignature;
                _cacheValid = true;
            }

            ReconstructUnlinkedFromCache(totalSamples, settings, _cachedSigma0);
            ApplyChromaDenoiseIfNeeded(w, h, ch, lumaOnly, settings);
            ReconstructOutputData(dst.Data, input.Data, w, h, ch, lumaOnly, settings);
            return dst;
        }
    }

    private static bool IsIdentitySettings(LiveWaveletSettings s)
    {
        if (s.FineDenoise > 1e-4 || s.ChromaDenoise > 1e-4 || Math.Abs(s.Saturation - 1.0) > 1e-3)
            return false;

        for (int i = 0; i < Layers && i < s.Layers.Length; i++)
        {
            var l = s.Layers[i];
            if (!l.Enabled) return false;
            if (Math.Abs(l.Sharpen - 1.0) > 1e-4 || l.Denoise > 1e-4) return false;
        }
        return true;
    }

    private void EnsureBuffers(int pixelCount, int totalSamples)
    {
        if (_allocatedPixelCount < pixelCount)
        {
            ReturnArray(ref _cbPlane);
            ReturnArray(ref _crPlane);
            ReturnArray(ref _cbWork);
            ReturnArray(ref _crWork);
            _cbPlane = ArrayPool<float>.Shared.Rent(pixelCount);
            _crPlane = ArrayPool<float>.Shared.Rent(pixelCount);
            _cbWork = ArrayPool<float>.Shared.Rent(pixelCount);
            _crWork = ArrayPool<float>.Shared.Rent(pixelCount);
            _allocatedPixelCount = pixelCount;
            _cacheValid = false;
        }

        if (_allocatedSamples < totalSamples)
        {
            ReturnArray(ref _lumaOrPlane);
            ReturnArray(ref _tempH);
            ReturnArray(ref _smooth);
            ReturnArray(ref _recon);
            ReturnArray(ref _residualPlane);
            for (int i = 0; i < Layers; i++) ReturnArray(ref _detailPlanes[i]);

            _lumaOrPlane = ArrayPool<float>.Shared.Rent(totalSamples);
            _tempH = ArrayPool<float>.Shared.Rent(totalSamples);
            _smooth = ArrayPool<float>.Shared.Rent(totalSamples);
            _recon = ArrayPool<float>.Shared.Rent(totalSamples);
            _residualPlane = ArrayPool<float>.Shared.Rent(totalSamples);
            for (int i = 0; i < Layers; i++) _detailPlanes[i] = ArrayPool<float>.Shared.Rent(totalSamples);

            _allocatedSamples = totalSamples;
            _cacheValid = false;
        }
    }

    private void ExtractInputPlanes(ushort[] src, int w, int h, int ch, bool lumaOnly)
    {
        int pixelCount = w * h;
        fixed (ushort* pSrc = src)
        fixed (float* pPlane = _lumaOrPlane!)
        fixed (float* pCb = _cbPlane!)
        fixed (float* pCr = _crPlane!)
        {
            if (ch == 1)
            {
                for (int i = 0; i < pixelCount; i++) pPlane[i] = pSrc[i];
            }
            else if (lumaOnly)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    int idx = i * 3;
                    float r = pSrc[idx];
                    float g = pSrc[idx + 1];
                    float b = pSrc[idx + 2];

                    float y = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                    pPlane[i] = y;
                    pCb[i] = b - y;
                    pCr[i] = r - y;
                }
            }
            else
            {
                // Plan-par-plan (R, G, B contigus par plan) pour vectorisation SIMD directe
                float* pR = pPlane;
                float* pG = pPlane + pixelCount;
                float* pB = pPlane + pixelCount * 2;
                for (int i = 0; i < pixelCount; i++)
                {
                    int idx = i * 3;
                    pR[i] = pSrc[idx];
                    pG[i] = pSrc[idx + 1];
                    pB[i] = pSrc[idx + 2];
                }
            }
        }
    }

    private void DecomposeUnlinkedPyramid(int w, int h, int planeCount, int totalSamples)
    {
        int pixelCount = w * h;
        Buffer.BlockCopy(_lumaOrPlane!, 0, _residualPlane!, 0, totalSamples * sizeof(float));

        for (int k = 0; k < Layers; k++)
        {
            int stride = 1 << k;
            for (int p = 0; p < planeCount; p++)
            {
                int off = p * pixelCount;
                ConvolveB3Separable(_residualPlane!, _tempH!, _smooth!, w, h, stride, off);
            }

            // w_k = c_k - c_{k+1}, puis c_{k+1} devient le nouveau résidu
            float[] detail = _detailPlanes[k]!;
            fixed (float* pRes = _residualPlane!)
            fixed (float* pSmo = _smooth!)
            fixed (float* pDet = detail)
            {
                int i = 0;
                if (Vector.IsHardwareAccelerated)
                {
                    int vecSize = Vector<float>.Count;
                    for (; i <= totalSamples - vecSize; i += vecSize)
                    {
                        var vr = Vector.Load(pRes + i);
                        var vs = Vector.Load(pSmo + i);
                        Vector.Store(vr - vs, pDet + i);
                        Vector.Store(vs, pRes + i);
                    }
                }
                for (; i < totalSamples; i++)
                {
                    float s = pSmo[i];
                    pDet[i] = pRes[i] - s;
                    pRes[i] = s;
                }
            }
        }
    }

    private void ReconstructUnlinkedFromCache(int totalSamples, LiveWaveletSettings settings, float sigma0)
    {
        Buffer.BlockCopy(_residualPlane!, 0, _recon!, 0, totalSamples * sizeof(float));

        for (int k = 0; k < Layers; k++)
        {
            var layer = k < settings.Layers.Length ? settings.Layers[k] : new WaveletLayerSettings();
            if (!layer.Enabled) continue;

            float gain = (float)Math.Clamp(layer.Sharpen, 0.0, 15.0);
            float effDenoise = ComputeEffectiveLayerDenoise(k, layer.Denoise, settings.FineDenoise);
            float tau = effDenoise * 3.0f * sigma0 * B3NoiseFactors[k];
            float tauSq = tau * tau;
            bool applyDenoise = tau > 1e-3f;

            fixed (float* pRec = _recon!)
            fixed (float* pDet = _detailPlanes[k]!)
            {
                int i = 0;
                if (Vector.IsHardwareAccelerated && !applyDenoise)
                {
                    int vecSize = Vector<float>.Count;
                    var vGain = new Vector<float>(gain);
                    for (; i <= totalSamples - vecSize; i += vecSize)
                    {
                        var vr = Vector.Load(pRec + i);
                        var vd = Vector.Load(pDet + i);
                        Vector.Store(vr + vd * vGain, pRec + i);
                    }
                }
                else if (Vector.IsHardwareAccelerated && applyDenoise)
                {
                    int vecSize = Vector<float>.Count;
                    var vGain = new Vector<float>(gain);
                    var vTauSq = new Vector<float>(tauSq);
                    var vEps = new Vector<float>(1e-6f);
                    for (; i <= totalSamples - vecSize; i += vecSize)
                    {
                        var vr = Vector.Load(pRec + i);
                        var vd = Vector.Load(pDet + i);
                        var vdSq = vd * vd;
                        var shrink = vdSq / (vdSq + vTauSq + vEps);
                        Vector.Store(vr + vd * shrink * vGain, pRec + i);
                    }
                }

                for (; i < totalSamples; i++)
                {
                    float d = pDet[i];
                    if (applyDenoise)
                    {
                        float d2 = d * d;
                        d *= d2 / (d2 + tauSq + 1e-6f);
                    }
                    pRec[i] += d * gain;
                }
            }
        }
    }

    private void RunLinkedWavelets(int w, int h, int planeCount, int totalSamples, LiveWaveletSettings settings)
    {
        int pixelCount = w * h;
        Buffer.BlockCopy(_lumaOrPlane!, 0, _recon!, 0, totalSamples * sizeof(float));

        float sigma0 = 0f;
        for (int k = 0; k < Layers; k++)
        {
            int stride = 1 << k;
            for (int p = 0; p < planeCount; p++)
            {
                int off = p * pixelCount;
                ConvolveB3Separable(_recon!, _tempH!, _smooth!, w, h, stride, off);
            }

            if (k == 0)
            {
                // Estimer sigma0 sur |recon - smooth|
                fixed (float* pCur = _recon!)
                fixed (float* pSmo = _smooth!)
                fixed (float* pDet0 = _detailPlanes[0]!)
                {
                    for (int i = 0; i < totalSamples; i++) pDet0[i] = pCur[i] - pSmo[i];
                }
                sigma0 = EstimateSigmaFromFirstDetail(totalSamples);
            }

            var layer = k < settings.Layers.Length ? settings.Layers[k] : new WaveletLayerSettings();
            float gain = layer.Enabled ? (float)Math.Clamp(layer.Sharpen, 0.0, 15.0) : 1.0f;
            float effDenoise = layer.Enabled ? ComputeEffectiveLayerDenoise(k, layer.Denoise, settings.FineDenoise) : 0f;
            float tau = effDenoise * 3.0f * sigma0 * B3NoiseFactors[k];
            float tauSq = tau * tau;
            bool applyDenoise = tau > 1e-3f;

            fixed (float* pCur = _recon!)
            fixed (float* pSmo = _smooth!)
            {
                for (int i = 0; i < totalSamples; i++)
                {
                    float s = pSmo[i];
                    float d = pCur[i] - s;
                    if (applyDenoise)
                    {
                        float d2 = d * d;
                        d *= d2 / (d2 + tauSq + 1e-6f);
                    }
                    pCur[i] = s + d * gain;
                }
            }
        }
    }

    private static float ComputeEffectiveLayerDenoise(int layerIndex, double layerDenoise, double globalFineDenoise)
    {
        double fineBoost = layerIndex switch
        {
            0 => globalFineDenoise,
            1 => globalFineDenoise * 0.5,
            _ => 0.0
        };
        return (float)Math.Clamp(layerDenoise + fineBoost, 0.0, 1.0);
    }

    private float EstimateSigmaFromFirstDetail(int totalSamples)
    {
        float[] det0 = _detailPlanes[0]!;
        int sampleMax = Math.Min(_madScratch.Length, totalSamples);
        if (sampleMax < 16) return 0f;

        // Ignorer le fond de ciel exactement nul (clampé par NormalizeBackground) pour éviter median == 0 sur planètes
        int step = Math.Max(1, totalSamples / (sampleMax * 2));
        int count = 0;
        fixed (float* pDet = det0)
        {
            for (int i = 0; i < totalSamples && count < sampleMax; i += step)
            {
                float a = MathF.Abs(pDet[i]);
                if (a > 1e-3f)
                {
                    _madScratch[count++] = a;
                }
            }
        }

        if (count < 8) return 0f;
        Array.Sort(_madScratch, 0, count);
        // 20e percentile pour éviter que les bords planétaires à fort contraste ne gonflent sigma0 sur un stack frais
        float lowScale = _madScratch[count / 5];
        return MathF.Min(1200f, 1.4826f * lowScale);
    }

    private void ApplyChromaDenoiseIfNeeded(int w, int h, int ch, bool lumaOnly, LiveWaveletSettings settings)
    {
        if (ch != 3 || !lumaOnly) return;

        int pixelCount = w * h;
        Buffer.BlockCopy(_cbPlane!, 0, _cbWork!, 0, pixelCount * sizeof(float));
        Buffer.BlockCopy(_crPlane!, 0, _crWork!, 0, pixelCount * sizeof(float));

        if (settings.ChromaDenoise <= 1e-3) return;

        float amount = (float)Math.Clamp(settings.ChromaDenoise, 0.0, 1.0);
        ConvolveB3Separable(_cbPlane!, _tempH!, _smooth!, w, h, 1, 0);
        if (amount > 0.5f)
        {
            ConvolveB3Separable(_smooth!, _tempH!, _cbWork!, w, h, 2, 0);
        }
        else
        {
            Buffer.BlockCopy(_smooth!, 0, _cbWork!, 0, pixelCount * sizeof(float));
        }

        ConvolveB3Separable(_crPlane!, _tempH!, _smooth!, w, h, 1, 0);
        if (amount > 0.5f)
        {
            ConvolveB3Separable(_smooth!, _tempH!, _crWork!, w, h, 2, 0);
        }
        else
        {
            Buffer.BlockCopy(_smooth!, 0, _crWork!, 0, pixelCount * sizeof(float));
        }

        fixed (float* pCbOrig = _cbPlane!)
        fixed (float* pCrOrig = _crPlane!)
        fixed (float* pCbOut = _cbWork!)
        fixed (float* pCrOut = _crWork!)
        {
            for (int i = 0; i < pixelCount; i++)
            {
                pCbOut[i] = pCbOrig[i] + (pCbOut[i] - pCbOrig[i]) * amount;
                pCrOut[i] = pCrOrig[i] + (pCrOut[i] - pCrOrig[i]) * amount;
            }
        }
    }

    private static void ConvolveB3Separable(
        float[] src,
        float[] tempH,
        float[] dst,
        int w,
        int h,
        int stride,
        int planeOffset)
    {
        const float inv16 = 1.0f / 16.0f;
        int s1 = stride;
        int s2 = stride * 2;

        fixed (float* pSrcBase = src)
        fixed (float* pTmpBase = tempH)
        fixed (float* pDstBase = dst)
        {
            float* pSrc = pSrcBase + planeOffset;
            float* pTmp = pTmpBase + planeOffset;
            float* pDst = pDstBase + planeOffset;

            // Passe horizontale : [1, 4, 6, 4, 1] / 16
            for (int y = 0; y < h; y++)
            {
                float* sRow = pSrc + y * w;
                float* tRow = pTmp + y * w;

                int x = 0;
                int xSafeStart = Math.Min(w, s2);
                for (; x < xSafeStart; x++)
                {
                    float v0 = sRow[MirrorIndex(x - s2, w)];
                    float v1 = sRow[MirrorIndex(x - s1, w)];
                    float v2 = sRow[x];
                    float v3 = sRow[MirrorIndex(x + s1, w)];
                    float v4 = sRow[MirrorIndex(x + s2, w)];
                    tRow[x] = (v0 + 4.0f * v1 + 6.0f * v2 + 4.0f * v3 + v4) * inv16;
                }

                int xSafeEnd = Math.Max(xSafeStart, w - s2);
                for (; x < xSafeEnd; x++)
                {
                    tRow[x] = (sRow[x - s2] + 4.0f * sRow[x - s1] + 6.0f * sRow[x] + 4.0f * sRow[x + s1] + sRow[x + s2]) * inv16;
                }

                for (; x < w; x++)
                {
                    float v0 = sRow[MirrorIndex(x - s2, w)];
                    float v1 = sRow[MirrorIndex(x - s1, w)];
                    float v2 = sRow[x];
                    float v3 = sRow[MirrorIndex(x + s1, w)];
                    float v4 = sRow[MirrorIndex(x + s2, w)];
                    tRow[x] = (v0 + 4.0f * v1 + 6.0f * v2 + 4.0f * v3 + v4) * inv16;
                }
            }

            // Passe verticale : [1, 4, 6, 4, 1] / 16
            for (int y = 0; y < h; y++)
            {
                int y0 = MirrorIndex(y - s2, h) * w;
                int y1 = MirrorIndex(y - s1, h) * w;
                int y2 = y * w;
                int y3 = MirrorIndex(y + s1, h) * w;
                int y4 = MirrorIndex(y + s2, h) * w;

                float* r0 = pTmp + y0;
                float* r1 = pTmp + y1;
                float* r2 = pTmp + y2;
                float* r3 = pTmp + y3;
                float* r4 = pTmp + y4;
                float* dRow = pDst + y2;

                int x = 0;
                if (Vector.IsHardwareAccelerated)
                {
                    int vecSize = Vector<float>.Count;
                    var v4f = new Vector<float>(4.0f);
                    var v6f = new Vector<float>(6.0f);
                    var vInv16 = new Vector<float>(inv16);
                    for (; x <= w - vecSize; x += vecSize)
                    {
                        var sum = Vector.Load(r0 + x)
                                + v4f * Vector.Load(r1 + x)
                                + v6f * Vector.Load(r2 + x)
                                + v4f * Vector.Load(r3 + x)
                                + Vector.Load(r4 + x);
                        Vector.Store(sum * vInv16, dRow + x);
                    }
                }

                for (; x < w; x++)
                {
                    dRow[x] = (r0[x] + 4.0f * r1[x] + 6.0f * r2[x] + 4.0f * r3[x] + r4[x]) * inv16;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MirrorIndex(int idx, int max)
    {
        if (max <= 1) return 0;
        while (idx < 0 || idx >= max)
        {
            if (idx < 0) idx = -idx;
            if (idx >= max) idx = 2 * max - 2 - idx;
        }
        return idx;
    }

    private void ReconstructOutputData(ushort[] dst, ushort[] orig, int w, int h, int ch, bool lumaOnly, LiveWaveletSettings settings)
    {
        int pixelCount = w * h;
        float mix = (float)Math.Clamp(settings.GlobalMix, 0.0, 1.0);
        float sat = (float)Math.Clamp(settings.Saturation, 0.2, 2.5);

        fixed (ushort* pDst = dst)
        fixed (ushort* pOrig = orig)
        fixed (float* pRec = _recon!)
        fixed (float* pCb = _cbWork!)
        fixed (float* pCr = _crWork!)
        {
            if (ch == 1)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    float val = mix >= 0.999f ? pRec[i] : (pOrig[i] + (pRec[i] - pOrig[i]) * mix);
                    int iv = (int)(val + 0.5f);
                    pDst[i] = (ushort)(iv < 0 ? 0 : (iv > 65535 ? 65535 : iv));
                }
            }
            else if (lumaOnly)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    int idx = i * 3;
                    float yNew = pRec[i];
                    float cb = pCb[i] * sat;
                    float cr = pCr[i] * sat;
                    float r = yNew + cr;
                    float b = yNew + cb;
                    float g = (yNew - 0.2126f * r - 0.0722f * b) * (1.0f / 0.7152f);

                    if (mix < 0.999f)
                    {
                        r = pOrig[idx] + (r - pOrig[idx]) * mix;
                        g = pOrig[idx + 1] + (g - pOrig[idx + 1]) * mix;
                        b = pOrig[idx + 2] + (b - pOrig[idx + 2]) * mix;
                    }

                    int ir = (int)(r + 0.5f);
                    int ig = (int)(g + 0.5f);
                    int ib = (int)(b + 0.5f);
                    pDst[idx] = (ushort)(ir < 0 ? 0 : (ir > 65535 ? 65535 : ir));
                    pDst[idx + 1] = (ushort)(ig < 0 ? 0 : (ig > 65535 ? 65535 : ig));
                    pDst[idx + 2] = (ushort)(ib < 0 ? 0 : (ib > 65535 ? 65535 : ib));
                }
            }
            else
            {
                float* pR = pRec;
                float* pG = pRec + pixelCount;
                float* pB = pRec + pixelCount * 2;
                for (int i = 0; i < pixelCount; i++)
                {
                    int idx = i * 3;
                    float r = pR[i];
                    float g = pG[i];
                    float b = pB[i];
                    if (mix < 0.999f)
                    {
                        r = pOrig[idx] + (r - pOrig[idx]) * mix;
                        g = pOrig[idx + 1] + (g - pOrig[idx + 1]) * mix;
                        b = pOrig[idx + 2] + (b - pOrig[idx + 2]) * mix;
                    }

                    int ir = (int)(r + 0.5f);
                    int ig = (int)(g + 0.5f);
                    int ib = (int)(b + 0.5f);
                    pDst[idx] = (ushort)(ir < 0 ? 0 : (ir > 65535 ? 65535 : ir));
                    pDst[idx + 1] = (ushort)(ig < 0 ? 0 : (ig > 65535 ? 65535 : ig));
                    pDst[idx + 2] = (ushort)(ib < 0 ? 0 : (ib > 65535 ? 65535 : ib));
                }
            }
        }
    }

    private static void ReturnArray(ref float[]? array)
    {
        if (array is not null)
        {
            ArrayPool<float>.Shared.Return(array);
            array = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _cacheValid = false;
            ReturnArray(ref _lumaOrPlane);
            ReturnArray(ref _cbPlane);
            ReturnArray(ref _crPlane);
            ReturnArray(ref _cbWork);
            ReturnArray(ref _crWork);
            ReturnArray(ref _tempH);
            ReturnArray(ref _smooth);
            ReturnArray(ref _recon);
            ReturnArray(ref _residualPlane);
            for (int i = 0; i < Layers; i++) ReturnArray(ref _detailPlanes[i]);
            _allocatedSamples = 0;
            _allocatedPixelCount = 0;
        }
    }
}
