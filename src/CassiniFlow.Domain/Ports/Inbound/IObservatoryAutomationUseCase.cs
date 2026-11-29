using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Inbound;

/// <summary>
/// Inbound use case orchestrating planetary hardware automation:
/// Mount feature tracking, V-Curve autofocus, L-R-G-B filter sequences, and lunar/solar mosaics.
/// </summary>
public interface IObservatoryAutomationUseCase
{
    Task<IReadOnlyList<MountDescriptor>> DiscoverMountsAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<MountStatus> ConnectMountAsync(string mountId, CancellationToken cancellationToken = default);
    Task DisconnectMountAsync(CancellationToken cancellationToken = default);
    Task<MountStatus> GetMountStatusAsync(CancellationToken cancellationToken = default);
    Task<FeatureTrackingPulse?> ProcessFeatureTrackingShiftAsync(
        double shiftX,
        double shiftY,
        FeatureTrackingConfig config,
        CancellationToken cancellationToken = default);
    Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default);
    Task SlewMountAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FocuserDescriptor>> DiscoverFocusersAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<FocuserStatus> ConnectFocuserAsync(string focuserId, CancellationToken cancellationToken = default);
    Task DisconnectFocuserAsync(CancellationToken cancellationToken = default);
    Task<FocuserStatus> GetFocuserStatusAsync(CancellationToken cancellationToken = default);
    Task<FocuserStatus> MoveFocuserToAsync(int targetPosition, CancellationToken cancellationToken = default);
    Task<AutofocusResult> RunAutofocusVCurveAsync(
        AutofocusConfig config,
        Func<CancellationToken, Task<double>> sampleFocusScoreAsync,
        IProgress<AutofocusSample>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverFilterWheelsAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<FilterWheelStatus> ConnectFilterWheelAsync(string wheelId, CancellationToken cancellationToken = default);
    Task DisconnectFilterWheelAsync(CancellationToken cancellationToken = default);
    Task<FilterWheelStatus> GetFilterWheelStatusAsync(CancellationToken cancellationToken = default);
    Task<FilterWheelStatus> SelectFilterSlotAsync(int slotIndex, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> RunPlanetarySequenceAsync(
        IReadOnlyList<PlanetarySequenceStep> steps,
        SerCaptureOptions baseCaptureOptions,
        IProgress<PlanetarySequenceProgress>? progress = null,
        CancellationToken cancellationToken = default);

    IReadOnlyList<MosaicPanel> BuildMosaicGrid(MosaicGridConfig config);
    Task<MountStatus> SlewToMosaicPanelAsync(MosaicPanel panel, CancellationToken cancellationToken = default);
}
