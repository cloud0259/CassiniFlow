namespace CassiniFlow.Domain.Models;

/// <summary>
/// Préréglages d'ondelettes planétaires / lunaires pour le traitement en direct.
/// </summary>
public enum LiveWaveletPreset
{
    Neutral = 0,
    Subtle = 1,
    Planetary = 2,
    LunarSolar = 3,
    FineDetail = 4,
    Custom = 5
}

/// <summary>
/// Paramètres d'une couche dyadique d'ondelettes À Trous.
/// </summary>
public sealed class WaveletLayerSettings
{
    public double Sharpen { get; set; } = 1.0;
    public double Denoise { get; set; } = 0.0;
    public bool Enabled { get; set; } = true;

    public WaveletLayerSettings Clone() => new()
    {
        Sharpen = Sharpen,
        Denoise = Denoise,
        Enabled = Enabled
    };
}

/// <summary>
/// Configuration complète du moteur d'ondelettes À Trous temps réel (6 couches dyadiques : 1..32 px)
/// avec débruitage couleur (Cb/Cr) et saturation inspirés de SharpCap 4.2.
/// </summary>
public sealed class LiveWaveletSettings
{
    public const int LayerCount = 6;

    public bool Enabled { get; set; } = true;
    public bool BypassForCompare { get; set; }
    public bool LinkedWavelets { get; set; }
    public bool LuminanceOnly { get; set; } = true;
    public double GlobalMix { get; set; } = 1.0;
    public double FineDenoise { get; set; } = 0.25;
    public double ChromaDenoise { get; set; } = 0.35;
    public double Saturation { get; set; } = 1.0;
    public LiveWaveletPreset Preset { get; set; } = LiveWaveletPreset.Planetary;

    public WaveletLayerSettings[] Layers { get; set; } =
    [
        new() { Sharpen = 2.5, Denoise = 0.0, Enabled = true },
        new() { Sharpen = 4.5, Denoise = 0.0, Enabled = true },
        new() { Sharpen = 3.5, Denoise = 0.0, Enabled = true },
        new() { Sharpen = 2.0, Denoise = 0.0, Enabled = true },
        new() { Sharpen = 1.2, Denoise = 0.0, Enabled = true },
        new() { Sharpen = 1.0, Denoise = 0.0, Enabled = true }
    ];

    public LiveWaveletSettings Clone()
    {
        var layers = new WaveletLayerSettings[LayerCount];
        for (int i = 0; i < LayerCount; i++)
        {
            layers[i] = i < Layers.Length ? Layers[i].Clone() : new WaveletLayerSettings();
        }

        return new LiveWaveletSettings
        {
            Enabled = Enabled,
            BypassForCompare = BypassForCompare,
            LinkedWavelets = LinkedWavelets,
            LuminanceOnly = LuminanceOnly,
            GlobalMix = GlobalMix,
            FineDenoise = FineDenoise,
            ChromaDenoise = ChromaDenoise,
            Saturation = Saturation,
            Preset = Preset,
            Layers = layers
        };
    }

    public static LiveWaveletSettings CreatePreset(LiveWaveletPreset preset)
    {
        (double[] gains, double fineDenoise, double chromaDenoise) = preset switch
        {
            LiveWaveletPreset.Neutral => (new[] { 1.0, 1.0, 1.0, 1.0, 1.0, 1.0 }, 0.0, 0.0),
            LiveWaveletPreset.Subtle => (new[] { 1.8, 2.2, 1.6, 1.2, 1.0, 1.0 }, 0.15, 0.20),
            LiveWaveletPreset.LunarSolar => (new[] { 3.0, 4.0, 2.5, 1.5, 1.1, 1.0 }, 0.15, 0.10),
            LiveWaveletPreset.FineDetail => (new[] { 4.5, 5.5, 3.0, 1.6, 1.0, 1.0 }, 0.35, 0.30),
            _ => (new[] { 2.5, 4.5, 3.5, 2.0, 1.2, 1.0 }, 0.25, 0.35)
        };

        var layers = new WaveletLayerSettings[LayerCount];
        for (int i = 0; i < LayerCount; i++)
        {
            layers[i] = new WaveletLayerSettings
            {
                Sharpen = gains[i],
                Denoise = 0.0,
                Enabled = true
            };
        }

        return new LiveWaveletSettings
        {
            Enabled = true,
            BypassForCompare = false,
            LinkedWavelets = false,
            LuminanceOnly = true,
            GlobalMix = 1.0,
            FineDenoise = fineDenoise,
            ChromaDenoise = chromaDenoise,
            Saturation = 1.0,
            Preset = preset,
            Layers = layers
        };
    }
}
