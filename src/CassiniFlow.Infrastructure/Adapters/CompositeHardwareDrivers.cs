using System.Collections.Concurrent;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Composite <see cref="IMountDriver"/> aggregating hardware and optional simulated mount providers.
/// </summary>
public sealed class CompositeMountDriver : IMountDriver
{
    private readonly IReadOnlyList<IMountDriver> _providers;
    private readonly ConcurrentDictionary<string, IMountDriver> _idMap = new(StringComparer.OrdinalIgnoreCase);
    private IMountDriver? _active;

    public CompositeMountDriver(IEnumerable<IMountDriver> providers)
    {
        _providers = providers.Where(p => p is not CompositeMountDriver).ToArray();
    }

    public async Task<IReadOnlyList<MountDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<MountDescriptor>[] results = await Task.WhenAll(
            _providers.Select(p => p.DiscoverAsync(includeSimulated, cancellationToken))).ConfigureAwait(false);

        var all = new List<MountDescriptor>();
        _idMap.Clear();

        for (int i = 0; i < _providers.Count; i++)
        {
            IMountDriver provider = _providers[i];
            foreach (MountDescriptor item in results[i])
            {
                if (!includeSimulated && item.IsSimulated)
                {
                    continue;
                }

                _idMap[item.Id] = provider;
                all.Add(item);
            }
        }

        return all;
    }

    public async Task<MountStatus> ConnectAsync(string mountId, CancellationToken cancellationToken = default)
    {
        if (!_idMap.TryGetValue(mountId, out IMountDriver? target))
        {
            await DiscoverAsync(includeSimulated: true, cancellationToken).ConfigureAwait(false);
            _idMap.TryGetValue(mountId, out target);
        }

        if (target is null)
        {
            throw new InvalidOperationException($"Mount '{mountId}' was not found.");
        }

        if (_active is not null && !ReferenceEquals(_active, target))
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        _active = target;
        return await target.ConnectAsync(mountId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_active is not null)
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            _active = null;
        }
    }

    public Task<MountStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => _active is null
            ? Task.FromResult(new MountStatus(false, 0, 0, false, false, false))
            : _active.GetStatusAsync(cancellationToken);

    public Task PulseGuideAsync(GuideDirection direction, int durationMs, CancellationToken cancellationToken = default)
        => _active is null ? Task.CompletedTask : _active.PulseGuideAsync(direction, durationMs, cancellationToken);

    public Task SlewToAsync(double raHours, double decDegrees, CancellationToken cancellationToken = default)
        => _active is null ? Task.CompletedTask : _active.SlewToAsync(raHours, decDegrees, cancellationToken);
}

/// <summary>
/// Composite <see cref="IFocuserDriver"/> aggregating hardware and optional simulated focuser providers.
/// </summary>
public sealed class CompositeFocuserDriver : IFocuserDriver
{
    private readonly IReadOnlyList<IFocuserDriver> _providers;
    private readonly ConcurrentDictionary<string, IFocuserDriver> _idMap = new(StringComparer.OrdinalIgnoreCase);
    private IFocuserDriver? _active;

    public CompositeFocuserDriver(IEnumerable<IFocuserDriver> providers)
    {
        _providers = providers.Where(p => p is not CompositeFocuserDriver).ToArray();
    }

    public async Task<IReadOnlyList<FocuserDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FocuserDescriptor>[] results = await Task.WhenAll(
            _providers.Select(p => p.DiscoverAsync(includeSimulated, cancellationToken))).ConfigureAwait(false);

        var all = new List<FocuserDescriptor>();
        _idMap.Clear();

        for (int i = 0; i < _providers.Count; i++)
        {
            IFocuserDriver provider = _providers[i];
            foreach (FocuserDescriptor item in results[i])
            {
                if (!includeSimulated && item.IsSimulated)
                {
                    continue;
                }

                _idMap[item.Id] = provider;
                all.Add(item);
            }
        }

        return all;
    }

    public async Task<FocuserStatus> ConnectAsync(string focuserId, CancellationToken cancellationToken = default)
    {
        if (!_idMap.TryGetValue(focuserId, out IFocuserDriver? target))
        {
            await DiscoverAsync(includeSimulated: true, cancellationToken).ConfigureAwait(false);
            _idMap.TryGetValue(focuserId, out target);
        }

        if (target is null)
        {
            throw new InvalidOperationException($"Focuser '{focuserId}' was not found.");
        }

        if (_active is not null && !ReferenceEquals(_active, target))
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        _active = target;
        return await target.ConnectAsync(focuserId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_active is not null)
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            _active = null;
        }
    }

    public Task<FocuserStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => _active is null
            ? Task.FromResult(new FocuserStatus(false, 0, 50000, false))
            : _active.GetStatusAsync(cancellationToken);

    public Task MoveToAsync(int targetPosition, CancellationToken cancellationToken = default)
        => _active is null ? Task.CompletedTask : _active.MoveToAsync(targetPosition, cancellationToken);
}

/// <summary>
/// Composite <see cref="IFilterWheelDriver"/> aggregating ZWO EFW, Alpaca, and optional simulated providers.
/// </summary>
public sealed class CompositeFilterWheelDriver : IFilterWheelDriver
{
    private readonly IReadOnlyList<IFilterWheelDriver> _providers;
    private readonly ConcurrentDictionary<string, IFilterWheelDriver> _idMap = new(StringComparer.OrdinalIgnoreCase);
    private IFilterWheelDriver? _active;

    public CompositeFilterWheelDriver(IEnumerable<IFilterWheelDriver> providers)
    {
        _providers = providers.Where(p => p is not CompositeFilterWheelDriver).ToArray();
    }

    public async Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FilterWheelDescriptor>[] results = await Task.WhenAll(
            _providers.Select(p => p.DiscoverAsync(includeSimulated, cancellationToken))).ConfigureAwait(false);

        var all = new List<FilterWheelDescriptor>();
        _idMap.Clear();

        for (int i = 0; i < _providers.Count; i++)
        {
            IFilterWheelDriver provider = _providers[i];
            foreach (FilterWheelDescriptor item in results[i])
            {
                if (!includeSimulated && item.IsSimulated)
                {
                    continue;
                }

                _idMap[item.Id] = provider;
                all.Add(item);
            }
        }

        return all;
    }

    public async Task<FilterWheelStatus> ConnectAsync(string wheelId, CancellationToken cancellationToken = default)
    {
        if (!_idMap.TryGetValue(wheelId, out IFilterWheelDriver? target))
        {
            await DiscoverAsync(includeSimulated: true, cancellationToken).ConfigureAwait(false);
            _idMap.TryGetValue(wheelId, out target);
        }

        if (target is null)
        {
            throw new InvalidOperationException($"Filter wheel '{wheelId}' was not found.");
        }

        if (_active is not null && !ReferenceEquals(_active, target))
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }

        _active = target;
        return await target.ConnectAsync(wheelId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_active is not null)
        {
            await _active.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            _active = null;
        }
    }

    public Task<FilterWheelStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => _active is null
            ? Task.FromResult(new FilterWheelStatus(false, 0, "L", ["L", "R", "G", "B"], false))
            : _active.GetStatusAsync(cancellationToken);

    public Task SelectSlotAsync(int slotIndex, CancellationToken cancellationToken = default)
        => _active is null ? Task.CompletedTask : _active.SelectSlotAsync(slotIndex, cancellationToken);
}
