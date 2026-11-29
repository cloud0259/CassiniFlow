namespace CassiniFlow.Domain.Models;

/// <summary>
/// Direction of a telescope mount guide pulse.
/// </summary>
public enum GuideDirection
{
    North = 0,
    South = 1,
    East = 2,
    West = 3
}

/// <summary>
/// Descriptor for a discovered observatory mount.
/// </summary>
public sealed record MountDescriptor(
    string Id,
    string DisplayName,
    string BackendName,
    bool IsSimulated = false,
    bool CanPulseGuide = true,
    bool CanSlew = true);

/// <summary>
/// Live telemetry snapshot from a connected mount.
/// </summary>
public sealed record MountStatus(
    bool IsConnected,
    double RightAscensionHours,
    double DeclinationDegrees,
    bool IsTracking,
    bool IsSlewing,
    bool IsPulseGuiding,
    string? Message = null);

/// <summary>
/// Descriptor for a discovered motorized focuser.
/// </summary>
public sealed record FocuserDescriptor(
    string Id,
    string DisplayName,
    string BackendName,
    bool IsSimulated = false,
    int MaxStep = 50000,
    double StepSizeMicrons = 1.0);

/// <summary>
/// Live telemetry snapshot from a connected focuser.
/// </summary>
public sealed record FocuserStatus(
    bool IsConnected,
    int Position,
    int MaxStep,
    bool IsMoving,
    double? TemperatureCelsius = null);

/// <summary>
/// Descriptor for a discovered motorized filter wheel.
/// </summary>
public sealed record FilterWheelDescriptor(
    string Id,
    string DisplayName,
    string BackendName,
    IReadOnlyList<string> FilterNames,
    bool IsSimulated = false);

/// <summary>
/// Live telemetry snapshot from a connected filter wheel.
/// </summary>
public sealed record FilterWheelStatus(
    bool IsConnected,
    int CurrentSlot,
    string CurrentFilterName,
    IReadOnlyList<string> FilterNames,
    bool IsMoving);

/// <summary>
/// Closed-loop feature-tracking configuration using centroid shifts and mount guide pulses.
/// </summary>
public sealed record FeatureTrackingConfig(
    bool IsEnabled = false,
    double DeadbandPixels = 1.5,
    double Aggressiveness = 0.7,
    double MillisecondsPerPixel = 45.0,
    int MaxPulseMs = 600,
    int MinIntervalMs = 250,
    bool InvertRa = false,
    bool InvertDec = false);

/// <summary>
/// Resulting guide pulse command computed by <see cref="Services.FeatureTrackingController"/>.
/// </summary>
public sealed record FeatureTrackingPulse(
    double ShiftX,
    double ShiftY,
    GuideDirection? RaDirection,
    int RaDurationMs,
    GuideDirection? DecDirection,
    int DecDurationMs);

/// <summary>
/// Single sample point on an autofocus V-Curve.
/// </summary>
public sealed record AutofocusSample(int Position, double FocusScore);

/// <summary>
/// Configuration for an automated V-Curve focus scan.
/// </summary>
public sealed record AutofocusConfig(
    int StepRange = 300,
    int StepCount = 9,
    int SettleMs = 250,
    int SamplesPerStep = 2);

/// <summary>
/// Result of an autofocus V-Curve run.
/// </summary>
public sealed record AutofocusResult(
    bool Success,
    int BestPosition,
    double BestPredictedScore,
    double RSquared,
    IReadOnlyList<AutofocusSample> Samples,
    string Message);

/// <summary>
/// One step in a planetary filter sequence (e.g., L, R, G, B).
/// </summary>
public sealed record PlanetarySequenceStep(
    int FilterSlot,
    string FilterName,
    int DurationSeconds,
    int RepeatCount = 1);

/// <summary>
/// Live progress report of a running planetary L-R-G-B capture sequence.
/// </summary>
public sealed record PlanetarySequenceProgress(
    bool IsRunning,
    int CurrentStepIndex,
    int TotalSteps,
    string CurrentFilterName,
    int CurrentRepeat,
    int TotalRepeats,
    string StatusMessage,
    IReadOnlyList<string> RecordedFiles);

/// <summary>
/// Definition of a lunar/solar mosaic grid around an origin RA/Dec.
/// </summary>
public sealed record MosaicGridConfig(
    double CenterRaHours,
    double CenterDecDegrees,
    int Columns = 2,
    int Rows = 2,
    double SensorWidthArcmin = 12.0,
    double SensorHeightArcmin = 9.0,
    double OverlapPercent = 20.0);

/// <summary>
/// Single panel within a computed mosaic grid.
/// </summary>
public sealed record MosaicPanel(
    int Index,
    int Row,
    int Column,
    double RaHours,
    double DecDegrees,
    bool IsVisited = false);
