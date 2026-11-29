using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CassiniFlow.Desktop.Theme;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Desktop.Controls;

/// <summary>
/// Cible visuelle vectorielle indiquant le décalage chromatique R/G/B mesuré pour le réglage d'un ADC physique.
/// Compatible thème Vision Nocturne.
/// </summary>
public sealed class AdcAlignmentIndicatorControl : Control
{
    public static readonly StyledProperty<AtmosphericDispersionCorrector.AdcAlignmentMeasurement> MeasurementProperty =
        AvaloniaProperty.Register<AdcAlignmentIndicatorControl, AtmosphericDispersionCorrector.AdcAlignmentMeasurement>(
            nameof(Measurement),
            new AtmosphericDispersionCorrector.AdcAlignmentMeasurement(0, 0, 0, 0, 0, 0, true));

    public AtmosphericDispersionCorrector.AdcAlignmentMeasurement Measurement
    {
        get => GetValue(MeasurementProperty);
        set => SetValue(MeasurementProperty, value);
    }

    static AdcAlignmentIndicatorControl()
    {
        AffectsRender<AdcAlignmentIndicatorControl>(MeasurementProperty);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 8 || h <= 8) return;

        bool isNightVision = Avalonia.Application.Current?.ActualThemeVariant == ThemeService.NightVisionVariant;
        IBrush bgBrush = ResolveBrush("AppConsoleLogBg", isNightVision ? Color.FromRgb(5, 0, 0) : Color.FromRgb(11, 15, 25));

        double size = Math.Min(w, h) - 6;
        double radius = Math.Max(8, size * 0.5);
        var center = new Point(w * 0.5, h * 0.5);

        var m = Measurement;
        Color statusColor = isNightVision
            ? (m.IsAligned ? Color.FromRgb(252, 165, 165) : Color.FromRgb(220, 38, 38))
            : (m.IsAligned ? Color.FromRgb(16, 185, 129) : Color.FromRgb(245, 158, 11));

        context.DrawEllipse(bgBrush, new Pen(new SolidColorBrush(statusColor), 1.6), center, radius, radius);

        // Cercles concentriques (tolérance 0.35 px, 1.5 px, 3.0 px)
        const double maxScalePx = 3.0;
        var ringBrush = new SolidColorBrush(isNightVision ? Color.FromArgb(70, 220, 38, 38) : Color.FromArgb(65, 148, 163, 184));
        var ringPen = new Pen(ringBrush, 1.0);
        context.DrawEllipse(null, ringPen, center, radius * (0.35 / maxScalePx), radius * (0.35 / maxScalePx));
        context.DrawEllipse(null, ringPen, center, radius * (1.5 / maxScalePx), radius * (1.5 / maxScalePx));

        // Réticule central (référence canal Vert)
        var centerColor = isNightVision ? Color.FromRgb(248, 113, 113) : Color.FromRgb(34, 197, 94);
        var crossPen = new Pen(new SolidColorBrush(centerColor), 1.0);
        context.DrawLine(crossPen, new Point(center.X - 6, center.Y), new Point(center.X + 6, center.Y));
        context.DrawLine(crossPen, new Point(center.X, center.Y - 6), new Point(center.X, center.Y + 6));

        // Vecteur directionnel lorsque désaligné
        if (!m.IsAligned && m.MagnitudePx > 0.05)
        {
            double angleRad = m.AngleDeg * (Math.PI / 180.0);
            double arrowLen = Math.Clamp(m.MagnitudePx / maxScalePx, 0.15, 0.92) * radius;
            var tip = new Point(center.X + Math.Cos(angleRad) * arrowLen, center.Y + Math.Sin(angleRad) * arrowLen);
            var arrowPen = new Pen(new SolidColorBrush(statusColor), 1.5);
            context.DrawLine(arrowPen, center, tip);
        }

        // Points Rouge et Bleu
        Point rPt = OffsetToPoint(center, radius, m.DxR, m.DyR, maxScalePx);
        Point bPt = OffsetToPoint(center, radius, m.DxB, m.DyB, maxScalePx);

        context.DrawEllipse(
            new SolidColorBrush(isNightVision ? Color.FromRgb(252, 165, 165) : Color.FromRgb(239, 68, 68)),
            null, rPt, 3.8, 3.8);
        context.DrawEllipse(
            new SolidColorBrush(isNightVision ? Color.FromRgb(185, 28, 28) : Color.FromRgb(59, 130, 246)),
            null, bPt, 3.8, 3.8);
    }

    private static Point OffsetToPoint(Point center, double radius, double dx, double dy, double maxScalePx)
    {
        double mag = Math.Sqrt(dx * dx + dy * dy);
        double scale = mag > maxScalePx && mag > 1e-6 ? (maxScalePx / mag) : 1.0;
        double px = (dx * scale / maxScalePx) * (radius * 0.88);
        double py = (dy * scale / maxScalePx) * (radius * 0.88);
        return new Point(center.X + px, center.Y + py);
    }

    private static IBrush ResolveBrush(string key, Color fallback)
    {
        if (Avalonia.Application.Current is { } app &&
            app.TryFindResource(key, app.ActualThemeVariant, out object? res) &&
            res is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }
}
