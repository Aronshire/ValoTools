using System.IO;
using System.Text.Json;

namespace ValoTools.Services;

public sealed class AgentLoadoutPreset
{
    public Dictionary<string, PersonalizationGunOverride> Guns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ActiveExpressionsRawJson { get; set; }
    public string? SpraysRawJson { get; set; }
    public string? IdentityRawJson { get; set; }
}

public static class AgentLoadoutStore
{
    private static readonly object Sync = new();
    private static Dictionary<string, AgentLoadoutPreset>? _cache;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ValoTools",
        "agent-loadouts.json");

    public static AgentLoadoutPreset? GetPreset(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return null;
        lock (Sync)
        {
            var all = EnsureLoaded();
            return all.TryGetValue(agentId, out var preset) && preset.Guns.Count > 0 ? preset : null;
        }
    }

    public static bool HasPreset(string agentId) => GetPreset(agentId) is not null;

    public static int CountPresets()
    {
        lock (Sync)
        {
            return EnsureLoaded().Values.Count(preset => preset.Guns.Count > 0);
        }
    }

    public static void SetWeaponOverride(string agentId, PersonalizationGunOverride weaponOverride)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return;
        lock (Sync)
        {
            var all = EnsureLoaded();
            if (!all.TryGetValue(agentId, out var preset))
            {
                preset = new AgentLoadoutPreset();
                all[agentId] = preset;
            }
            preset.Guns[weaponOverride.WeaponId] = weaponOverride;
            SaveLocked(all);
        }
    }

    public static void RemoveWeaponOverride(string agentId, string weaponId)
    {
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(weaponId)) return;
        lock (Sync)
        {
            var all = EnsureLoaded();
            if (!all.TryGetValue(agentId, out var preset)) return;
            preset.Guns.Remove(weaponId);
            if (preset.Guns.Count == 0 && string.IsNullOrWhiteSpace(preset.IdentityRawJson))
                all.Remove(agentId);
            SaveLocked(all);
        }
    }

    public static void SaveSnapshotAsPreset(string agentId, RiotPersonalizationSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return;
        lock (Sync)
        {
            var all = EnsureLoaded();
            var guns = new Dictionary<string, PersonalizationGunOverride>(StringComparer.OrdinalIgnoreCase);
            foreach (var gun in snapshot.Guns)
            {
                var hasCharm = !string.IsNullOrWhiteSpace(gun.CharmInstanceId) &&
                               !string.IsNullOrWhiteSpace(gun.CharmId) &&
                               !string.IsNullOrWhiteSpace(gun.CharmLevelId);
                guns[gun.WeaponId] = new PersonalizationGunOverride(
                    gun.WeaponId,
                    gun.SkinId,
                    gun.SkinLevelId,
                    gun.ChromaId,
                    hasCharm ? CharmOverrideMode.Set : CharmOverrideMode.Clear,
                    gun.CharmInstanceId,
                    gun.CharmId,
                    gun.CharmLevelId);
            }

            all[agentId] = new AgentLoadoutPreset
            {
                Guns = guns,
                ActiveExpressionsRawJson = snapshot.ActiveExpressionsRawJson,
                SpraysRawJson = snapshot.SpraysRawJson,
                IdentityRawJson = snapshot.IdentityRawJson
            };
            SaveLocked(all);
        }
    }

    public static void DeletePreset(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return;
        lock (Sync)
        {
            var all = EnsureLoaded();
            if (all.Remove(agentId))
                SaveLocked(all);
        }
    }

    private static Dictionary<string, AgentLoadoutPreset> EnsureLoaded()
    {
        if (_cache is not null) return _cache;
        var loaded = new Dictionary<string, AgentLoadoutPreset>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(FilePath))
            {
                var raw = JsonSerializer.Deserialize<Dictionary<string, AgentLoadoutPreset>>(File.ReadAllText(FilePath));
                if (raw is not null)
                {
                    foreach (var (agentId, preset) in raw)
                    {
                        if (preset?.Guns is null) continue;
                        loaded[agentId] = new AgentLoadoutPreset
                        {
                            Guns = new Dictionary<string, PersonalizationGunOverride>(preset.Guns, StringComparer.OrdinalIgnoreCase),
                            ActiveExpressionsRawJson = preset.ActiveExpressionsRawJson,
                            SpraysRawJson = preset.SpraysRawJson,
                            IdentityRawJson = preset.IdentityRawJson
                        };
                    }
                }
            }
        }
        catch { }

        _cache = loaded;
        return _cache;
    }

    private static void SaveLocked(Dictionary<string, AgentLoadoutPreset> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
