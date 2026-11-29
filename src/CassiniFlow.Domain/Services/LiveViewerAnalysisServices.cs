using System.Diagnostics;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Enregistre l'historique glissant de dérive (ΔX, ΔY) pour le graphique de dérive en direct.
/// </summary>
public sealed class LiveDriftTrackerService
{
    private const int Capacity = 180;
    private readonly object _sync = new();
    private readonly double[] _hx = new double[Capacity];
    private readonly double[] _hy = new double[Capacity];
    private readonly long[] _ticks = new long[Capacity];
    private int _head;
    private int _count;
    private double _maxDriftPx;

    public void RecordSample(double dx, double dy)
    {
        lock (_sync)
        {
            _hx[_head] = dx;
            _hy[_head] = dy;
            _ticks[_head] = Stopwatch.GetTimestamp();
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;

            double mag = Math.Sqrt(dx * dx + dy * dy);
            if (mag > _maxDriftPx) _maxDriftPx = mag;
        }
    }

    public LiveDriftSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                return new LiveDriftSnapshot(0, 0, 0, 0, [], [], 0);
            }

            var outX = new double[_count];
            var outY = new double[_count];
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                int idx = (start + i) % Capacity;
                outX[i] = _hx[idx];
                outY[i] = _hy[idx];
            }

            int lastIdx = (_head - 1 + Capacity) % Capacity;
            double curX = _hx[lastIdx];
            double curY = _hy[lastIdx];

            double ratePerMin = 0.0;
            if (_count >= 2)
            {
                double elapsedSec = (_ticks[lastIdx] - _ticks[start]) / (double)Stopwatch.Frequency;
                if (elapsedSec > 0.2)
                {
                    double deltaX = curX - _hx[start];
                    double deltaY = curY - _hy[start];
                    double dist = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
                    ratePerMin = dist / (elapsedSec / 60.0);
                }
            }

            return new LiveDriftSnapshot(curX, curY, _maxDriftPx, ratePerMin, outX, outY, _count);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _head = 0;
            _count = 0;
            _maxDriftPx = 0;
        }
    }
}

/// <summary>
/// Analyseur de concentricité d'étoile défocalisée pour l'assistant de collimation en direct.
/// </summary>
public static unsafe class LiveCollimationAnalyzer
{
    public static LiveCollimationMeasurement Measure(AstroFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        if (w < 16 || h < 16 || (ch != 1 && ch != 3) || frame.Data.Length < w * h * ch)
        {
            return new LiveCollimationMeasurement(w * 0.5, h * 0.5, w * 0.5, h * 0.5, 0, 0, 0, 100, false);
        }

        ushort maxVal = 0;
        ushort minVal = 65535;
        fixed (ushort* pData = frame.Data)
        {
            for (int y = 0; y < h; y += 2)
            {
                for (int x = 0; x < w; x += 2)
                {
                    ushort luma = ch == 1
                        ? pData[y * w + x]
                        : (ushort)((pData[(y * w + x) * 3] * 77 + pData[(y * w + x) * 3 + 1] * 150 + pData[(y * w + x) * 3 + 2] * 29) >> 8);
                    if (luma > maxVal) maxVal = luma;
                    if (luma < minVal) minVal = luma;
                }
            }

            int dyn = maxVal - minVal;
            if (dyn < 1500)
            {
                return new LiveCollimationMeasurement(w * 0.5, h * 0.5, w * 0.5, h * 0.5, 0, 0, 0, 100, false);
            }

            double thresh = minVal + dyn * 0.25;
            double sumX = 0, sumY = 0;
            int minX = w, minY = h, maxX = -1, maxY = -1;
            int count = 0;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    ushort luma = ch == 1
                        ? pData[y * w + x]
                        : (ushort)((pData[(y * w + x) * 3] * 77 + pData[(y * w + x) * 3 + 1] * 150 + pData[(y * w + x) * 3 + 2] * 29) >> 8);
                    if (luma >= thresh)
                    {
                        sumX += x;
                        sumY += y;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        count++;
                    }
                }
            }

            if (count < 16 || maxX <= minX || maxY <= minY)
            {
                return new LiveCollimationMeasurement(w * 0.5, h * 0.5, w * 0.5, h * 0.5, 0, 0, 0, 100, false);
            }

            double outerCx = (minX + maxX) * 0.5;
            double outerCy = (minY + maxY) * 0.5;
            double outerR = Math.Max(4.0, Math.Max(maxX - minX, maxY - minY) * 0.5);
            double innerR2 = Math.Pow(outerR * 0.55, 2);

            double innerSumW = 0, innerSumX = 0, innerSumY = 0;
            for (int y = minY; y <= maxY; y++)
            {
                double dy = y - outerCy;
                for (int x = minX; x <= maxX; x++)
                {
                    double dx = x - outerCx;
                    if (dx * dx + dy * dy > innerR2) continue;

                    ushort luma = ch == 1
                        ? pData[y * w + x]
                        : (ushort)((pData[(y * w + x) * 3] * 77 + pData[(y * w + x) * 3 + 1] * 150 + pData[(y * w + x) * 3 + 2] * 29) >> 8);
                    double wt = Math.Max(0.0, luma - minVal);
                    innerSumW += wt;
                    innerSumX += x * wt;
                    innerSumY += y * wt;
                }
            }

            double innerCx = innerSumW > 1e-3 ? innerSumX / innerSumW : (sumX / count);
            double innerCy = innerSumW > 1e-3 ? innerSumY / innerSumW : (sumY / count);
            double offX = innerCx - outerCx;
            double offY = innerCy - outerCy;
            double errPx = Math.Sqrt(offX * offX + offY * offY);
            double score = Math.Clamp(100.0 - errPx * 12.0, 0.0, 100.0);

            return new LiveCollimationMeasurement(outerCx, outerCy, innerCx, innerCy, offX, offY, errPx, score, true);
        }
    }
}
