using System.Text.Json;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;

namespace CassiniFlow.Infrastructure.Serialization;

/// <summary>
/// Persistance JSON des profils de capture Live (%APPDATA%/CassiniFlow/live_profiles/*.json)
/// complétée par les préréglages astronomiques intégrés.
/// </summary>
public sealed class JsonLiveCaptureProfileStore : ILiveCaptureProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _profilesDirectory;

    public JsonLiveCaptureProfileStore(string? customDirectory = null)
    {
        _profilesDirectory = !string.IsNullOrWhiteSpace(customDirectory)
            ? customDirectory
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CassiniFlow",
                "live_profiles");
    }

    public IReadOnlyList<LiveCaptureProfile> ListProfiles()
    {
        var result = new List<LiveCaptureProfile>(LiveCaptureProfile.CreateBuiltInPresets());
        if (!Directory.Exists(_profilesDirectory))
        {
            return result;
        }

        var userProfiles = new List<LiveCaptureProfile>();
        foreach (string file in Directory.EnumerateFiles(_profilesDirectory, "*.json"))
        {
            try
            {
                var p = JsonSerializer.Deserialize<LiveCaptureProfile>(File.ReadAllText(file), JsonOptions);
                if (p is not null && !string.IsNullOrWhiteSpace(p.Name))
                {
                    p.IsBuiltIn = false;
                    userProfiles.Add(p);
                }
            }
            catch
            {
                // Ignorer un profil corrompu
            }
        }

        userProfiles.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        result.AddRange(userProfiles);
        return result;
    }

    public LiveCaptureProfile? LoadProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return ListProfiles().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public void SaveProfile(LiveCaptureProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new ArgumentException("Profile name cannot be empty.", nameof(profile));
        }

        Directory.CreateDirectory(_profilesDirectory);
        profile.IsBuiltIn = false;
        profile.SavedAtUtc = DateTime.UtcNow;

        string path = Path.Combine(_profilesDirectory, SanitizeFileName(profile.Name) + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(profile, JsonOptions));
    }

    public bool DeleteProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !Directory.Exists(_profilesDirectory))
        {
            return false;
        }

        string path = Path.Combine(_profilesDirectory, SanitizeFileName(name) + ".json");
        if (!File.Exists(path)) return false;

        File.Delete(path);
        return true;
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        char[] chars = raw.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }
        return new string(chars);
    }
}
