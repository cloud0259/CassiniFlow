using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Port sortant pour le contrôle thermique (refroidissement Peltier TEC, ventilateur, résistance anti-buée).
/// </summary>
public interface ICameraThermalControl
{
    CameraThermalState GetThermalState();
    void SetCoolerEnabled(bool enabled);
    void SetTargetTemperatureCelsius(double targetTempC);
    void SetFanEnabled(bool enabled);
    void SetDewHeaterPercent(int percent);
}
