using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Résultat d'une corrélation de phase sub-pixel entre deux trames.
/// </summary>
public readonly record struct SurfaceCorrelationResult(
    bool IsValid,
    double ShiftX,
    double ShiftY,
    double Response);

/// <summary>
/// Port sortant pour l'alignement de surface (lunaire / solaire) par corrélation de phase FFT.
/// </summary>
public interface ISurfaceCorrelator
{
    SurfaceCorrelationResult ComputeShift(AstroFrame current, AstroFrame reference);
}
