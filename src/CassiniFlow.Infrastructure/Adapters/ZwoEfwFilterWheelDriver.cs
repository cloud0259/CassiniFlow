using System.Runtime.InteropServices;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Safe native adapter for ZWO EFW motorized filter wheels.
/// Dynamically probes <c>EFW_filter.dll</c> / <c>libEFWFilter.so</c> / <c>libEFWFilter.dylib</c>
/// via <see cref="NativeLibrary.TryLoad"/> and returns empty discovery when absent.
/// </summary>
public sealed class ZwoEfwFilterWheelDriver : IFilterWheelDriver
{
    private const string IdPrefix = "zwo-efw:";
    private static readonly string[] CandidateLibraryNames =
    [
        "EFW_filter.dll",
        "EFW_filter",
        "libEFWFilter.so",
        "libEFWFilter.dylib"
    ];

    private readonly IntPtr _libraryHandle;
    private readonly EfwGetNumDelegate? _getNum;
    private readonly EfwGetIdDelegate? _getId;
    private readonly EfwOpenDelegate? _open;
    private readonly EfwCloseDelegate? _close;
    private readonly EfwGetPropertyDelegate? _getProperty;
    private readonly EfwGetPositionDelegate? _getPosition;
    private readonly EfwSetPositionDelegate? _setPosition;

    private int? _connectedId;
    private int _slotCount = 5;
    private IReadOnlyList<string> _filterNames = ["L", "R", "G", "B", "IR"];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct EfwInfo
    {
        public int ID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Name;
        public int SlotNum;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwGetNumDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwGetIdDelegate(int index, out int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwOpenDelegate(int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwCloseDelegate(int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwGetPropertyDelegate(int id, out EfwInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwGetPositionDelegate(int id, out int position);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EfwSetPositionDelegate(int id, int position);

    public bool IsNativeSdkAvailable => _libraryHandle != IntPtr.Zero && _getNum is not null;

    public ZwoEfwFilterWheelDriver()
    {
        foreach (string candidate in CandidateLibraryNames)
        {
            if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
            {
                _libraryHandle = handle;
                break;
            }
        }

        if (_libraryHandle != IntPtr.Zero)
        {
            _getNum = TryGetExport<EfwGetNumDelegate>("EFWGetNum");
            _getId = TryGetExport<EfwGetIdDelegate>("EFWGetID");
            _open = TryGetExport<EfwOpenDelegate>("EFWOpen");
            _close = TryGetExport<EfwCloseDelegate>("EFWClose");
            _getProperty = TryGetExport<EfwGetPropertyDelegate>("EFWGetProperty");
            _getPosition = TryGetExport<EfwGetPositionDelegate>("EFWGetPosition");
            _setPosition = TryGetExport<EfwSetPositionDelegate>("EFWSetPosition");
        }
    }

    private T? TryGetExport<T>(string name) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(_libraryHandle, name, out IntPtr addr))
        {
            return Marshal.GetDelegateForFunctionPointer<T>(addr);
        }

        return null;
    }

    public Task<IReadOnlyList<FilterWheelDescriptor>> DiscoverAsync(bool includeSimulated, CancellationToken cancellationToken = default)
    {
        if (!IsNativeSdkAvailable || _getNum is null || _getId is null)
        {
            return Task.FromResult<IReadOnlyList<FilterWheelDescriptor>>(Array.Empty<FilterWheelDescriptor>());
        }

        int count = Math.Clamp(_getNum(), 0, 16);
        var list = new List<FilterWheelDescriptor>(count);
        for (int i = 0; i < count; i++)
        {
            if (_getId(i, out int efwId) != 0)
            {
                continue;
            }

            string name = $"ZWO EFW #{efwId}";
            int slots = 5;
            if (_open is not null && _open(efwId) == 0)
            {
                if (_getProperty is not null && _getProperty(efwId, out EfwInfo info) == 0)
                {
                    if (!string.IsNullOrWhiteSpace(info.Name))
                    {
                        name = info.Name.Trim();
                    }

                    slots = Math.Clamp(info.SlotNum, 1, 12);
                }

                _close?.Invoke(efwId);
            }

            list.Add(new FilterWheelDescriptor(
                $"{IdPrefix}{efwId}",
                name,
                "ZWO EFW SDK",
                BuildDefaultFilterNames(slots),
                IsSimulated: false));
        }

        return Task.FromResult<IReadOnlyList<FilterWheelDescriptor>>(list);
    }

    public Task<FilterWheelStatus> ConnectAsync(string wheelId, CancellationToken cancellationToken = default)
    {
        if (!IsNativeSdkAvailable || _open is null)
        {
            throw new InvalidOperationException("ZWO EFW SDK is not available.");
        }

        if (!wheelId.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(wheelId[IdPrefix.Length..], out int efwId))
        {
            throw new InvalidOperationException($"Unsupported ZWO EFW id '{wheelId}'.");
        }

        int rc = _open(efwId);
        if (rc != 0)
        {
            throw new InvalidOperationException($"EFWOpen failed with code {rc}.");
        }

        _connectedId = efwId;
        if (_getProperty is not null && _getProperty(efwId, out EfwInfo info) == 0)
        {
            _slotCount = Math.Clamp(info.SlotNum, 1, 12);
            _filterNames = BuildDefaultFilterNames(_slotCount);
        }

        return GetStatusAsync(cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedId is int efwId)
        {
            _close?.Invoke(efwId);
            _connectedId = null;
        }

        return Task.CompletedTask;
    }

    public Task<FilterWheelStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (_connectedId is not int efwId || _getPosition is null)
        {
            return Task.FromResult(new FilterWheelStatus(false, 0, _filterNames[0], _filterNames, false));
        }

        int rc = _getPosition(efwId, out int pos);
        bool moving = rc != 0 || pos < 0;
        int safeSlot = pos >= 0 && pos < _filterNames.Count ? pos : 0;
        return Task.FromResult(new FilterWheelStatus(true, safeSlot, _filterNames[safeSlot], _filterNames, moving));
    }

    public Task SelectSlotAsync(int slotIndex, CancellationToken cancellationToken = default)
    {
        if (_connectedId is int efwId && _setPosition is not null)
        {
            int clamped = Math.Clamp(slotIndex, 0, Math.Max(0, _slotCount - 1));
            _setPosition(efwId, clamped);
        }

        return Task.CompletedTask;
    }

    private static IReadOnlyList<string> BuildDefaultFilterNames(int slots)
    {
        string[] defaults = ["L", "R", "G", "B", "IR685", "CH4", "Ha", "OIII"];
        return Enumerable.Range(0, slots)
            .Select(i => i < defaults.Length ? defaults[i] : $"Slot {i + 1}")
            .ToArray();
    }
}
