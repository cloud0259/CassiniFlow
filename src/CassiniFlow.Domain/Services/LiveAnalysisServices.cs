using System.Buffers;
using System.Numerics;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Résultat d'un étirement automatique d'histogramme (niveaux noir/blanc 8-bit).
/// </summary>
public readonly record struct AutoStretchResult(byte BlackPoint8Bit, byte WhitePoint8Bit);

/// <summary>
/// Gains RVB calculés par la balance des blancs automatique.
/// </summary>
public readonly record struct AutoWhiteBalanceResult(double GainR, double GainG, double GainB);

/// <summary>
/// Services d'analyse temps réel du domaine pour l'affichage Live :
/// Auto-Stretch par percentiles, Auto White Balance (Gray-World / Planetary) et surlignage des pixels surexposés.
/// </summary>
public static unsafe class LiveAnalysisService
{
    /// <summary>
    /// Calcule les points noir/blanc optimaux à partir d'un histogramme existant (avec gestion du cas petite planète sur ciel noir).
    /// </summary>
    public static AutoStretchResult ComputeAutoStretch(LiveHistogramData histogram)
    {
        ArgumentNullException.ThrowIfNull(histogram);

        if (histogram.TotalPixels <= 0)
        {
            return new AutoStretchResult(0, 255);
        }

        // Garde contre histogramme plat
        if (histogram.Max8Bit <= histogram.Min8Bit)
        {
            return new AutoStretchResult(0, 255);
        }

        int bp = Math.Clamp((int)histogram.PercentileLow8Bit, 0, 240);
        int wp;

        if (histogram.PercentileHigh8Bit > bp + 10)
        {
            wp = histogram.PercentileHigh8Bit;
        }
        else if (histogram.Max8Bit > bp + 5)
        {
            // Cas petite planète sur grand fond de ciel sombre : calculer le 99e percentile des pixels utiles (> bp + 4)
            int startBin = Math.Min(255, bp + 5);
            long fgTotal = 0;
            int[] lum = histogram.Luminance;
            for (int i = startBin; i < LiveHistogramData.BinCount; i++)
            {
                fgTotal += lum[i];
            }

            if (fgTotal > 0)
            {
                long target = Math.Max(1L, (long)(fgTotal * 0.99));
                long cum = 0;
                int fgWp = histogram.Max8Bit;
                for (int i = startBin; i < LiveHistogramData.BinCount; i++)
                {
                    cum += lum[i];
                    if (cum >= target)
                    {
                        fgWp = i;
                        break;
                    }
                }
                wp = fgWp;
                if (wp <= bp + 4)
                {
                    wp = histogram.Max8Bit;
                }
            }
            else
            {
                wp = histogram.Max8Bit;
            }
        }
        else
        {
            return new AutoStretchResult(0, 255);
        }

        wp = Math.Clamp(wp, Math.Min(255, bp + 5), 255);
        return new AutoStretchResult((byte)bp, (byte)wp);
    }

    /// <summary>
    /// Calcule les points noir/blanc optimaux directement depuis une trame sans conserver d'instance d'histogramme.
    /// </summary>
    public static AutoStretchResult ComputeAutoStretch(AstroFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var hist = LiveHistogramData.Compute(frame);
        return ComputeAutoStretch(hist);
    }

    /// <summary>
    /// Calcule les gains R/G/B de balance des blancs automatique selon le mode <paramref name="mode"/>.
    /// </summary>
    public static AutoWhiteBalanceResult ComputeAutoWhiteBalance(AstroFrame frame, AutoWhiteBalanceMode mode)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (mode == AutoWhiteBalanceMode.None || frame.Channels != 3 || frame.Width <= 0 || frame.Height <= 0)
        {
            return new AutoWhiteBalanceResult(1.0, 1.0, 1.0);
        }

        int pixelCount = frame.Width * frame.Height;
        if (pixelCount <= 0 || frame.Data.Length < pixelCount * 3)
        {
            return new AutoWhiteBalanceResult(1.0, 1.0, 1.0);
        }

        if (mode == AutoWhiteBalanceMode.Planetary)
        {
            ushort thresh16 = (ushort)(StabilisationAndQualityEngine.EstimateAutoThreshold8Bit(frame) * 257);
            const ushort sat16 = 65000;

            double sumR = 0, sumG = 0, sumB = 0;
            int count = 0;

            fixed (ushort* pData = frame.Data)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    ushort r = pData[idx];
                    ushort g = pData[idx + 1];
                    ushort b = pData[idx + 2];
                    ushort maxC = r >= g ? (r >= b ? r : b) : (g >= b ? g : b);

                    if (maxC >= thresh16 && maxC < sat16)
                    {
                        sumR += r;
                        sumG += g;
                        sumB += b;
                        count++;
                    }
                }
            }

            if (count >= 16)
            {
                return NormalizeChannelGains(sumR / count, sumG / count, sumB / count);
            }
        }

        // GrayWorld (ou repli si trop peu de pixels planétaires qualifiés)
        double gwR = 0, gwG = 0, gwB = 0;
        fixed (ushort* pData = frame.Data)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                int idx = p * 3;
                gwR += pData[idx];
                gwG += pData[idx + 1];
                gwB += pData[idx + 2];
            }
        }

        return NormalizeChannelGains(gwR / pixelCount, gwG / pixelCount, gwB / pixelCount);
    }

    private static AutoWhiteBalanceResult NormalizeChannelGains(double meanR, double meanG, double meanB)
    {
        double avg = (meanR + meanG + meanB) / 3.0;
        if (avg < 1.0)
        {
            return new AutoWhiteBalanceResult(1.0, 1.0, 1.0);
        }

        double gR = Math.Clamp(avg / Math.Max(1.0, meanR), 0.25, 4.0);
        double gG = Math.Clamp(avg / Math.Max(1.0, meanG), 0.25, 4.0);
        double gB = Math.Clamp(avg / Math.Max(1.0, meanB), 0.25, 4.0);
        return new AutoWhiteBalanceResult(gR, gG, gB);
    }

    /// <summary>
    /// Applique les gains R/G/B de manière non destructive sur une copie de la trame (retourne l'entrée si identité ou mono).
    /// </summary>
    public static AstroFrame ApplyWhiteBalanceGains(AstroFrame frame, double gainR, double gainG, double gainB)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.Channels != 3
            || (Math.Abs(gainR - 1.0) < 1e-3 && Math.Abs(gainG - 1.0) < 1e-3 && Math.Abs(gainB - 1.0) < 1e-3))
        {
            return frame;
        }

        var dst = frame.Clone();
        ApplyWhiteBalanceGainsInPlace(dst, gainR, gainG, gainB);
        return dst;
    }

    /// <summary>
    /// Applique les gains R/G/B en place sur une trame RVB 3 canaux.
    /// </summary>
    public static void ApplyWhiteBalanceGainsInPlace(AstroFrame frame, double gainR, double gainG, double gainB)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Channels != 3) return;

        int pixelCount = frame.Width * frame.Height;
        if (pixelCount <= 0 || frame.Data.Length < pixelCount * 3) return;

        float fR = (float)Math.Clamp(gainR, 0.05, 8.0);
        float fG = (float)Math.Clamp(gainG, 0.05, 8.0);
        float fB = (float)Math.Clamp(gainB, 0.05, 8.0);

        fixed (ushort* pData = frame.Data)
        {
            for (int p = 0; p < pixelCount; p++)
            {
                int idx = p * 3;
                int r = (int)(pData[idx] * fR + 0.5f);
                int g = (int)(pData[idx + 1] * fG + 0.5f);
                int b = (int)(pData[idx + 2] * fB + 0.5f);

                pData[idx] = (ushort)(r < 0 ? 0 : (r > 65535 ? 65535 : r));
                pData[idx + 1] = (ushort)(g < 0 ? 0 : (g > 65535 ? 65535 : g));
                pData[idx + 2] = (ushort)(b < 0 ? 0 : (b > 65535 ? 65535 : b));
            }
        }
    }

    /// <summary>
    /// Surligne en rouge vif <c>(65535, 0, 0)</c> les pixels atteignant ou dépassant <paramref name="threshold8Bit"/>.
    /// Retourne <paramref name="frame"/> sans allocation si aucun pixel n'est saturé ; promeut 1-ch vers 3-ch si nécessaire.
    /// </summary>
    public static AstroFrame ApplyOverExposedHighlight(AstroFrame frame, int threshold8Bit = 254)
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

        ushort thresh16 = (ushort)(Math.Clamp(threshold8Bit, 1, 255) * 257);
        bool hasOverexposed = false;

        fixed (ushort* pSrc = frame.Data)
        {
            if (ch == 1)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    if (pSrc[p] >= thresh16)
                    {
                        hasOverexposed = true;
                        break;
                    }
                }
            }
            else
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    if (pSrc[idx] >= thresh16 || pSrc[idx + 1] >= thresh16 || pSrc[idx + 2] >= thresh16)
                    {
                        hasOverexposed = true;
                        break;
                    }
                }
            }
        }

        if (!hasOverexposed)
        {
            return frame;
        }

        if (ch == 3)
        {
            var dst = frame.Clone();
            fixed (ushort* pDst = dst.Data)
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    if (pDst[idx] >= thresh16 || pDst[idx + 1] >= thresh16 || pDst[idx + 2] >= thresh16)
                    {
                        pDst[idx] = 65535;
                        pDst[idx + 1] = 0;
                        pDst[idx + 2] = 0;
                    }
                }
            }
            return dst;
        }
        else
        {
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
            {
                for (int p = 0; p < pixelCount; p++)
                {
                    ushort v = pSrc[p];
                    int idx = p * 3;
                    if (v >= thresh16)
                    {
                        pDst[idx] = 65535;
                        pDst[idx + 1] = 0;
                        pDst[idx + 2] = 0;
                    }
                    else
                    {
                        pDst[idx] = v;
                        pDst[idx + 1] = v;
                        pDst[idx + 2] = v;
                    }
                }
            }
            return dst;
        }
    }
}

/// <summary>
/// Assistant de mise au point en direct (Focus Assistant) multi-stratégies avec historique glissant thread-safe et suivi de pic.
/// </summary>
public sealed unsafe class LiveFocusAssistantService
{
    private readonly object _sync = new();
    private double[] _history = new double[120];
    private int _capacity = 120;
    private int _head;
    private int _count;
    private double _peakScore;
    private LiveFocusMetricStrategy _lastStrategy = LiveFocusMetricStrategy.ContrastEdge;

    /// <summary>
    /// Évalue la netteté de <paramref name="frame"/> selon <paramref name="strategy"/> et met à jour l'historique glissant.
    /// </summary>
    public LiveFocusSnapshot Evaluate(
        AstroFrame frame,
        LiveFocusMetricStrategy strategy,
        int historyCapacity = 120)
    {
        ArgumentNullException.ThrowIfNull(frame);

        var (score, secondary) = ComputeMetric(frame, strategy);
        int cap = Math.Clamp(historyCapacity, 8, 600);

        lock (_sync)
        {
            if (strategy != _lastStrategy)
            {
                _lastStrategy = strategy;
                _peakScore = 0.0;
                _head = 0;
                _count = 0;
            }

            if (cap != _capacity)
            {
                var next = new double[cap];
                int keep = Math.Min(_count, cap);
                int start = _count - keep;
                for (int i = 0; i < keep; i++)
                {
                    int idx = (_head - _count + start + i + _capacity * 2) % _capacity;
                    next[i] = _history[idx];
                }
                _history = next;
                _capacity = cap;
                _count = keep;
                _head = keep % cap;
            }

            _history[_head] = score;
            _head = (_head + 1) % _capacity;
            if (_count < _capacity) _count++;
            if (score > _peakScore) _peakScore = score;

            var snapshotHistory = new double[_count];
            int oldest = (_head - _count + _capacity) % _capacity;
            for (int i = 0; i < _count; i++)
            {
                snapshotHistory[i] = _history[(oldest + i) % _capacity];
            }

            return new LiveFocusSnapshot(score, _peakScore, snapshotHistory, strategy, secondary);
        }
    }

    /// <summary>
    /// Réinitialise uniquement le score pic mémorisé sans effacer la courbe courante.
    /// </summary>
    public void ResetPeak()
    {
        lock (_sync)
        {
            _peakScore = 0.0;
        }
    }

    /// <summary>
    /// Réinitialise complètement l'historique et le score pic.
    /// </summary>
    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_history);
            _head = 0;
            _count = 0;
            _peakScore = 0.0;
        }
    }

    private static (double Score, double? Secondary) ComputeMetric(AstroFrame frame, LiveFocusMetricStrategy strategy)
    {
        if (frame.Width < 8 || frame.Height < 8 || frame.Data.Length < frame.Width * frame.Height * frame.Channels)
        {
            return (0.0, null);
        }

        return strategy switch
        {
            LiveFocusMetricStrategy.ContrastEdge => (ComputeContrastEdge(frame), null),
            LiveFocusMetricStrategy.FourierDetail => (ComputeFourierDetail(frame), null),
            LiveFocusMetricStrategy.HistogramRange => (ComputeHistogramRange(frame), null),
            LiveFocusMetricStrategy.MultiStarFwhm => ComputeMultiStarFwhm(frame),
            LiveFocusMetricStrategy.Bahtinov => ComputeBahtinov(frame),
            _ => (ComputeContrastEdge(frame), null)
        };
    }

    private static double ComputeContrastEdge(AstroFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int sky8 = StabilisationAndQualityEngine.EstimateSkyBackgroundLevel8Bit(frame);
        int fgThresh16 = Math.Clamp(sky8 + 4, 0, 250) * 257;

        double fgSumSq = 0;
        int fgCount = 0;
        double allSumSq = 0;
        int allCount = 0;

        fixed (ushort* pData = frame.Data)
        {
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 1; x < w - 1; x++)
                {
                    int c = SampleLuma16(pData, w, ch, x, y);
                    int l = SampleLuma16(pData, w, ch, x - 1, y);
                    int r = SampleLuma16(pData, w, ch, x + 1, y);
                    int u = SampleLuma16(pData, w, ch, x, y - 1);
                    int d = SampleLuma16(pData, w, ch, x, y + 1);

                    double gx = (r - l) * 0.5;
                    double gy = (d - u) * 0.5;
                    double g2 = gx * gx + gy * gy;

                    allSumSq += g2;
                    allCount++;

                    if (c >= fgThresh16)
                    {
                        fgSumSq += g2;
                        fgCount++;
                    }
                }
            }
        }

        if (fgCount >= 16)
        {
            return Math.Sqrt(fgSumSq / fgCount) / 257.0;
        }

        return allCount > 0 ? Math.Sqrt(allSumSq / allCount) / 257.0 : 0.0;
    }

    private static double ComputeFourierDetail(AstroFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int n = (w >= 64 && h >= 64) ? 64 : ((w >= 32 && h >= 32) ? 32 : 16);
        if (w < n || h < n) return ComputeContrastEdge(frame);

        // Centrer le patch autour du centroïde ou de la zone la plus lumineuse
        var (cx, cy) = FindBrightestCenter(frame, n / 2);
        int x0 = Math.Clamp(cx - n / 2, 0, w - n);
        int y0 = Math.Clamp(cy - n / 2, 0, h - n);

        int count = n * n;
        float[] re = ArrayPool<float>.Shared.Rent(count);
        float[] im = ArrayPool<float>.Shared.Rent(count);

        try
        {
            double mean = 0;
            fixed (ushort* pData = frame.Data)
            {
                for (int y = 0; y < n; y++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        float val = SampleLuma16(pData, w, ch, x0 + x, y0 + y);
                        re[y * n + x] = val;
                        mean += val;
                    }
                }
            }

            float fMean = (float)(mean / count);
            for (int y = 0; y < n; y++)
            {
                float wy = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * y / (n - 1)));
                int row = y * n;
                for (int x = 0; x < n; x++)
                {
                    float wx = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * x / (n - 1)));
                    re[row + x] = (re[row + x] - fMean) * (wx * wy);
                    im[row + x] = 0f;
                }
            }

            // FFT 2D séparable (lignes puis colonnes)
            Span<float> lineRe = stackalloc float[64];
            Span<float> lineIm = stackalloc float[64];

            for (int y = 0; y < n; y++)
            {
                int row = y * n;
                for (int x = 0; x < n; x++)
                {
                    lineRe[x] = re[row + x];
                    lineIm[x] = im[row + x];
                }
                Fft1D(lineRe[..n], lineIm[..n]);
                for (int x = 0; x < n; x++)
                {
                    re[row + x] = lineRe[x];
                    im[row + x] = lineIm[x];
                }
            }

            for (int x = 0; x < n; x++)
            {
                for (int y = 0; y < n; y++)
                {
                    int idx = y * n + x;
                    lineRe[y] = re[idx];
                    lineIm[y] = im[idx];
                }
                Fft1D(lineRe[..n], lineIm[..n]);
                for (int y = 0; y < n; y++)
                {
                    int idx = y * n + x;
                    re[idx] = lineRe[y];
                    im[idx] = lineIm[y];
                }
            }

            double highFreqPower = 0;
            double totalPower = 0;
            double halfN = n * 0.5;
            double rMin = 0.15 * halfN;
            double rMax = 0.85 * halfN;

            for (int ky = 0; ky < n; ky++)
            {
                int sy = ky <= n / 2 ? ky : ky - n;
                for (int kx = 0; kx < n; kx++)
                {
                    int sx = kx <= n / 2 ? kx : kx - n;
                    double r = Math.Sqrt(sx * sx + sy * sy);
                    int idx = ky * n + kx;
                    double pwr = (double)re[idx] * re[idx] + (double)im[idx] * im[idx];
                    totalPower += pwr;
                    if (r >= rMin && r <= rMax)
                    {
                        highFreqPower += pwr;
                    }
                }
            }

            if (totalPower < 1e-6) return 0.0;
            return (highFreqPower / totalPower) * 100.0;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(re);
            ArrayPool<float>.Shared.Return(im);
        }
    }

    private static double ComputeHistogramRange(AstroFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        Span<int> hist = stackalloc int[256];
        hist.Clear();

        int samples = 0;
        fixed (ushort* pData = frame.Data)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int l8 = SampleLuma16(pData, w, ch, x, y) >> 8;
                    hist[l8 < 0 ? 0 : (l8 > 255 ? 255 : l8)]++;
                    samples++;
                }
            }
        }

        if (samples <= 0) return 0.0;

        long p5Target = Math.Max(1L, (long)(samples * 0.05));
        long p50Target = Math.Max(1L, (long)(samples * 0.50));
        long p999Target = Math.Clamp((long)Math.Ceiling(samples * 0.999), 1L, samples);

        long cum = 0;
        int p5 = 0, p50 = 0, p999 = 255;
        bool f5 = false, f50 = false, f999 = false;

        for (int i = 0; i < 256; i++)
        {
            cum += hist[i];
            if (!f5 && cum >= p5Target) { p5 = i; f5 = true; }
            if (!f50 && cum >= p50Target) { p50 = i; f50 = true; }
            if (!f999 && cum >= p999Target) { p999 = i; f999 = true; }
        }

        double span = Math.Max(0, p999 - p5);
        int fgStart = Math.Max(p50, Math.Min(255, p5 + 4));
        double highEnergy = 0;
        long fgCount = 0;
        for (int i = fgStart; i < 256; i++)
        {
            int count = hist[i];
            if (count > 0)
            {
                highEnergy += count * (double)(i * i);
                fgCount += count;
            }
        }

        double fgRms = fgCount > 0 ? Math.Sqrt(highEnergy / fgCount) : 0.0;
        return span + fgRms;
    }

    private static (double Score, double? Secondary) ComputeMultiStarFwhm(AstroFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        if (w < 24 || h < 24) return (ComputeContrastEdge(frame), null);

        // Estimer fond de ciel et bruit local (MAD approché sur bordure)
        int sky16 = StabilisationAndQualityEngine.EstimateSkyBackgroundLevel8Bit(frame) * 257;
        double sumAbsDev = 0;
        int borderSamples = 0;

        fixed (ushort* pData = frame.Data)
        {
            for (int x = 2; x < w - 2; x += 2)
            {
                sumAbsDev += Math.Abs(SampleLuma16(pData, w, ch, x, 2) - sky16);
                sumAbsDev += Math.Abs(SampleLuma16(pData, w, ch, x, h - 3) - sky16);
                borderSamples += 2;
            }
            double mad = borderSamples > 0 ? sumAbsDev / borderSamples : 200.0;
            double sigma = Math.Max(180.0, mad * 1.4826);
            int starThresh = (int)Math.Min(60000.0, sky16 + 5.0 * sigma);

            Span<int> starX = stackalloc int[16];
            Span<int> starY = stackalloc int[16];
            Span<int> starPeak = stackalloc int[16];
            int starCount = 0;

            const int margin = 8;
            for (int y = margin; y < h - margin; y++)
            {
                for (int x = margin; x < w - margin; x++)
                {
                    int val = SampleLuma16(pData, w, ch, x, y);
                    if (val < starThresh || val >= 65000) continue;

                    // Maximum local 3x3 strict/semi-strict
                    if (val < SampleLuma16(pData, w, ch, x - 1, y) || val < SampleLuma16(pData, w, ch, x + 1, y)
                        || val < SampleLuma16(pData, w, ch, x, y - 1) || val < SampleLuma16(pData, w, ch, x, y + 1)
                        || val < SampleLuma16(pData, w, ch, x - 1, y - 1) || val < SampleLuma16(pData, w, ch, x + 1, y - 1)
                        || val < SampleLuma16(pData, w, ch, x - 1, y + 1) || val < SampleLuma16(pData, w, ch, x + 1, y + 1))
                    {
                        continue;
                    }

                    // Vérifier que c'est un pic stellaire isolé et symétrique dans les 8 directions (pas un disque/bord/crête planétaire)
                    double netPeak = val - sky16;
                    double maxRing5 = sky16 + 0.45 * netPeak;
                    double maxRing4 = sky16 + 0.65 * netPeak;
                    if (SampleLuma16(pData, w, ch, x - 5, y) > maxRing5
                        || SampleLuma16(pData, w, ch, x + 5, y) > maxRing5
                        || SampleLuma16(pData, w, ch, x, y - 5) > maxRing5
                        || SampleLuma16(pData, w, ch, x, y + 5) > maxRing5
                        || SampleLuma16(pData, w, ch, x - 4, y - 4) > maxRing5
                        || SampleLuma16(pData, w, ch, x + 4, y - 4) > maxRing5
                        || SampleLuma16(pData, w, ch, x - 4, y + 4) > maxRing5
                        || SampleLuma16(pData, w, ch, x + 4, y + 4) > maxRing5
                        || SampleLuma16(pData, w, ch, x - 4, y) > maxRing4
                        || SampleLuma16(pData, w, ch, x + 4, y) > maxRing4
                        || SampleLuma16(pData, w, ch, x, y - 4) > maxRing4
                        || SampleLuma16(pData, w, ch, x, y + 4) > maxRing4
                        || SampleLuma16(pData, w, ch, x - 3, y - 3) > maxRing4
                        || SampleLuma16(pData, w, ch, x + 3, y - 3) > maxRing4
                        || SampleLuma16(pData, w, ch, x - 3, y + 3) > maxRing4
                        || SampleLuma16(pData, w, ch, x + 3, y + 3) > maxRing4)
                    {
                        continue;
                    }

                    bool tooClose = false;
                    int replaceIdx = -1;
                    for (int s = 0; s < starCount; s++)
                    {
                        int dx = starX[s] - x;
                        int dy = starY[s] - y;
                        if (dx * dx + dy * dy < 64)
                        {
                            tooClose = true;
                            if (val > starPeak[s]) replaceIdx = s;
                            break;
                        }
                    }

                    if (tooClose)
                    {
                        if (replaceIdx >= 0)
                        {
                            starX[replaceIdx] = x;
                            starY[replaceIdx] = y;
                            starPeak[replaceIdx] = val;
                        }
                        continue;
                    }

                    if (starCount < 16)
                    {
                        starX[starCount] = x;
                        starY[starCount] = y;
                        starPeak[starCount] = val;
                        starCount++;
                    }
                    else
                    {
                        int minIdx = 0;
                        for (int s = 1; s < 16; s++)
                        {
                            if (starPeak[s] < starPeak[minIdx]) minIdx = s;
                        }
                        if (val > starPeak[minIdx])
                        {
                            starX[minIdx] = x;
                            starY[minIdx] = y;
                            starPeak[minIdx] = val;
                        }
                    }
                }
            }

            if (starCount == 0)
            {
                return (ComputeContrastEdge(frame), null);
            }

            Span<double> fwhms = stackalloc double[16];
            int validFwhms = 0;
            for (int s = 0; s < starCount; s++)
            {
                double halfMax = sky16 + 0.5 * (starPeak[s] - sky16);
                int halfArea = 0;
                int sx = starX[s];
                int sy = starY[s];
                for (int dy = -7; dy <= 7; dy++)
                {
                    for (int dx = -7; dx <= 7; dx++)
                    {
                        if (SampleLuma16(pData, w, ch, sx + dx, sy + dy) >= halfMax)
                        {
                            halfArea++;
                        }
                    }
                }

                double fwhm = 2.0 * Math.Sqrt(Math.Max(1, halfArea) / Math.PI);
                if (fwhm < 1.0 || fwhm > 10.5)
                {
                    continue;
                }
                fwhms[validFwhms++] = fwhm;
            }

            if (validFwhms == 0)
            {
                return (ComputeContrastEdge(frame), null);
            }

            fwhms[..validFwhms].Sort();
            double medianFwhm = fwhms[validFwhms / 2];
            double score = 100.0 / Math.Max(0.5, medianFwhm);
            return (score, medianFwhm);
        }
    }

    private static (double Score, double? Secondary) ComputeBahtinov(AstroFrame frame)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int roiSize = (w >= 48 && h >= 48) ? 48 : ((w >= 32 && h >= 32) ? 32 : 0);
        if (roiSize == 0) return (ComputeContrastEdge(frame), 0.0);

        var (cx, cy) = FindBrightestCenter(frame, roiSize / 2);
        int half = roiSize / 2;
        int x0 = Math.Clamp(cx - half, 0, w - roiSize);
        int y0 = Math.Clamp(cy - half, 0, h - roiSize);

        int sky16 = StabilisationAndQualityEngine.EstimateSkyBackgroundLevel8Bit(frame) * 257;
        float[] roi = ArrayPool<float>.Shared.Rent(roiSize * roiSize);

        try
        {
            double maxNet = 0;
            fixed (ushort* pData = frame.Data)
            {
                for (int y = 0; y < roiSize; y++)
                {
                    int row = y * roiSize;
                    for (int x = 0; x < roiSize; x++)
                    {
                        float net = Math.Max(0f, SampleLuma16(pData, w, ch, x0 + x, y0 + y) - sky16);
                        roi[row + x] = net;
                        if (net > maxNet) maxNet = net;
                    }
                }
            }

            if (maxNet < 500.0) return (0.0, 0.0);

            // Balayage Radon de -90° à +88° (pas 2°, 90 angles) pour détecter les 3 aigrettes de diffraction
            const int angleCount = 90;
            const int projBins = 49; // offsets r dans [-24..+24]
            const int projMid = 24;

            Span<double> angleEnergy = stackalloc double[angleCount];
            Span<double> anglePeakOffset = stackalloc double[angleCount];
            Span<double> proj = stackalloc double[projBins];

            double roiCenter = (roiSize - 1) * 0.5;
            for (int a = 0; a < angleCount; a++)
            {
                double rad = (-90.0 + a * 2.0) * (Math.PI / 180.0);
                double cosA = Math.Cos(rad);
                double sinA = Math.Sin(rad);
                proj.Clear();

                for (int y = 0; y < roiSize; y++)
                {
                    double dy = y - roiCenter;
                    int row = y * roiSize;
                    for (int x = 0; x < roiSize; x++)
                    {
                        double dx = x - roiCenter;
                        double r = -dx * sinA + dy * cosA;
                        int bin = (int)Math.Round(r) + projMid;
                        if (bin >= 0 && bin < projBins)
                        {
                            proj[bin] += roi[row + x];
                        }
                    }
                }

                // Trouver le pic fin de la projection et l'énergie concentrée
                double sumSq = 0;
                double maxP = 0;
                int maxIdx = projMid;
                for (int b = 1; b < projBins - 1; b++)
                {
                    double p = proj[b];
                    sumSq += p * p;
                    if (p > maxP)
                    {
                        maxP = p;
                        maxIdx = b;
                    }
                }

                // Affinement sub-pixel parabolique du décalage r
                double subBin = maxIdx;
                if (maxIdx > 0 && maxIdx < projBins - 1)
                {
                    double l = proj[maxIdx - 1];
                    double c = proj[maxIdx];
                    double r = proj[maxIdx + 1];
                    double denom = 2.0 * (l - 2.0 * c + r);
                    if (Math.Abs(denom) > 1e-6)
                    {
                        subBin += Math.Clamp((l - r) / denom, -0.5, 0.5);
                    }
                }

                angleEnergy[a] = sumSq;
                anglePeakOffset[a] = subBin - projMid;
            }

            // Extraire les 3 angles dominants séparés d'au moins 10° (5 pas)
            Span<int> topAngles = stackalloc int[3];
            Span<double> topEnergies = stackalloc double[3];
            int found = 0;

            for (int k = 0; k < 3; k++)
            {
                int bestA = -1;
                double bestE = 0;
                for (int a = 0; a < angleCount; a++)
                {
                    bool tooClose = false;
                    for (int prev = 0; prev < found; prev++)
                    {
                        int dA = Math.Abs(a - topAngles[prev]);
                        dA = Math.Min(dA, angleCount - dA);
                        if (dA < 5)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (!tooClose && angleEnergy[a] > bestE)
                    {
                        bestE = angleEnergy[a];
                        bestA = a;
                    }
                }

                if (bestA >= 0)
                {
                    topAngles[found] = bestA;
                    topEnergies[found] = bestE;
                    found++;
                }
            }

            double spikeContrast = Math.Sqrt(topEnergies[0]) / (roiSize * 257.0);
            if (found < 3)
            {
                return (spikeContrast, 0.0);
            }

            // Identifier l'aigrette centrale (angle médian circulaire parmi les 3) et les 2 bras du X
            // Trier les 3 angles dans [-90..90) et tester lequel maximise la symétrie angulaire des deux autres
            int centralIdx = 0;
            double bestSym = double.MaxValue;
            for (int i = 0; i < 3; i++)
            {
                int i1 = (i + 1) % 3;
                int i2 = (i + 2) % 3;
                double d1 = CircularAngleDiffDeg(topAngles[i] * 2.0, topAngles[i1] * 2.0);
                double d2 = CircularAngleDiffDeg(topAngles[i] * 2.0, topAngles[i2] * 2.0);
                double sym = Math.Abs(d1 - d2);
                if (sym < bestSym)
                {
                    bestSym = sym;
                    centralIdx = i;
                }
            }

            int arm1 = (centralIdx + 1) % 3;
            int arm2 = (centralIdx + 2) % 3;

            // Intersection des deux droites X : -x*sin(a) + y*cos(a) = r
            double rad1 = (-90.0 + topAngles[arm1] * 2.0) * (Math.PI / 180.0);
            double rad2 = (-90.0 + topAngles[arm2] * 2.0) * (Math.PI / 180.0);
            double rad0 = (-90.0 + topAngles[centralIdx] * 2.0) * (Math.PI / 180.0);

            double a1 = -Math.Sin(rad1), b1 = Math.Cos(rad1), c1 = anglePeakOffset[topAngles[arm1]];
            double a2 = -Math.Sin(rad2), b2 = Math.Cos(rad2), c2 = anglePeakOffset[topAngles[arm2]];

            double det = a1 * b2 - a2 * b1;
            double deltaPx = 0.0;
            if (Math.Abs(det) > 0.05)
            {
                double ix = (c1 * b2 - c2 * b1) / det;
                double iy = (a1 * c2 - a2 * c1) / det;
                double a0 = -Math.Sin(rad0), b0 = Math.Cos(rad0), c0 = anglePeakOffset[topAngles[centralIdx]];
                deltaPx = Math.Clamp(-ix * Math.Sin(rad0) + iy * Math.Cos(rad0) - c0, -half, half);
                _ = a0;
                _ = b0;
            }

            double score = spikeContrast / (1.0 + Math.Abs(deltaPx));
            return (score, deltaPx);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(roi);
        }
    }

    private static double CircularAngleDiffDeg(double aDeg, double bDeg)
    {
        double d = Math.Abs(aDeg - bDeg) % 180.0;
        return d > 90.0 ? 180.0 - d : d;
    }

    private static (int X, int Y) FindBrightestCenter(AstroFrame frame, int margin)
    {
        int w = frame.Width;
        int h = frame.Height;
        if (frame.DetectedCentroidX >= margin && frame.DetectedCentroidX < w - margin
            && frame.DetectedCentroidY >= margin && frame.DetectedCentroidY < h - margin)
        {
            return (frame.DetectedCentroidX, frame.DetectedCentroidY);
        }

        int ch = frame.Channels;
        int bestX = w / 2;
        int bestY = h / 2;
        int bestVal = -1;

        fixed (ushort* pData = frame.Data)
        {
            int step = (w > 256 || h > 256) ? 2 : 1;
            for (int y = margin; y < h - margin; y += step)
            {
                for (int x = margin; x < w - margin; x += step)
                {
                    int v = SampleLuma16(pData, w, ch, x, y);
                    if (v > bestVal)
                    {
                        bestVal = v;
                        bestX = x;
                        bestY = y;
                    }
                }
            }
        }

        return (bestX, bestY);
    }

    private static int SampleLuma16(ushort* pData, int w, int ch, int x, int y)
    {
        if (ch == 1)
        {
            return pData[y * w + x];
        }
        int idx = (y * w + x) * 3;
        return (pData[idx] * 77 + pData[idx + 1] * 150 + pData[idx + 2] * 29) >> 8;
    }

    private static void Fft1D(Span<float> re, Span<float> im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            float angleStep = -2.0f * MathF.PI / len;
            for (int i = 0; i < n; i += len)
            {
                for (int k = 0; k < half; k++)
                {
                    float ang = angleStep * k;
                    float wRe = MathF.Cos(ang);
                    float wIm = MathF.Sin(ang);

                    int evenIdx = i + k;
                    int oddIdx = evenIdx + half;
                    float tRe = re[oddIdx] * wRe - im[oddIdx] * wIm;
                    float tIm = re[oddIdx] * wIm + im[oddIdx] * wRe;

                    re[oddIdx] = re[evenIdx] - tRe;
                    im[oddIdx] = im[evenIdx] - tIm;
                    re[evenIdx] += tRe;
                    im[evenIdx] += tIm;
                }
            }
        }
    }
}

/// <summary>
/// Moniteur de seeing temps réel : maintient une courbe glissante de qualité atmosphérique,
/// calcule un seuil adaptatif (<c>AutoThreshold</c>) et expose le déclencheur <c>ShouldRecordFrame</c>.
/// </summary>
public sealed class LiveSeeingMonitorService
{
    private readonly object _sync = new();
    private double[] _history = new double[120];
    private double[] _sortScratch = new double[120];
    private int _capacity = 120;
    private int _head;
    private int _count;

    /// <summary>
    /// Enregistre un nouvel échantillon de qualité dans la courbe glissante et calcule la décision d'enregistrement SER.
    /// </summary>
    public LiveSeeingSnapshot RecordSample(double qualityScore, LiveSeeingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!double.IsFinite(qualityScore))
        {
            qualityScore = 0.0;
        }

        int cap = Math.Clamp(settings.HistoryCapacity, 16, 600);
        int smoothWindow = Math.Max(1, settings.SmoothingWindow);

        lock (_sync)
        {
            if (cap != _capacity)
            {
                var next = new double[cap];
                int keep = Math.Min(_count, cap);
                int start = _count - keep;
                for (int i = 0; i < keep; i++)
                {
                    int idx = (_head - _count + start + i + _capacity * 2) % _capacity;
                    next[i] = _history[idx];
                }
                _history = next;
                _sortScratch = new double[cap];
                _capacity = cap;
                _count = keep;
                _head = keep % cap;
            }

            _history[_head] = qualityScore;
            _head = (_head + 1) % _capacity;
            if (_count < _capacity) _count++;

            int win = Math.Min(_count, smoothWindow);
            double sum = 0.0;
            for (int i = 0; i < win; i++)
            {
                int idx = (_head - 1 - i + _capacity) % _capacity;
                sum += _history[idx];
            }
            double rollingAvg = sum / win;

            double threshold;
            if (!settings.AutoThreshold)
            {
                threshold = settings.ManualThreshold;
            }
            else if (_count < 4)
            {
                threshold = 0.0;
            }
            else
            {
                int oldest = (_head - _count + _capacity) % _capacity;
                for (int i = 0; i < _count; i++)
                {
                    _sortScratch[i] = _history[(oldest + i) % _capacity];
                }
                Array.Sort(_sortScratch, 0, _count);
                double ratio = Math.Clamp(settings.PercentThreshold, 1.0, 99.0) / 100.0;
                int pIdx = Math.Clamp((int)Math.Floor(ratio * (_count - 1)), 0, _count - 1);
                threshold = _sortScratch[pIdx];
            }

            bool shouldRecord = !settings.Enabled || _count < 4 || qualityScore >= threshold;

            var snapshotHistory = new double[_count];
            int startIdx = (_head - _count + _capacity) % _capacity;
            for (int i = 0; i < _count; i++)
            {
                snapshotHistory[i] = _history[(startIdx + i) % _capacity];
            }

            return new LiveSeeingSnapshot(qualityScore, rollingAvg, threshold, shouldRecord, snapshotHistory, _count);
        }
    }

    /// <summary>
    /// Réinitialise l'historique du moniteur de seeing.
    /// </summary>
    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_history);
            Array.Clear(_sortScratch);
            _head = 0;
            _count = 0;
        }
    }
}
