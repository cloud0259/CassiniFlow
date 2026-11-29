using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Pure domain proportional controller converting image-plane pixel shifts into mount guide pulses.
/// </summary>
public static class FeatureTrackingController
{
    /// <summary>
    /// Computes RA and Dec guide pulse durations from centroid displacement, honoring deadband and clamping.
    /// Returns null when both axes are within the deadband.
    /// </summary>
    public static FeatureTrackingPulse? ComputePulse(double shiftX, double shiftY, FeatureTrackingConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsEnabled)
        {
            return null;
        }

        double deadband = Math.Max(0.0, config.DeadbandPixels);
        double gain = Math.Clamp(config.Aggressiveness, 0.05, 2.0);
        double msPerPx = Math.Clamp(config.MillisecondsPerPixel, 1.0, 1000.0);
        int maxPulse = Math.Clamp(config.MaxPulseMs, 10, 5000);

        GuideDirection? raDir = null;
        int raMs = 0;
        if (Math.Abs(shiftX) > deadband)
        {
            bool positive = shiftX > 0;
            if (config.InvertRa)
            {
                positive = !positive;
            }

            raDir = positive ? GuideDirection.East : GuideDirection.West;
            raMs = Math.Clamp((int)Math.Round(Math.Abs(shiftX) * gain * msPerPx), 10, maxPulse);
        }

        GuideDirection? decDir = null;
        int decMs = 0;
        if (Math.Abs(shiftY) > deadband)
        {
            bool positive = shiftY > 0;
            if (config.InvertDec)
            {
                positive = !positive;
            }

            decDir = positive ? GuideDirection.North : GuideDirection.South;
            decMs = Math.Clamp((int)Math.Round(Math.Abs(shiftY) * gain * msPerPx), 10, maxPulse);
        }

        if (raDir is null && decDir is null)
        {
            return null;
        }

        return new FeatureTrackingPulse(shiftX, shiftY, raDir, raMs, decDir, decMs);
    }
}

/// <summary>
/// Pure domain quadratic V-Curve fitter used to locate peak planetary focus score.
/// </summary>
public static class AutofocusVCurveFitter
{
    /// <summary>
    /// Fits a parabola <c>y = a*x^2 + b*x + c</c> over focus samples to find the optimal focuser step.
    /// Falls back to the highest observed sample when samples are insufficient or non-concave.
    /// </summary>
    public static (int BestPosition, double PredictedScore, double RSquared) FitBestFocus(
        IReadOnlyList<AutofocusSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            return (0, 0.0, 0.0);
        }

        AutofocusSample bestObserved = samples.OrderByDescending(s => s.FocusScore).First();
        if (samples.Count < 3)
        {
            return (bestObserved.Position, bestObserved.FocusScore, 0.0);
        }

        int minPos = samples.Min(s => s.Position);
        int maxPos = samples.Max(s => s.Position);
        double span = Math.Max(1.0, maxPos - minPos);
        double center = 0.5 * (minPos + maxPos);

        // Normalize positions around center to keep the 3x3 normal matrix well-conditioned.
        double s0 = samples.Count;
        double s1 = 0, s2 = 0, s3 = 0, s4 = 0;
        double y0 = 0, y1 = 0, y2 = 0;

        foreach (AutofocusSample sample in samples)
        {
            double x = (sample.Position - center) / span;
            double x2 = x * x;
            s1 += x;
            s2 += x2;
            s3 += x2 * x;
            s4 += x2 * x2;
            y0 += sample.FocusScore;
            y1 += x * sample.FocusScore;
            y2 += x2 * sample.FocusScore;
        }

        // Solve [s4 s3 s2; s3 s2 s1; s2 s1 s0] * [a; b; c] = [y2; y1; y0] via Gaussian elimination.
        double[,] m =
        {
            { s4, s3, s2, y2 },
            { s3, s2, s1, y1 },
            { s2, s1, s0, y0 }
        };

        if (!TrySolve3x3(m, out double a, out double b, out double c))
        {
            return (bestObserved.Position, bestObserved.FocusScore, 0.0);
        }

        double meanY = y0 / s0;
        double ssTot = 0;
        double ssRes = 0;
        foreach (AutofocusSample sample in samples)
        {
            double x = (sample.Position - center) / span;
            double pred = a * x * x + b * x + c;
            double diff = sample.FocusScore - pred;
            ssRes += diff * diff;
            double tot = sample.FocusScore - meanY;
            ssTot += tot * tot;
        }

        double rSquared = ssTot > 1e-12 ? Math.Clamp(1.0 - (ssRes / ssTot), 0.0, 1.0) : 0.0;

        // Higher focus score = sharper image, so we require a downward-opening parabola (a < 0).
        if (a >= -1e-9 || double.IsNaN(a) || double.IsNaN(b))
        {
            return (bestObserved.Position, bestObserved.FocusScore, rSquared);
        }

        double xPeak = -b / (2.0 * a);
        double posPeak = center + xPeak * span;
        int clampedPos = (int)Math.Round(Math.Clamp(posPeak, minPos, maxPos));
        double xClamped = (clampedPos - center) / span;
        double predicted = a * xClamped * xClamped + b * xClamped + c;

        return (clampedPos, predicted, rSquared);
    }

    private static bool TrySolve3x3(double[,] m, out double x0, out double x1, out double x2)
    {
        x0 = x1 = x2 = 0;
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(m[col, col]);
            for (int r = col + 1; r < 3; r++)
            {
                double v = Math.Abs(m[r, col]);
                if (v > maxVal)
                {
                    maxVal = v;
                    pivot = r;
                }
            }

            if (maxVal < 1e-12)
            {
                return false;
            }

            if (pivot != col)
            {
                for (int c = col; c < 4; c++)
                {
                    (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
                }
            }

            double div = m[col, col];
            for (int c = col; c < 4; c++)
            {
                m[col, c] /= div;
            }

            for (int r = 0; r < 3; r++)
            {
                if (r == col) continue;
                double factor = m[r, col];
                for (int c = col; c < 4; c++)
                {
                    m[r, c] -= factor * m[col, c];
                }
            }
        }

        x0 = m[0, 3];
        x1 = m[1, 3];
        x2 = m[2, 3];
        return true;
    }
}

/// <summary>
/// Pure domain planner computing serpentine mosaic panel coordinates for lunar/solar imaging.
/// </summary>
public static class MosaicGridPlanner
{
    /// <summary>
    /// Computes an ordered serpentine grid of <see cref="MosaicPanel"/> targets around the center RA/Dec.
    /// </summary>
    public static IReadOnlyList<MosaicPanel> BuildGrid(MosaicGridConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        int cols = Math.Clamp(config.Columns, 1, 10);
        int rows = Math.Clamp(config.Rows, 1, 10);
        double overlap = Math.Clamp(config.OverlapPercent, 0.0, 60.0) / 100.0;

        double stepWidthDeg = Math.Max(0.001, config.SensorWidthArcmin / 60.0 * (1.0 - overlap));
        double stepHeightDeg = Math.Max(0.001, config.SensorHeightArcmin / 60.0 * (1.0 - overlap));

        double cosDec = Math.Max(0.1, Math.Cos(config.CenterDecDegrees * Math.PI / 180.0));
        double stepRaHours = (stepWidthDeg / cosDec) / 15.0;

        var panels = new List<MosaicPanel>(rows * cols);
        double colCenter = (cols - 1) * 0.5;
        double rowCenter = (rows - 1) * 0.5;

        int index = 0;
        for (int r = 0; r < rows; r++)
        {
            double decOffset = (rowCenter - r) * stepHeightDeg;
            double dec = Math.Clamp(config.CenterDecDegrees + decOffset, -90.0, 90.0);

            bool reverse = r % 2 == 1;
            for (int step = 0; step < cols; step++)
            {
                int c = reverse ? (cols - 1 - step) : step;
                double raOffset = (c - colCenter) * stepRaHours;
                double ra = (config.CenterRaHours + raOffset) % 24.0;
                if (ra < 0)
                {
                    ra += 24.0;
                }

                panels.Add(new MosaicPanel(index++, r, c, ra, dec));
            }
        }

        return panels;
    }
}
