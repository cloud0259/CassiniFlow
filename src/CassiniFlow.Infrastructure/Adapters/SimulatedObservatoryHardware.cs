using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Simulated telescope mount driver (<c>IsSimulated = true</c>) for offline planetary automation testing.
/// </summary>
public sealed class SimulatedMountDriver : IMountDriver
{
    public const string SimulatedId = "sim-mount:0";
    private bool _connected;
    private double _raHours = 12.5;
    private double _decDegrees = 15.0;
    private bool _tracking = true;

    public Task<IReadOnlyList<MountDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        if (!includeSimulated)
        {
            return Task.FromResult<IReadOnlyList<MountDescriptor>>(Array.Empty<MountDescriptor>());
        }

        return Task.FromResult<IReadOnlyList<MountDescriptor>>(
        [
            new MountDescriptor(SimulatedId, "Simulated Equatorial Mount", "Simulator", IsSimulated: true)
        ]);
    }

    public Task<MountStatus> ConnectAsync(string mountId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(mountId, SimulatedId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unknown simulated mount '{mountId}'.");
        }

        _connected = true;
        return GetStatusAsync(cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _connected = false;
        return Task.CompletedTask;
    }

    public Task<MountStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new MountStatus(_connected, _raHours, _decDegrees, _tracking, false, false));

    public Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default)
    {
        if (_connected)
        {
            double deltaDeg = (Math.Clamp(durationMs, 1, 5000) / 1000.0) * 0.00417;
            switch (direction)
            {
                case GuideDirection.North:
                    _decDegrees = Math.Clamp(_decDegrees + deltaDeg, -90.0, 90.0);
                    break;
                case GuideDirection.South:
                    _decDegrees = Math.Clamp(_decDegrees - deltaDeg, -90.0, 90.0);
                    break;
                case GuideDirection.East:
                    _raHours = (_raHours + deltaDeg / 15.0) % 24.0;
                    break;
                case GuideDirection.West:
                    _raHours = (_raHours - deltaDeg / 15.0 + 24.0) % 24.0;
                    break;
            }
        }

        return Task.CompletedTask;
    }

    public Task SlewToAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default)
    {
        if (_connected)
        {
            _raHours = ((raHours % 24.0) + 24.0) % 24.0;
            _decDegrees = Math.Clamp(decDegrees, -90.0, 90.0);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Simulated motorized focuser (<c>IsSimulated = true</c>) with synthetic parabolic focus curve support.
/// </summary>
public sealed class SimulatedFocuserDriver : IFocuserDriver
{
    public const string SimulatedId = "sim-focuser:0";
    private bool _connected;
    private int _position = 12500;
    private const int MaxStep = 50000;

    public Task<IReadOnlyList<FocuserDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        if (!includeSimulated)
        {
            return Task.FromResult<IReadOnlyList<FocuserDescriptor>>(Array.Empty<FocuserDescriptor>());
        }

        return Task.FromResult<IReadOnlyList<FocuserDescriptor>>(
        [
            new FocuserDescriptor(SimulatedId, "Simulated Crayford Focuser", "Simulator", IsSimulated: true, MaxStep: MaxStep)
        ]);
    }

    public Task<FocuserStatus> ConnectAsync(string focuserId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(focuserId, SimulatedId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unknown simulated focuser '{focuserId}'.");
        }

        _connected = true;
        return GetStatusAsync(cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _connected = false;
        return Task.CompletedTask;
    }

    public Task<FocuserStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new FocuserStatus(_connected, _position, MaxStep, false, 18.4));

    public Task MoveToAsync(int targetPosition, CancellationToken cancellationToken = default)
    {
        if (_connected)
        {
            _position = Math.Clamp(targetPosition, 0, MaxStep);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Simulated 5-slot LRGB+IR filter wheel (<c>IsSimulated = true</c>).
/// </summary>
public sealed class SimulatedFilterWheelDriver : IFilterWheelDriver
{
    public const string SimulatedId = "sim-filterwheel:0";
    private static readonly IReadOnlyList<string> DefaultFilters = ["L", "R", "G", "B", "IR685"];
    private bool _connected;
    private int _currentSlot;

    public Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        if (!includeSimulated)
        {
            return Task.FromResult<IReadOnlyList<FilterWheelDescriptor>>(Array.Empty<FilterWheelDescriptor>());
        }

        return Task.FromResult<IReadOnlyList<FilterWheelDescriptor>>(
        [
            new FilterWheelDescriptor(SimulatedId, "Simulated 5-Slot Filter Wheel", "Simulator", DefaultFilters, IsSimulated: true)
        ]);
    }

    public Task<FilterWheelStatus> ConnectAsync(string wheelId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(wheelId, SimulatedId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unknown simulated filter wheel '{wheelId}'.");
        }

        _connected = true;
        return GetStatusAsync(cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _connected = false;
        return Task.CompletedTask;
    }

    public Task<FilterWheelStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new FilterWheelStatus(_connected, _currentSlot, DefaultFilters[_currentSlot], DefaultFilters, false));

    public Task SelectSlotAsync(int slotIndex, CancellationToken cancellationToken = default)
    {
        if (_connected)
        {
            _currentSlot = Math.Clamp(slotIndex, 0, DefaultFilters.Count - 1);
        }

        return Task.CompletedTask;
    }
}
