using System.Runtime.InteropServices;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Adaptateur optionnel multi-constructeurs (Player One, QHYCCD, ToupTek / Altair, SVBony).
/// Détecte dynamiquement les bibliothèques natives installées sur la machine sans jamais lever d'erreur si elles sont absentes.
/// </summary>
public sealed class OptionalNativeSdkCameraDriver : ICameraProvider
{
    private static readonly (string Vendor, string EnvVar, string[] LibraryCandidates)[] VendorSdks =
    [
        ("PlayerOne", "CASSINIFLOW_PLAYERONE_SDK_PATH", ["PlayerOneCamera.dll", "libPlayerOneCamera.so", "libPlayerOneCamera.dylib"]),
        ("QHYCCD", "CASSINIFLOW_QHY_SDK_PATH", ["qhyccd.dll", "libqhyccd.so", "libqhyccd.dylib"]),
        ("ToupTek", "CASSINIFLOW_TOUPTEK_SDK_PATH", ["toupcam.dll", "libtoupcam.so", "libtoupcam.dylib"]),
        ("SVBony", "CASSINIFLOW_SVBONY_SDK_PATH", ["SVBCameraSDK.dll", "libSVBCameraSDK.so", "libSVBCameraSDK.dylib"])
    ];

    public int Priority => 2;

    public event Action<string>? StreamFaulted;

    public bool IsConnected => false;
    public CameraDeviceInfo? ConnectedCamera => null;
    public bool IsStreaming => false;

    public bool CanHandle(string cameraId) =>
        !string.IsNullOrWhiteSpace(cameraId) &&
        (cameraId.StartsWith("p1://", StringComparison.OrdinalIgnoreCase) ||
         cameraId.StartsWith("qhy://", StringComparison.OrdinalIgnoreCase) ||
         cameraId.StartsWith("touptek://", StringComparison.OrdinalIgnoreCase) ||
         cameraId.StartsWith("svbony://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Liste les SDK constructeurs natifs effectivement trouvés et chargeables sur le système hôte.
    /// </summary>
    public static IReadOnlyList<string> GetAvailableNativeVendors()
    {
        var available = new List<string>();
        foreach (var (vendor, envVar, candidates) in VendorSdks)
        {
            if (TryProbeVendorLibrary(envVar, candidates))
            {
                available.Add(vendor);
            }
        }
        return available;
    }

    private static bool TryProbeVendorLibrary(string envVar, string[] candidates)
    {
        string? envPath = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath) &&
            NativeLibrary.TryLoad(envPath, out nint envHandle))
        {
            NativeLibrary.Free(envHandle);
            return true;
        }

        string baseDir = AppContext.BaseDirectory;
        foreach (string name in candidates)
        {
            string local = Path.Combine(baseDir, name);
            if (File.Exists(local) && NativeLibrary.TryLoad(local, out nint localHandle))
            {
                NativeLibrary.Free(localHandle);
                return true;
            }
            if (NativeLibrary.TryLoad(name, out nint sysHandle))
            {
                NativeLibrary.Free(sysHandle);
                return true;
            }
        }
        return false;
    }

    public IReadOnlyList<CameraDeviceInfo> DiscoverCameras()
    {
        // Aucun périphérique physique retourné si aucun SDK natif tiers n'est installé/connecté
        _ = GetAvailableNativeVendors();
        return [];
    }

    public bool Connect(string cameraId) => false;
    public void Disconnect() { }
    public void StartVideoStream(CameraStreamConfig config, Action<AstroFrame> onFrameCaptured)
        => StreamFaulted?.Invoke("No native vendor camera connected.");
    public void StopVideoStream() { }
    public void UpdateExposureAndGain(double exposureMs, int gain, int offset = 10, bool autoExposure = false, bool autoGain = false) { }
    public void UpdateWhiteBalance(int wbR, int wbB) { }
    public double GetSensorTemperatureCelsius() => 20.0;
    public int GetDroppedFramesCount() => 0;
    public void Dispose() { }
}
