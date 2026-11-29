using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Correction de la dispersion atmosphérique chromatique (alignement sub-pixel bicubique des canaux RVB).
/// Utilise une corrélation croisée sur la magnitude de gradient (bords) entre R/G et B/G
/// afin d'éviter le biais chromatique intrinsèque des planètes (ex : globe vs anneaux de Saturne).
/// </summary>
public static unsafe class AtmosphericDispersionCorrector
{
    /// <summary>
    /// Mesure vectorielle de la dispersion chromatique atmosphérique entre les canaux R/G et B/G pour l'indicateur visuel ADC.
    /// </summary>
    public readonly record struct AdcAlignmentMeasurement(
        double DxR,
        double DyR,
        double DxB,
        double DyB,
        double AngleDeg,
        double MagnitudePx,
        bool IsAligned);

    /// <summary>
    /// Mesure la dispersion chromatique actuelle sur une trame RVB sans modifier ses pixels.
    /// </summary>
    public static AdcAlignmentMeasurement MeasureAlignment(AstroFrame frame, double alignedTolerancePx = 0.35)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.Channels != 3 || frame.Width < 32 || frame.Height < 32
            || frame.Data.Length < (long)frame.Width * frame.Height * 3)
        {
            return new AdcAlignmentMeasurement(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, true);
        }

        var (dxR, dyR) = EstimateChannelShiftByGradient(frame.Data, frame.Width, frame.Height, srcChannel: 0, refChannel: 1);
        var (dxB, dyB) = EstimateChannelShiftByGradient(frame.Data, frame.Width, frame.Height, srcChannel: 2, refChannel: 1);

        double magR = Math.Sqrt(dxR * dxR + dyR * dyR);
        double magB = Math.Sqrt(dxB * dxB + dyB * dyB);
        double magnitudePx = Math.Max(magR, magB);

        double vx = dxR - dxB;
        double vy = dyR - dyB;
        double angleDeg = (Math.Abs(vx) < 1e-6 && Math.Abs(vy) < 1e-6)
            ? 0.0
            : Math.Atan2(vy, vx) * (180.0 / Math.PI);

        bool isAligned = magnitudePx <= alignedTolerancePx;
        return new AdcAlignmentMeasurement(dxR, dyR, dxB, dyB, angleDeg, magnitudePx, isAligned);
    }

    public static AstroFrame AlignChannels(AstroFrame frame)
    {
        if (frame.Channels != 3 || frame.Width < 32 || frame.Height < 32)
        {
            return frame;
        }

        int width = frame.Width;
        int height = frame.Height;

        var (shiftRx, shiftRy) = EstimateChannelShiftByGradient(frame.Data, width, height, srcChannel: 0, refChannel: 1);
        var (shiftBx, shiftBy) = EstimateChannelShiftByGradient(frame.Data, width, height, srcChannel: 2, refChannel: 1);

        if ((Math.Abs(shiftRx) < 0.05 && Math.Abs(shiftRy) < 0.05 &&
             Math.Abs(shiftBx) < 0.05 && Math.Abs(shiftBy) < 0.05) ||
            Math.Abs(shiftRx) > 5.0 || Math.Abs(shiftRy) > 5.0 ||
            Math.Abs(shiftBx) > 5.0 || Math.Abs(shiftBy) > 5.0)
        {
            return frame;
        }

        return ApplyChannelShifts(frame, shiftRx, shiftRy, shiftBx, shiftBy);
    }

    public static AstroFrame ApplyChannelShifts(AstroFrame frame, double shiftRx, double shiftRy, double shiftBx, double shiftBy)
    {
        if (frame.Channels != 3) return frame;

        var result = frame.Clone();
        ShiftChannelBicubic(frame.Data, result.Data, frame.Width, frame.Height, 0, shiftRx, shiftRy);
        ShiftChannelBicubic(frame.Data, result.Data, frame.Width, frame.Height, 2, shiftBx, shiftBy);
        return result;
    }

    private static (double ShiftX, double ShiftY) EstimateChannelShiftByGradient(
        ushort[] data,
        int width,
        int height,
        int srcChannel,
        int refChannel)
    {
        // Trouver la boîte englobante active sur le canal vert pour ne corréler que l'astre
        int margin = 6;
        int x0 = margin, y0 = margin, x1 = width - margin, y1 = height - margin;
        if (x1 - x0 < 16 || y1 - y0 < 16) return (0, 0);

        const int searchR = 4;
        const int stride = searchR * 2 + 1;
        Span<double> scores = stackalloc double[stride * stride];
        double bestScore = double.MaxValue;
        int bestDx = 0, bestDy = 0;

        fixed (ushort* pData = data)
        {
            // Seuil sur la dynamique du canal vert pour ignorer le fond de ciel
            int maxG = 0;
            for (int y = y0; y < y1; y += 2)
            {
                int row = y * width * 3 + refChannel;
                for (int x = x0; x < x1; x += 2)
                {
                    int v = pData[row + x * 3];
                    if (v > maxG) maxG = v;
                }
            }
            if (maxG < 2000) return (0, 0);
            int thresh = maxG / 8;

            for (int dy = -searchR; dy <= searchR; dy++)
            {
                for (int dx = -searchR; dx <= searchR; dx++)
                {
                    double sad = 0;
                    int count = 0;

                    for (int y = y0; y < y1; y += 2)
                    {
                        int sy = y - dy;
                        int rowRef = y * width * 3 + refChannel;
                        int rowSrc = sy * width * 3 + srcChannel;
                        int rowRefNext = (y + 1) * width * 3 + refChannel;
                        int rowSrcNext = (sy + 1) * width * 3 + srcChannel;

                        for (int x = x0; x < x1; x += 2)
                        {
                            int gVal = pData[rowRef + x * 3];
                            if (gVal < thresh) continue;

                            int sx = x - dx;
                            // Différence de gradient normalisée (invariante à la balance des blancs globale)
                            int gGradX = pData[rowRef + (x + 1) * 3] - gVal;
                            int gGradY = pData[rowRefNext + x * 3] - gVal;
                            int sVal = pData[rowSrc + sx * 3];
                            int sGradX = pData[rowSrc + (sx + 1) * 3] - sVal;
                            int sGradY = pData[rowSrcNext + sx * 3] - sVal;

                            sad += Math.Abs(gGradX - sGradX) + Math.Abs(gGradY - sGradY);
                            count++;
                        }
                    }

                    double avg = count > 16 ? sad / count : double.MaxValue;
                    scores[(dy + searchR) * stride + (dx + searchR)] = avg;
                    if (avg < bestScore)
                    {
                        bestScore = avg;
                        bestDx = dx;
                        bestDy = dy;
                    }
                }
            }
        }

        if (bestScore >= double.MaxValue * 0.5) return (0, 0);

        // Raffinement parabolique sub-pixel
        double subDx = bestDx;
        double subDy = bestDy;
        int ix = bestDx + searchR;
        int iy = bestDy + searchR;

        if (ix > 0 && ix < searchR * 2)
        {
            double l = scores[iy * stride + (ix - 1)];
            double c = scores[iy * stride + ix];
            double r = scores[iy * stride + (ix + 1)];
            double denom = 2.0 * (l - 2.0 * c + r);
            if (Math.Abs(denom) > 1e-6) subDx += Math.Clamp((l - r) / denom, -0.5, 0.5);
        }
        if (iy > 0 && iy < searchR * 2)
        {
            double u = scores[(iy - 1) * stride + ix];
            double c = scores[iy * stride + ix];
            double d = scores[(iy + 1) * stride + ix];
            double denom = 2.0 * (u - 2.0 * c + d);
            if (Math.Abs(denom) > 1e-6) subDy += Math.Clamp((u - d) / denom, -0.5, 0.5);
        }

        return (subDx, subDy);
    }

    private static void ShiftChannelBicubic(ushort[] src, ushort[] dst, int width, int height, int channelIndex, double dx, double dy)
    {
        if (Math.Abs(dx) < 0.02 && Math.Abs(dy) < 0.02) return;

        fixed (ushort* pSrc = src)
        fixed (ushort* pDst = dst)
        {
            double* wy = stackalloc double[4];
            double* wx = stackalloc double[4];

            for (int y = 0; y < height; y++)
            {
                double srcY = y - dy;
                int iy = (int)Math.Floor(srcY);
                double fy = srcY - iy;
                CatmullRomWeights(fy, wy);

                int dstRow = y * width * 3 + channelIndex;
                for (int x = 0; x < width; x++)
                {
                    double srcX = x - dx;
                    int ix = (int)Math.Floor(srcX);
                    double fx = srcX - ix;

                    if (iy < 0 || iy >= height || ix < 0 || ix >= width)
                    {
                        pDst[dstRow + x * 3] = 0;
                        continue;
                    }

                    CatmullRomWeights(fx, wx);
                    double sum = 0;
                    for (int ky = -1; ky <= 2; ky++)
                    {
                        int sy = Math.Clamp(iy + ky, 0, height - 1);
                        int srcRow = sy * width * 3 + channelIndex;
                        double rowSum = 0;
                        for (int kx = -1; kx <= 2; kx++)
                        {
                            int sx = Math.Clamp(ix + kx, 0, width - 1);
                            rowSum += pSrc[srcRow + sx * 3] * wx[kx + 1];
                        }
                        sum += rowSum * wy[ky + 1];
                    }

                    int iv = (int)(sum + 0.5);
                    pDst[dstRow + x * 3] = (ushort)(iv < 0 ? 0 : (iv > 65535 ? 65535 : iv));
                }
            }
        }
    }

    private static void CatmullRomWeights(double t, double* w)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        w[0] = -0.5 * t + t2 - 0.5 * t3;
        w[1] = 1.0 - 2.5 * t2 + 1.5 * t3;
        w[2] = 0.5 * t + 2.0 * t2 - 1.5 * t3;
        w[3] = -0.5 * t2 + 0.5 * t3;
    }
}
