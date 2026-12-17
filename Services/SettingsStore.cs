using System.IO;
using System.Text.Json;

namespace ValoTools.Services;

public static class SettingsStore
{
    private static string FilePath => SettingsPath("ValoTools");
    private static string LegacyFilePath => SettingsPath("ValoInsta");
    private sealed record AppSettings(
        string? AgentId,
        bool DiscordPresenceEnabled,
        string? Language,
        bool AutoApplyAgentLoadouts);

    private static string SettingsPath(string appName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName, "settings.json");

    public static string? LoadAgentId() => ReadSettings()?.AgentId;
    public static bool LoadDiscordPresenceEnabled() => ReadSettings()?.DiscordPresenceEnabled ?? false;
    public static string? LoadLanguage() => ReadSettings()?.Language;
    public static bool LoadAutoApplyAgentLoadouts() => ReadSettings()?.AutoApplyAgentLoadouts ?? true;

    private static AppSettings? ReadSettings()
    {
        foreach (var path in new[] { FilePath, LegacyFilePath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                var root = json.RootElement;
                var agentId = root.TryGetProperty("agentId", out var agent) && agent.ValueKind == JsonValueKind.String
                    ? agent.GetString() : null;
                var discordEnabled = root.TryGetProperty("discordPresenceEnabled", out var discord) &&
                                     discord.ValueKind == JsonValueKind.True;
                var language = root.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String
                    ? lang.GetString() : null;
                var autoApply = !root.TryGetProperty("autoApplyAgentLoadouts", out var autoProp) ||
                                autoProp.ValueKind != JsonValueKind.False;
                return new AppSettings(agentId, discordEnabled, language, autoApply);
            }
            catch { }
        }
        return null;
    }

    public static void SaveAgentId(string id)
    {
        var s = ReadSettings();
        Save(new AppSettings(id, s?.DiscordPresenceEnabled ?? false, s?.Language, s?.AutoApplyAgentLoadouts ?? true));
    }

    public static void SaveDiscordPresenceEnabled(bool enabled)
    {
        var s = ReadSettings();
        Save(new AppSettings(s?.AgentId, enabled, s?.Language, s?.AutoApplyAgentLoadouts ?? true));
    }

    public static void SaveLanguage(string languageCode)
    {
        var s = ReadSettings();
        Save(new AppSettings(s?.AgentId, s?.DiscordPresenceEnabled ?? false, languageCode, s?.AutoApplyAgentLoadouts ?? true));
    }

    public static void SaveAutoApplyAgentLoadouts(bool enabled)
    {
        var s = ReadSettings();
        Save(new AppSettings(s?.AgentId, s?.DiscordPresenceEnabled ?? false, s?.Language, enabled));
    }

    private static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new
            {
                agentId = settings.AgentId,
                discordPresenceEnabled = settings.DiscordPresenceEnabled,
                language = settings.Language,
                autoApplyAgentLoadouts = settings.AutoApplyAgentLoadouts
            }));
        }
        catch { /* Kaydedilememesi uygulama özelliklerini engellemez. */ }
    }
}
