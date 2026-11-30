using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Port sortant de persistance des profils de capture Live (préréglages intégrés + profils utilisateur JSON).
/// </summary>
public interface ILiveCaptureProfileStore
{
    IReadOnlyList<LiveCaptureProfile> ListProfiles();
    LiveCaptureProfile? LoadProfile(string name);
    void SaveProfile(LiveCaptureProfile profile);
    bool DeleteProfile(string name);
}
