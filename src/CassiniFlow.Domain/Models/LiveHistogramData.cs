using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Models;

/// <summary>
/// Histogramme temps réel 256 niveaux (RVB + Luminance) calculé sans allocation sur les trames 16-bit normalisées.
/// Fournit également les statistiques de dynamique (min, max, percentiles 0.5% / 99.5% et pourcentage de pixels saturés).
/// </summary>
public sealed class LiveHistogramData
{
    /// <summary>Nombre fixe de classes de l'histogramme 8-bit équivalent (0..255).</summary>
    public const int BinCount = 256;

    /// <summary>Effectifs du canal Rouge (ou copie de la luminance en mode monochrome).</summary>
    public int[] Red { get; } = new int[BinCount];

    /// <summary>Effectifs du canal Vert (ou copie de la luminance en mode monochrome).</summary>
    public int[] Green { get; } = new int[BinCount];

    /// <summary>Effectifs du canal Bleu (ou copie de la luminance en mode monochrome).</summary>
    public int[] Blue { get; } = new int[BinCount];

    /// <summary>Effectifs de la luminance Rec.601/709 (0..255).</summary>
    public int[] Luminance { get; } = new int[BinCount];

    /// <summary>Nombre total de pixels analysés dans la trame.</summary>
    public int TotalPixels { get; private set; }

    /// <summary>Niveau minimum non nul en équivalent 8-bit.</summary>
    public byte Min8Bit { get; private set; }

    /// <summary>Niveau maximum non nul en équivalent 8-bit.</summary>
    public byte Max8Bit { get; private set; }

    /// <summary>Percentile bas (0.5 %) en équivalent 8-bit.</summary>
    public byte PercentileLow8Bit { get; private set; }

    /// <summary>Percentile haut (99.5 %) en équivalent 8-bit.</summary>
    public byte PercentileHigh8Bit { get; private set; }

    /// <summary>Pourcentage de pixels atteignant ou dépassant le seuil de saturation.</summary>
    public double SaturatedPercent { get; private set; }

    /// <summary>Indique si la trame source était en couleur (3 canaux).</summary>
    public bool IsColor { get; private set; }

    /// <summary>Effectif maximal observé parmi les 256 classes de luminance.</summary>
    public int MaxBinCount { get; private set; }

    /// <summary>Effectif maximal observé parmi tous les canaux (R, G, B et Luminance).</summary>
    public int MaxColorBinCount { get; private set; }

    /// <summary>
    /// Calcule et retourne un nouvel instantané d'histogramme pour <paramref name="frame"/>.
    /// </summary>
    public static LiveHistogramData Compute(AstroFrame frame, int overexposedThreshold8Bit = 254)
    {
        var result = new LiveHistogramData();
        Compute(frame, result, overexposedThreshold8Bit);
        return result;
    }

    /// <summary>
    /// Calcule l'histogramme de <paramref name="frame"/> directement dans <paramref name="target"/> sans aucune allocation tas.
    /// </summary>
    public static unsafe void Compute(AstroFrame frame, LiveHistogramData target, int overexposedThreshold8Bit = 254)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(target);

        Array.Clear(target.Red);
        Array.Clear(target.Green);
        Array.Clear(target.Blue);
        Array.Clear(target.Luminance);

        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        int pixelCount = w > 0 && h > 0 ? w * h : 0;

        if (pixelCount <= 0 || (ch != 1 && ch != 3) || frame.Data.Length < pixelCount * ch)
        {
            target.TotalPixels = 0;
            target.Min8Bit = 0;
            target.Max8Bit = 0;
            target.PercentileLow8Bit = 0;
            target.PercentileHigh8Bit = 0;
            target.SaturatedPercent = 0.0;
            target.IsColor = ch == 3;
            target.MaxBinCount = 0;
            target.MaxColorBinCount = 0;
            return;
        }

        ushort satThresh16 = (ushort)(Math.Clamp(overexposedThreshold8Bit, 1, 255) * 257);
        int satCount = 0;

        fixed (ushort* pData = frame.Data)
        fixed (int* pR = target.Red)
        fixed (int* pG = target.Green)
        fixed (int* pB = target.Blue)
        fixed (int* pL = target.Luminance)
        {
            if (ch == 1)
            {
                target.IsColor = false;
                for (int p = 0; p < pixelCount; p++)
                {
                    ushort v = pData[p];
                    if (v >= satThresh16)
                    {
                        satCount++;
                    }
                    pL[v >> 8]++;
                }
            }
            else
            {
                target.IsColor = true;
                for (int p = 0; p < pixelCount; p++)
                {
                    int idx = p * 3;
                    ushort r = pData[idx];
                    ushort g = pData[idx + 1];
                    ushort b = pData[idx + 2];

                    if (r >= satThresh16 || g >= satThresh16 || b >= satThresh16)
                    {
                        satCount++;
                    }

                    pR[r >> 8]++;
                    pG[g >> 8]++;
                    pB[b >> 8]++;

                    int l8 = (r * 77 + g * 150 + b * 29) >> 16;
                    pL[l8 < 0 ? 0 : (l8 > 255 ? 255 : l8)]++;
                }
            }
        }

        if (ch == 1)
        {
            Array.Copy(target.Luminance, target.Red, BinCount);
            Array.Copy(target.Luminance, target.Green, BinCount);
            Array.Copy(target.Luminance, target.Blue, BinCount);
        }

        target.TotalPixels = pixelCount;
        target.SaturatedPercent = satCount * 100.0 / pixelCount;

        byte min8 = 255;
        byte max8 = 0;
        bool foundMin = false;
        long cumulative = 0;
        long lowTarget = Math.Max(1L, (long)(pixelCount * 0.005));
        long highTarget = Math.Max(1L, (long)(pixelCount * 0.995));
        byte pLow = 0;
        byte pHigh = 255;
        bool foundLow = false;
        bool foundHigh = false;
        int maxL = 0;
        int maxColor = 0;

        int[] lum = target.Luminance;
        int[] red = target.Red;
        int[] green = target.Green;
        int[] blue = target.Blue;

        for (int i = 0; i < BinCount; i++)
        {
            int lCount = lum[i];
            if (lCount > 0)
            {
                if (!foundMin)
                {
                    min8 = (byte)i;
                    foundMin = true;
                }
                max8 = (byte)i;
            }

            cumulative += lCount;
            if (!foundLow && cumulative >= lowTarget)
            {
                pLow = (byte)i;
                foundLow = true;
            }
            if (!foundHigh && cumulative >= highTarget)
            {
                pHigh = (byte)i;
                foundHigh = true;
            }

            if (lCount > maxL) maxL = lCount;
            if (lCount > maxColor) maxColor = lCount;
            if (ch == 3)
            {
                if (red[i] > maxColor) maxColor = red[i];
                if (green[i] > maxColor) maxColor = green[i];
                if (blue[i] > maxColor) maxColor = blue[i];
            }
        }

        target.Min8Bit = foundMin ? min8 : (byte)0;
        target.Max8Bit = foundMin ? max8 : (byte)0;
        target.PercentileLow8Bit = foundLow ? pLow : target.Min8Bit;
        target.PercentileHigh8Bit = foundHigh ? pHigh : target.Max8Bit;
        target.MaxBinCount = maxL;
        target.MaxColorBinCount = maxColor;
    }

    /// <summary>
    /// Copie les données et statistiques depuis une autre instance sans réallouer les tableaux de classes.
    /// </summary>
    public void CopyFrom(LiveHistogramData source)
    {
        ArgumentNullException.ThrowIfNull(source);

        Array.Copy(source.Red, Red, BinCount);
        Array.Copy(source.Green, Green, BinCount);
        Array.Copy(source.Blue, Blue, BinCount);
        Array.Copy(source.Luminance, Luminance, BinCount);

        TotalPixels = source.TotalPixels;
        Min8Bit = source.Min8Bit;
        Max8Bit = source.Max8Bit;
        PercentileLow8Bit = source.PercentileLow8Bit;
        PercentileHigh8Bit = source.PercentileHigh8Bit;
        SaturatedPercent = source.SaturatedPercent;
        IsColor = source.IsColor;
        MaxBinCount = source.MaxBinCount;
        MaxColorBinCount = source.MaxColorBinCount;
    }

    /// <summary>
    /// Crée une copie indépendante de cet histogramme pour publication inter-threads sécurisée.
    /// </summary>
    public LiveHistogramData Clone()
    {
        var clone = new LiveHistogramData();
        clone.CopyFrom(this);
        return clone;
    }
}
