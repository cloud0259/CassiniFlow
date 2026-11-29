using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Outbound port for telescope mount discovery, slewing, and pulse guiding.
/// </summary>
public interface IMountDriver
{
    Task<IReadOnlyList<MountDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<MountStatus> ConnectAsync(string mountId, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<MountStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default);
    Task SlewToAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outbound port for motorized focuser discovery and absolute/relative positioning.
/// </summary>
public interface IFocuserDriver
{
    Task<IReadOnlyList<FocuserDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<FocuserStatus> ConnectAsync(string focuserId, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<FocuserStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task MoveToAsync(int targetPosition, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outbound port for motorized filter wheel discovery and slot switching.
/// </summary>
public interface IFilterWheelDriver
{
    Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default);
    Task<FilterWheelStatus> ConnectAsync(string wheelId, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<FilterWheelStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task SelectSlotAsync(int slotIndex, CancellationToken cancellationToken = default);
}
