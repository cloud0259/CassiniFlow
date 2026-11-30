using System.Buffers;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Processeur de calibration temps réel (Master Dark, Master Flat par phase Bayer/canal, pixels chauds/froids,
/// suppression de banding horizontal/vertical) et automate de capture 1-clic de N trames Dark/Flat.
/// Thread-safe et sans allocation en régime permanent via <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed unsafe class LiveCalibrationProcessor : IDisposable
{
    private readonly object _sync = new();
    private readonly MasterFrameAccumulator _captureAccumulator = new();
    private bool _disposed;

    private AstroFrame? _masterDark;
    private AstroFrame? _masterFlat;
    private float[]? _flatNormGains;
    private int _flatNormGainsLength;

    private LiveCalibrationMode _activeCaptureMode = LiveCalibrationMode.None;
    private int _targetCalibrationCount;

    // Buffers scratch loués dans ArrayPool<float>.Shared pour le débruitage de banding
    private float[]? _lineBaselines;
    private float[]? _baselineSortScratch;
    private int _maxAxisCapacity;

    /// <summary>Trame maîtresse Dark actuellement active (ou <c>null</c>).</summary>
    public AstroFrame? MasterDark
    {
        get { lock (_sync) return _masterDark; }
    }

    /// <summary>Trame maîtresse Flat actuellement active (ou <c>null</c>).</summary>
    public AstroFrame? MasterFlat
    {
        get { lock (_sync) return _masterFlat; }
    }

    /// <summary>Mode de capture de calibration en cours (<c>None</c>, <c>CapturingDark</c> ou <c>CapturingFlat</c>).</summary>
    public LiveCalibrationMode ActiveCaptureMode
    {
        get { lock (_sync) return _activeCaptureMode; }
    }

    /// <summary>Nombre de trames déjà accumulées dans la capture de calibration en cours.</summary>
    public int CapturedCalibrationCount
    {
        get { lock (_sync) return _captureAccumulator.Count; }
    }

    /// <summary>Nombre cible de trames à capturer pour finaliser la trame maîtresse.</summary>
    public int TargetCalibrationCount
    {
        get { lock (_sync) return _targetCalibrationCount; }
    }

    /// <summary>
    /// Démarre la capture en direct de <paramref name="targetFrames"/> trames Dark pour construire le Master Dark.
    /// </summary>
    public void StartDarkCapture(int targetFrames)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _captureAccumulator.Reset();
            _targetCalibrationCount = Math.Clamp(targetFrames, 1, 512);
            _activeCaptureMode = LiveCalibrationMode.CapturingDark;
        }
    }

    /// <summary>
    /// Démarre la capture en direct de <paramref name="targetFrames"/> trames Flat pour construire le Master Flat.
    /// </summary>
    public void StartFlatCapture(int targetFrames)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _captureAccumulator.Reset();
            _targetCalibrationCount = Math.Clamp(targetFrames, 1, 512);
            _activeCaptureMode = LiveCalibrationMode.CapturingFlat;
        }
    }

    /// <summary>
    /// Annule la capture de calibration en cours sans modifier les Masters déjà chargés.
    /// </summary>
    public void CancelCalibrationCapture()
    {
        lock (_sync)
        {
            _activeCaptureMode = LiveCalibrationMode.None;
            _targetCalibrationCount = 0;
            _captureAccumulator.Reset();
        }
    }

    /// <summary>
    /// Efface le Master Dark actif.
    /// </summary>
    public void ClearMasterDark()
    {
        lock (_sync)
        {
            _masterDark = null;
        }
    }

    /// <summary>
    /// Efface le Master Flat actif et libère ses gains précalculés.
    /// </summary>
    public void ClearMasterFlat()
    {
        lock (_sync)
        {
            _masterFlat = null;
            ReturnPoolArray(ref _flatNormGains);
            _flatNormGainsLength = 0;
        }
    }

    /// <summary>
    /// Définit manuellement un Master Dark (ou <c>null</c> pour effacer).
    /// </summary>
    public void SetMasterDark(AstroFrame? masterDark)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _masterDark = masterDark;
        }
    }

    /// <summary>
    /// Définit manuellement un Master Flat (ou <c>null</c> pour effacer) et précalcule ses gains normalisés.
    /// </summary>
    public void SetMasterFlat(AstroFrame? masterFlat)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetMasterFlatLocked(masterFlat);
        }
    }

    /// <summary>
    /// Indique rapidement si une capture de calibration ou au moins un opérateur de calibration est actif,
    /// permettant à l'appelant d'éviter tout clonage inutile lorsque la calibration est inactive.
    /// </summary>
    public bool NeedsProcessing(LiveCalibrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_sync)
        {
            if (_activeCaptureMode != LiveCalibrationMode.None)
            {
                return true;
            }

            if (options.EnableDarkSubtraction && _masterDark is not null) return true;
            if (options.EnableFlatDivision && _masterFlat is not null) return true;
            if (options.RemoveHotPixels || options.RemoveColdPixels) return true;
            if ((options.EnableHorizontalBandingSuppression || options.EnableVerticalBandingSuppression)
                && options.BandingStrength > 0.001)
            {
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Traite <paramref name="frame"/> : si une capture Dark/Flat est en cours, accumule la trame en lecture seule
    /// et retourne <c>false</c> ; sinon applique la calibration active en place et retourne <c>true</c>.
    /// </summary>
    public bool ProcessFrame(AstroFrame frame, LiveCalibrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(options);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeCaptureMode != LiveCalibrationMode.None)
            {
                _captureAccumulator.AddFrame(frame);
                if (_captureAccumulator.Count >= _targetCalibrationCount)
                {
                    var master = _captureAccumulator.ProduceMasterFrame();
                    if (_activeCaptureMode == LiveCalibrationMode.CapturingDark)
                    {
                        _masterDark = master;
                    }
                    else if (_activeCaptureMode == LiveCalibrationMode.CapturingFlat)
                    {
                        SetMasterFlatLocked(master);
                    }

                    _activeCaptureMode = LiveCalibrationMode.None;
                    _targetCalibrationCount = 0;
                    _captureAccumulator.Reset();
                }

                return false;
            }

            int w = frame.Width;
            int h = frame.Height;
            int ch = frame.Channels;
            int len = w * h * ch;
            if (w <= 0 || h <= 0 || (ch != 1 && ch != 3) || frame.Data.Length < len)
            {
                return true;
            }

            // 1. Soustraction Master Dark
            if (options.EnableDarkSubtraction && MatchesGeometry(frame, _masterDark))
            {
                SubtractDarkInPlace(frame, _masterDark!);
            }

            // 2. Division Master Flat par gains précalculés (respectant les phases Bayer et canaux RVB)
            if (options.EnableFlatDivision && MatchesGeometry(frame, _masterFlat) && _flatNormGains is not null && _flatNormGainsLength >= len)
            {
                ApplyFlatGainsInPlace(frame, _flatNormGains, len);
            }

            // 3. Suppression des pixels chauds / froids (respectant le pas Bayer 2x2 sur RAW 1 canal)
            if (options.RemoveHotPixels || options.RemoveColdPixels)
            {
                RemoveHotAndColdPixelsInPlace(frame, options, MatchesGeometry(frame, _masterDark) ? _masterDark : null);
            }

            // 4. Suppression du banding horizontal / vertical (ancré au 25e percentile pour protéger le limbe)
            if ((options.EnableHorizontalBandingSuppression || options.EnableVerticalBandingSuppression)
                && options.BandingStrength > 0.001)
            {
                SuppressBandingInPlace(frame, options);
            }

            return true;
        }
    }

    private void SetMasterFlatLocked(AstroFrame? masterFlat)
    {
        _masterFlat = masterFlat;
        if (masterFlat is null || masterFlat.Width <= 0 || masterFlat.Height <= 0
            || (masterFlat.Channels != 1 && masterFlat.Channels != 3)
            || masterFlat.Data.Length < masterFlat.Width * masterFlat.Height * masterFlat.Channels)
        {
            ReturnPoolArray(ref _flatNormGains);
            _flatNormGainsLength = 0;
            return;
        }

        int w = masterFlat.Width;
        int h = masterFlat.Height;
        int ch = masterFlat.Channels;
        int len = w * h * ch;

        if (_flatNormGains is null || _flatNormGains.Length < len)
        {
            ReturnPoolArray(ref _flatNormGains);
            _flatNormGains = ArrayPool<float>.Shared.Rent(len);
        }
        _flatNormGainsLength = len;

        fixed (ushort* pFlat = masterFlat.Data)
        fixed (float* pGains = _flatNormGains)
        {
            if (ch == 1 && masterFlat.IsBayerRaw)
            {
                // Moyenne indépendante pour chacune des 4 phases Bayer (y&1, x&1) afin de préserver la balance couleur RAW
                double* phaseSum = stackalloc double[4];
                int* phaseCount = stackalloc int[4];
                for (int i = 0; i < 4; i++) { phaseSum[i] = 0; phaseCount[i] = 0; }

                for (int y = 0; y < h; y++)
                {
                    int py = (y & 1) << 1;
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int phase = py | (x & 1);
                        phaseSum[phase] += pFlat[row + x];
                        phaseCount[phase]++;
                    }
                }

                float* phaseMean = stackalloc float[4];
                for (int i = 0; i < 4; i++)
                {
                    phaseMean[i] = phaseCount[i] > 0 ? Math.Max(1.0f, (float)(phaseSum[i] / phaseCount[i])) : 1.0f;
                }

                for (int y = 0; y < h; y++)
                {
                    int py = (y & 1) << 1;
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = row + x;
                        int phase = py | (x & 1);
                        float denom = Math.Max(1.0f, pFlat[idx]);
                        pGains[idx] = Math.Clamp(phaseMean[phase] / denom, 0.1f, 10.0f);
                    }
                }
            }
            else if (ch == 3)
            {
                double sumR = 0, sumG = 0, sumB = 0;
                int pixels = w * h;
                for (int p = 0; p < pixels; p++)
                {
                    int idx = p * 3;
                    sumR += pFlat[idx];
                    sumG += pFlat[idx + 1];
                    sumB += pFlat[idx + 2];
                }

                float meanR = Math.Max(1.0f, (float)(sumR / pixels));
                float meanG = Math.Max(1.0f, (float)(sumG / pixels));
                float meanB = Math.Max(1.0f, (float)(sumB / pixels));

                for (int p = 0; p < pixels; p++)
                {
                    int idx = p * 3;
                    pGains[idx] = Math.Clamp(meanR / Math.Max(1.0f, pFlat[idx]), 0.1f, 10.0f);
                    pGains[idx + 1] = Math.Clamp(meanG / Math.Max(1.0f, pFlat[idx + 1]), 0.1f, 10.0f);
                    pGains[idx + 2] = Math.Clamp(meanB / Math.Max(1.0f, pFlat[idx + 2]), 0.1f, 10.0f);
                }
            }
            else
            {
                double sum = 0;
                for (int i = 0; i < len; i++) sum += pFlat[i];
                float mean = Math.Max(1.0f, (float)(sum / len));

                for (int i = 0; i < len; i++)
                {
                    pGains[i] = Math.Clamp(mean / Math.Max(1.0f, pFlat[i]), 0.1f, 10.0f);
                }
            }
        }
    }

    private static bool MatchesGeometry(AstroFrame frame, AstroFrame? master)
    {
        return master is not null
            && frame.Width == master.Width
            && frame.Height == master.Height
            && frame.Channels == master.Channels
            && master.Data.Length >= frame.Width * frame.Height * frame.Channels;
    }

    private static void SubtractDarkInPlace(AstroFrame frame, AstroFrame dark)
    {
        int len = frame.Width * frame.Height * frame.Channels;
        fixed (ushort* pFrame = frame.Data)
        fixed (ushort* pDark = dark.Data)
        {
            for (int i = 0; i < len; i++)
            {
                int diff = pFrame[i] - pDark[i];
                pFrame[i] = (ushort)(diff > 0 ? diff : 0);
            }
        }
    }

    private static void ApplyFlatGainsInPlace(AstroFrame frame, float[] gains, int len)
    {
        fixed (ushort* pFrame = frame.Data)
        fixed (float* pGains = gains)
        {
            for (int i = 0; i < len; i++)
            {
                int v = (int)(pFrame[i] * pGains[i] + 0.5f);
                pFrame[i] = (ushort)(v < 0 ? 0 : (v > 65535 ? 65535 : v));
            }
        }
    }

    private static void RemoveHotAndColdPixelsInPlace(AstroFrame frame, LiveCalibrationOptions options, AstroFrame? matchingDark)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int step = (ch == 1 && frame.IsBayerRaw) ? 2 : 1;
        if (w <= step * 2 || h <= step * 2) return;

        int pct = Math.Clamp(options.HotColdThresholdPercent, 1, 95);
        ushort absHotThresh = (ushort)Math.Clamp(pct * 65535 / 100, 1, 65535);
        int deltaThresh = Math.Max(512, pct * 120);
        bool fixHot = options.RemoveHotPixels;
        bool fixCold = options.RemoveColdPixels;

        fixed (ushort* pFrame = frame.Data)
        {
            ushort* pDark = null;
            if (matchingDark is not null)
            {
                fixed (ushort* pinnedDark = matchingDark.Data)
                {
                    pDark = pinnedDark;
                    RunHotColdLoop(pFrame, pDark, w, h, ch, step, absHotThresh, deltaThresh, fixHot, fixCold);
                }
            }
            else
            {
                RunHotColdLoop(pFrame, null, w, h, ch, step, absHotThresh, deltaThresh, fixHot, fixCold);
            }
        }
    }

    private static void RunHotColdLoop(
        ushort* pFrame,
        ushort* pDark,
        int w,
        int h,
        int ch,
        int step,
        ushort absHotThresh,
        int deltaThresh,
        bool fixHot,
        bool fixCold)
    {
        for (int y = step; y < h - step; y++)
        {
            for (int x = step; x < w - step; x++)
            {
                for (int c = 0; c < ch; c++)
                {
                    int idx = (y * w + x) * ch + c;
                    ushort val = pFrame[idx];

                    ushort a = pFrame[((y - step) * w + x) * ch + c];
                    ushort b = pFrame[((y + step) * w + x) * ch + c];
                    ushort d = pFrame[(y * w + (x - step)) * ch + c];
                    ushort e = pFrame[(y * w + (x + step)) * ch + c];

                    // Réseau de tri sans branchement sur 4 voisins : (min4, median4, max4)
                    if (a > b) (a, b) = (b, a);
                    if (d > e) (d, e) = (e, d);
                    if (a > d) (a, d) = (d, a);
                    if (b > e) (b, e) = (e, b);
                    ushort min4 = a;
                    ushort max4 = e;
                    ushort median4 = (ushort)((b + d) >> 1);

                    bool isHot = fixHot && (
                        (pDark != null && pDark[idx] >= absHotThresh)
                        || (val > max4 && val - max4 > deltaThresh && val > max4 * 1.35));

                    if (isHot)
                    {
                        pFrame[idx] = median4;
                        continue;
                    }

                    bool isCold = fixCold && val < min4 && (min4 - val > deltaThresh) && val < min4 * 0.65;
                    if (isCold)
                    {
                        pFrame[idx] = median4;
                    }
                }
            }
        }
    }

    private void SuppressBandingInPlace(AstroFrame frame, LiveCalibrationOptions options)
    {
        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        float strength = (float)Math.Clamp(options.BandingStrength, 0.0, 2.0);
        int maxAxis = Math.Max(w, h);
        EnsureAxisScratch(maxAxis);

        bool bayerParity = ch == 1 && frame.IsBayerRaw;
        int parityCount = bayerParity ? 2 : 1;

        Span<ushort> samples = stackalloc ushort[128];

        fixed (ushort* pFrame = frame.Data)
        fixed (float* pBaselines = _lineBaselines)
        fixed (float* pSort = _baselineSortScratch)
        {
            if (options.EnableHorizontalBandingSuppression)
            {
                for (int c = 0; c < ch; c++)
                {
                    for (int xParity = 0; xParity < parityCount; xParity++)
                    {
                        for (int yParity = 0; yParity < parityCount; yParity++)
                        {
                            int lineCount = 0;
                            for (int y = yParity; y < h; y += parityCount)
                            {
                                int xStart = xParity;
                                int xSpan = Math.Max(1, w - xStart);
                                int sampleCount = 0;
                                int stepX = Math.Max(parityCount, ((xSpan / 128) / parityCount) * parityCount);
                                if (stepX < parityCount) stepX = parityCount;

                                for (int x = xStart; x < w && sampleCount < 128; x += stepX)
                                {
                                    samples[sampleCount++] = pFrame[(y * w + x) * ch + c];
                                }

                                float baseline = Compute25thPercentile(samples[..sampleCount]);
                                pBaselines[y] = baseline;
                                pSort[lineCount++] = baseline;
                            }

                            if (lineCount <= 1) continue;
                            float globalMedian = ComputeMedianInPlace(_baselineSortScratch!, lineCount);

                            for (int y = yParity; y < h; y += parityCount)
                            {
                                float delta = (pBaselines[y] - globalMedian) * strength;
                                if (MathF.Abs(delta) < 1.0f) continue;

                                int row = y * w;
                                for (int x = xParity; x < w; x += parityCount)
                                {
                                    int idx = (row + x) * ch + c;
                                    int corrected = (int)(pFrame[idx] - delta + 0.5f);
                                    pFrame[idx] = (ushort)(corrected < 0 ? 0 : (corrected > 65535 ? 65535 : corrected));
                                }
                            }
                        }
                    }
                }
            }

            if (options.EnableVerticalBandingSuppression)
            {
                for (int c = 0; c < ch; c++)
                {
                    for (int yParity = 0; yParity < parityCount; yParity++)
                    {
                        for (int xParity = 0; xParity < parityCount; xParity++)
                        {
                            int lineCount = 0;
                            for (int x = xParity; x < w; x += parityCount)
                            {
                                int yStart = yParity;
                                int ySpan = Math.Max(1, h - yStart);
                                int sampleCount = 0;
                                int stepY = Math.Max(parityCount, ((ySpan / 128) / parityCount) * parityCount);
                                if (stepY < parityCount) stepY = parityCount;

                                for (int y = yStart; y < h && sampleCount < 128; y += stepY)
                                {
                                    samples[sampleCount++] = pFrame[(y * w + x) * ch + c];
                                }

                                float baseline = Compute25thPercentile(samples[..sampleCount]);
                                pBaselines[x] = baseline;
                                pSort[lineCount++] = baseline;
                            }

                            if (lineCount <= 1) continue;
                            float globalMedian = ComputeMedianInPlace(_baselineSortScratch!, lineCount);

                            for (int x = xParity; x < w; x += parityCount)
                            {
                                float delta = (pBaselines[x] - globalMedian) * strength;
                                if (MathF.Abs(delta) < 1.0f) continue;

                                for (int y = yParity; y < h; y += parityCount)
                                {
                                    int idx = (y * w + x) * ch + c;
                                    int corrected = (int)(pFrame[idx] - delta + 0.5f);
                                    pFrame[idx] = (ushort)(corrected < 0 ? 0 : (corrected > 65535 ? 65535 : corrected));
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static float Compute25thPercentile(Span<ushort> samples)
    {
        if (samples.Length == 0) return 0f;
        samples.Sort();
        int idx = Math.Clamp(samples.Length >> 2, 0, samples.Length - 1);
        return samples[idx];
    }

    private static float ComputeMedianInPlace(float[] buffer, int count)
    {
        if (count <= 0) return 0f;
        Array.Sort(buffer, 0, count);
        int mid = count >> 1;
        return (count & 1) != 0 ? buffer[mid] : 0.5f * (buffer[mid - 1] + buffer[mid]);
    }

    private void EnsureAxisScratch(int maxAxis)
    {
        if (maxAxis <= _maxAxisCapacity && _lineBaselines is not null && _baselineSortScratch is not null)
        {
            return;
        }

        ReturnPoolArray(ref _lineBaselines);
        ReturnPoolArray(ref _baselineSortScratch);

        _lineBaselines = ArrayPool<float>.Shared.Rent(maxAxis);
        _baselineSortScratch = ArrayPool<float>.Shared.Rent(maxAxis);
        _maxAxisCapacity = maxAxis;
    }

    private static void ReturnPoolArray<T>(ref T[]? array)
    {
        if (array is not null)
        {
            ArrayPool<T>.Shared.Return(array);
            array = null;
        }
    }

    /// <summary>
    /// Libère les buffers loués dans <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _activeCaptureMode = LiveCalibrationMode.None;
            _captureAccumulator.Reset();
            ReturnPoolArray(ref _flatNormGains);
            ReturnPoolArray(ref _lineBaselines);
            ReturnPoolArray(ref _baselineSortScratch);
            _flatNormGainsLength = 0;
            _maxAxisCapacity = 0;
        }
    }
}
