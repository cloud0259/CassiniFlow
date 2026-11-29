namespace CassiniFlow.Domain.Models;

/// <summary>
/// État thermique instantané d'une caméra refroidie (TEC / Ventilateur / Anti-buée).
/// </summary>
public sealed record CameraThermalState(
    bool IsSupported,
    bool CoolerEnabled,
    double CurrentTemperatureC,
    double TargetTemperatureC,
    double CoolerPowerPercent,
    bool FanEnabled,
    int DewHeaterPercent,
    bool IsStabilized);

/// <summary>
/// Profil complet de capture Live réutilisable par cible (Jupiter, Saturne, Lune, Soleil H-Alpha, personnalisé).
/// </summary>
public sealed class LiveCaptureProfile
{
    public string Name { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    public string? CameraId { get; set; }
    public bool IsBuiltIn { get; set; }
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public CameraStreamConfig StreamConfig { get; set; } = new();
    public LiveStackingOptions StackingOptions { get; set; } = new();
    public SerCaptureOptions SerOptions { get; set; } = new();

    public static IReadOnlyList<LiveCaptureProfile> CreateBuiltInPresets()
    {
        return
        [
            new LiveCaptureProfile
            {
                Name = "Jupiter (Planétaire RGB)",
                TargetName = "Jupiter",
                IsBuiltIn = true,
                StreamConfig = new CameraStreamConfig { Width = 640, Height = 480, ExposureMs = 8.0, Gain = 260, BitDepth = 8, HighSpeedMode = true },
                StackingOptions = new LiveStackingOptions
                {
                    RollingBufferSize = 200,
                    KeepBestPercent = 30,
                    EnableDigitalAdc = true,
                    AutoDigitalAdc = true,
                    Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary)
                },
                SerOptions = new SerCaptureOptions { LimitMode = SerCaptureLimitMode.TimeLimited, DurationSeconds = 90, UseWinJuposNaming = true, WinJuposTargetName = "Jupiter" }
            },
            new LiveCaptureProfile
            {
                Name = "Saturne (Planétaire RGB)",
                TargetName = "Saturn",
                IsBuiltIn = true,
                StreamConfig = new CameraStreamConfig { Width = 640, Height = 480, ExposureMs = 18.0, Gain = 320, BitDepth = 8, HighSpeedMode = true },
                StackingOptions = new LiveStackingOptions
                {
                    RollingBufferSize = 250,
                    KeepBestPercent = 35,
                    EnableDigitalAdc = true,
                    AutoDigitalAdc = true,
                    Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.Planetary)
                },
                SerOptions = new SerCaptureOptions { LimitMode = SerCaptureLimitMode.TimeLimited, DurationSeconds = 120, UseWinJuposNaming = true, WinJuposTargetName = "Saturn" }
            },
            new LiveCaptureProfile
            {
                Name = "Lune (Surface Haute Résolution)",
                TargetName = "Moon",
                IsBuiltIn = true,
                StreamConfig = new CameraStreamConfig { Width = 1024, Height = 768, ExposureMs = 6.0, Gain = 180, BitDepth = 8, HighSpeedMode = true },
                StackingOptions = new LiveStackingOptions
                {
                    RollingBufferSize = 150,
                    AlignmentMethod = LiveAlignmentMethod.SurfacePhaseCorrelation,
                    KeepBestPercent = 25,
                    EnableDigitalAdc = false,
                    Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.LunarSolar)
                },
                SerOptions = new SerCaptureOptions { LimitMode = SerCaptureLimitMode.FrameLimited, MaxFrames = 1500 }
            },
            new LiveCaptureProfile
            {
                Name = "Soleil H-Alpha (Colorisation)",
                TargetName = "Sun",
                IsBuiltIn = true,
                StreamConfig = new CameraStreamConfig { Width = 1024, Height = 768, ExposureMs = 5.0, Gain = 150, BitDepth = 8, HighSpeedMode = true },
                StackingOptions = new LiveStackingOptions
                {
                    RollingBufferSize = 120,
                    AlignmentMethod = LiveAlignmentMethod.SurfacePhaseCorrelation,
                    KeepBestPercent = 20,
                    EnableDigitalAdc = false,
                    Wavelets = LiveWaveletSettings.CreatePreset(LiveWaveletPreset.LunarSolar),
                    Enhancements = new LiveEnhancementSettings { EnableSolarHAlphaColorize = true, HAlphaContrast = 1.15 }
                },
                SerOptions = new SerCaptureOptions { LimitMode = SerCaptureLimitMode.FrameLimited, MaxFrames = 1000 }
            }
        ];
    }
}

/// <summary>
/// Point d'accès réseau d'un serveur ASCOM Alpaca.
/// </summary>
public sealed record AlpacaServerEndpoint(string Host, int Port, int DeviceNumber = 0);

/// <summary>
/// Configuration du simulateur caméra avancé (dérive monture, turbulence seeing, bruit de lecture, vignettage, rotation).
/// </summary>
public sealed class SyntheticSimulationConfig
{
    public bool EnableMountDrift { get; set; } = true;
    public double DriftPixelsPerSecondX { get; set; } = 0.35;
    public double DriftPixelsPerSecondY { get; set; } = 0.20;
    public double SeeingVariability { get; set; } = 0.5;
    public double ReadNoiseLevel { get; set; } = 0.02;
    public double VignettingStrength { get; set; } = 0.15;
    public bool EnablePlanetaryRotation { get; set; } = true;
}
