namespace CassiniFlow.Domain.Models;

/// <summary>
/// Type de réticule vectoriel superposé sur la visionneuse Live.
/// </summary>
public enum LiveReticuleMode
{
    None = 0,
    Crosshair = 1,
    Circle = 2,
    Collimation = 3,
    MultiReticule = 4
}

/// <summary>
/// Mode d'isolation ou de conversion monochrome des canaux RVB à l'affichage (Display FX).
/// </summary>
public enum LiveChannelDisplayMode
{
    AllRgb = 0,
    RedOnly = 1,
    GreenOnly = 2,
    BlueOnly = 3,
    RedAsMono = 4,
    GreenAsMono = 5,
    BlueAsMono = 6
}

/// <summary>
/// Rotation d'affichage non destructive appliquée à la trame rendue.
/// </summary>
public enum LiveDisplayRotation
{
    None = 0,
    Rotate90 = 1,
    Rotate180 = 2,
    Rotate270 = 3
}

/// <summary>
/// Paramètres de Région d'Intérêt (ROI) logicielle et de suivi automatique Auto-ROI Tracking.
/// </summary>
public sealed class LiveRoiSettings
{
    public bool Enabled { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 320;
    public int Height { get; set; } = 320;
    public bool AutoTrack { get; set; }
    public int AutoTrackDeadbandPx { get; set; } = 3;

    public LiveRoiSettings Clone() => new()
    {
        Enabled = Enabled,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        AutoTrack = AutoTrack,
        AutoTrackDeadbandPx = AutoTrackDeadbandPx
    };
}

/// <summary>
/// Effets visuels d'affichage non destructifs (Display FX : canaux, négatif, flip, rotation, image fantôme).
/// </summary>
public sealed class LiveDisplayFxSettings
{
    public LiveChannelDisplayMode ChannelMode { get; set; } = LiveChannelDisplayMode.AllRgb;
    public bool InvertNegative { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public LiveDisplayRotation Rotation { get; set; } = LiveDisplayRotation.None;
    public bool EnableGhostOverlay { get; set; }
    public int GhostOpacityPercent { get; set; } = 40;

    public bool IsIdentity =>
        ChannelMode == LiveChannelDisplayMode.AllRgb &&
        !InvertNegative &&
        !FlipHorizontal &&
        !FlipVertical &&
        Rotation == LiveDisplayRotation.None;

    public LiveDisplayFxSettings Clone() => new()
    {
        ChannelMode = ChannelMode,
        InvertNegative = InvertNegative,
        FlipHorizontal = FlipHorizontal,
        FlipVertical = FlipVertical,
        Rotation = Rotation,
        EnableGhostOverlay = EnableGhostOverlay,
        GhostOpacityPercent = GhostOpacityPercent
    };
}

/// <summary>
/// Instantané de dérive cumulée (ΔX, ΔY) pour le graphique de dérive en direct (Drift Graph).
/// </summary>
public sealed record LiveDriftSnapshot(
    double CurrentDx,
    double CurrentDy,
    double MaxDriftPx,
    double DriftRatePxPerMin,
    double[] HistoryX,
    double[] HistoryY,
    int SampleCount);

/// <summary>
/// Mesure de concentricité d'une étoile défocalisée pour l'aide à la collimation.
/// </summary>
public sealed record LiveCollimationMeasurement(
    double CenterX,
    double CenterY,
    double InnerCenterX,
    double InnerCenterY,
    double OffsetX,
    double OffsetY,
    double ConcentricityErrorPx,
    double ScorePercent,
    bool IsValid);

/// <summary>
/// Valeur instantanée des pixels sous le curseur dans la visionneuse (ADU 16-bit et moyenne 3×3).
/// </summary>
public readonly record struct PixelReadoutInfo(
    int X,
    int Y,
    int Width,
    int Height,
    bool IsColor,
    ushort R16,
    ushort G16,
    ushort B16,
    double Mean3x3Percent);
