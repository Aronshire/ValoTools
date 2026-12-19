using DiscordRPC;
using DiscordRPC.Logging;
using System.Net.Http;
using System.Text.Json;

namespace ValoTools.Services;

internal sealed record DiscordPresenceUpdate(string Status, string Preview, bool IsConnected);
internal sealed record ValorantMapInfo(string Name, string? ImageUrl);

internal sealed class DiscordPresenceService(RiotClient riot, Func<IReadOnlyCollection<Agent>> getAgents)
{
    // Existing ValoCord Discord application ID, retained so its registered application remains usable.
    private const string ClientId = "1025869206253748295";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly Dictionary<string, Dictionary<string, ValorantMapInfo>> MapsByLocale = new(StringComparer.OrdinalIgnoreCase);

    // Discord Developer Portal Rich Presence Art Asset keys (1024x1024 square PNGs) indexed by Riot mapUrl.
    private static readonly Dictionary<string, string> DiscordMapAssetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/Game/Maps/Ascent/Ascent"] = "map_ascent",
        ["/Game/Maps/Bonsai/Bonsai"] = "map_split",
        ["/Game/Maps/Canyon/Canyon"] = "map_fracture",
        ["/Game/Maps/Duality/Duality"] = "map_bind",
        ["/Game/Maps/Foxtrot/Foxtrot"] = "map_breeze",
        ["/Game/Maps/Infinity/Infinity"] = "map_abyss",
        ["/Game/Maps/Jam/Jam"] = "map_lotus",
        ["/Game/Maps/Juliett/Juliett"] = "map_sunset",
        ["/Game/Maps/Pitt/Pitt"] = "map_pearl",
        ["/Game/Maps/Plummet/Plummet"] = "map_summit",
        ["/Game/Maps/Port/Port"] = "map_icebox",
        ["/Game/Maps/Rook/Rook"] = "map_corrode",
        ["/Game/Maps/Triad/Triad"] = "map_haven",
        ["/Game/Maps/HURM/HURM_Alley/HURM_Alley"] = "map_district",
        ["/Game/Maps/HURM/HURM_Bowl/HURM_Bowl"] = "map_kasbah",
        ["/Game/Maps/HURM/HURM_Helix/HURM_Helix"] = "map_drift",
        ["/Game/Maps/HURM/HURM_HighTide/HURM_HighTide"] = "map_glitch",
        ["/Game/Maps/HURM/HURM_Yard/HURM_Yard"] = "map_piazza",
        ["/Game/Maps/AbilityDraft/AbilityDraft"] = "map_gauntlet",
        ["/Game/Maps/Duel/Duel_1/Skirmish_A"] = "map_skirmish_a",
        ["/Game/Maps/Duel/Duel_2/Skirmish_B"] = "map_skirmish_b",
        ["/Game/Maps/Duel/Duel_3/Skirmish_C"] = "map_skirmish_c",
        ["/Game/Maps/Duel/Duel_Platform/Skirmish_D"] = "map_skirmish_d",
        ["/Game/Maps/Duel/Duel_Heady/Skirmish_E"] = "map_skirmish_e",
        ["/Game/Maps/NPEV2/NPEV2"] = "map_basic_training",
        ["/Game/Maps/Poveglia/Range"] = "map_the_range",
        ["/Game/Maps/PovegliaV2/RangeV2"] = "map_the_range"
    };

    public event Action<DiscordPresenceUpdate>? StatusChanged;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        DiscordRpcClient? client = null;
        string? lastPresenceKey = null;
        string? lastPhase = null;
        DateTimeOffset phaseStartedAt = DateTimeOffset.UtcNow;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (client is null)
                    {
                        DebugConsole.WriteLine("[DISCORD RPC] Trying to initialize Discord IPC connection.");
                        client = CreateClient();
                        var initialized = client.Initialize();
                        DebugConsole.WriteLine($"[DISCORD RPC] Initialize returned {initialized}; IsInitialized={client.IsInitialized}.");
                        if (!initialized)
                        {
                            client.Dispose();
                            client = null;
                            Publish(Loc.Get("Discord_NotFound"), Loc.Get("Discord_OpenDesktop"), false);
                        }
                        else
                        {
                            Publish(Loc.Get("Discord_Connected"), Loc.Get("Discord_WaitingState"), true);
                        }
                    }

                    if (client is not null)
                    {
                        var game = await riot.GetGameStateForDiscordAsync(cancellationToken);
                        if (game is null)
                        {
                            if (lastPresenceKey is not null)
                            {
                                if (client.IsInitialized) client.ClearPresence();
                                lastPresenceKey = null;
                                lastPhase = null;
                            }
                            Publish(Loc.Get("Discord_ConnectedShort"), Loc.Get("Discord_WaitingSession"), true);
                        }
                        else
                        {
                            if (!string.Equals(game.SessionLoopState, lastPhase, StringComparison.OrdinalIgnoreCase))
                            {
                                lastPhase = game.SessionLoopState;
                                phaseStartedAt = DateTimeOffset.UtcNow;
                            }

                            var (presence, key) = await CreatePresenceAsync(game, phaseStartedAt, cancellationToken);
                            if (!string.Equals(key, lastPresenceKey, StringComparison.Ordinal))
                            {
                                client.SetPresence(presence);
                                lastPresenceKey = key;
                                DebugConsole.WriteLine($"[DISCORD RPC] Presence queued: {presence.Details}; state={presence.State ?? "(empty)"}.");
                            }
                            Publish(Loc.Get("Discord_Active"), presence.Details ?? "VALORANT", true);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DebugConsole.WriteLine($"[DISCORD RPC] Exception: {ex.GetType().Name}: {ex.Message}");
                    client?.Dispose();
                    client = null;
                    lastPresenceKey = null;
                    lastPhase = null;
                    Publish(Loc.Get("Discord_Error"), ex.Message, false);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(client is null ? 6 : 8), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            if (client is not null)
            {
                try
                {
                    if (client.IsInitialized) client.ClearPresence();
                }
                catch { }
                client.Dispose();
            }
            Publish(Loc.Get("Discord_Closed"), Loc.Get("Discord_Disabled"), false);
        }
    }

    private DiscordRpcClient CreateClient()
    {
        ILogger logger = DebugConsole.IsEnabled
            ? new ConsoleLogger(LogLevel.Info, true)
            : new NullLogger();
        var client = new DiscordRpcClient(ClientId, logger: logger);
        client.OnReady += (_, _) =>
        {
            DebugConsole.WriteLine("[DISCORD RPC] Discord sent READY.");
            Publish(Loc.Get("Discord_Connected"), Loc.Get("Discord_Ready"), true);
        };
        client.OnClose += (_, _) =>
        {
            DebugConsole.WriteLine("[DISCORD RPC] Discord closed the RPC connection.");
            Publish(Loc.Get("Discord_Reconnecting"), Loc.Get("Discord_Disconnected"), false);
        };
        client.OnConnectionFailed += (_, _) => DebugConsole.WriteLine("[DISCORD RPC] Connection attempt failed.");
        client.OnError += (_, error) =>
        {
            DebugConsole.WriteLine($"[DISCORD RPC] Discord error {error.Code}: {error.Message}");
            Publish(Loc.Get("Discord_Error"), $"{error.Code}: {error.Message}", false);
        };
        return client;
    }

    private async Task<(RichPresence Presence, string Key)> CreatePresenceAsync(
        ValorantGameState game, DateTimeOffset phaseStartedAt, CancellationToken cancellationToken)
    {
        var mode = FormatMode(game.QueueId);
        var lobbyText = Loc.Get("Discord_PhaseLobby");
        var inGameText = Loc.Get("Discord_PhaseInGame");
        var details = game.SessionLoopState.ToUpperInvariant() switch
        {
            "STARTING_GAME" => Loc.Get("Discord_PhaseStarting"),
            "MENUS" => string.IsNullOrWhiteSpace(mode) ? lobbyText : $"{lobbyText} • {mode}",
            "PREGAME" => Loc.Get("Discord_PhaseAgentSelect"),
            "INGAME" when game.AllyScore is >= 0 && game.EnemyScore is >= 0 =>
                $"{inGameText} • {game.AllyScore} - {game.EnemyScore}",
            "INGAME" => inGameText,
            _ => Loc.Get("Discord_PhasePlaying")
        };

        string? mapImage = null;
        string? mapName = null;
        if (!string.IsNullOrWhiteSpace(game.MapId))
        {
            try
            {
                var maps = await GetMapsAsync(Loc.Instance.ValorantApiLanguage, cancellationToken);
                if (maps.TryGetValue(game.MapId, out var map))
                {
                    mapImage = map.ImageUrl;
                    mapName = map.Name;
                }
            }
            catch { /* Map artwork is optional; presence text still works when the catalog is unavailable. */ }
        }

        string? agentImage = null;
        string? agentName = null;
        if (game.SessionLoopState.Equals("INGAME", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(game.AgentId))
        {
            var agent = getAgents().FirstOrDefault(item =>
                string.Equals(item.Id, game.AgentId, StringComparison.OrdinalIgnoreCase));
            if (agent is not null)
            {
                agentImage = agent.IconUrl;
                agentName = agent.Name;
            }
        }

        var presence = new RichPresence
        {
            Type = ActivityType.Playing,
            Details = details,
            State = string.IsNullOrWhiteSpace(mode) ? null : mode,
            Timestamps = new Timestamps { Start = phaseStartedAt.UtcDateTime },
            Assets = mapImage is null && agentImage is null
                ? null
                : new Assets
                {
                    LargeImageKey = mapImage,
                    LargeImageText = mapName,
                    SmallImageKey = agentImage,
                    SmallImageText = agentName
                }
        };

        // Keep the phase start out of the key: the RPC library suppresses identical updates itself.
        var key = JsonSerializer.Serialize(new
        {
            lang = Loc.Instance.Code,
            details,
            mode,
            mapImage,
            mapName,
            agentImage,
            agentName,
            phase = game.SessionLoopState
        });
        return (presence, key);
    }

    private static string FormatMode(string? queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return "";
        return queueId.Trim().ToLowerInvariant() switch
        {
            "competitive" => Loc.Get("Mode_Competitive"),
            "unrated" => Loc.Get("Mode_Unrated"),
            "swiftplay" => Loc.Get("Mode_Swiftplay"),
            "hurm" => Loc.Get("Mode_TeamDeathmatch"),
            "deathmatch" => Loc.Get("Mode_Deathmatch"),
            "ggteam" or "escalation" => Loc.Get("Mode_Escalation"),
            "onefa" or "replication" => Loc.Get("Mode_Replication"),
            "spikerush" => Loc.Get("Mode_SpikeRush"),
            "customgame" or "custom" => Loc.Get("Mode_Custom"),
            "abilitydraftarena" => Loc.Get("Mode_AbilityDraft"),
            "skirmish2v2" => Loc.Get("Mode_Skirmish"),
            "replaynewplayerexperience" => Loc.Get("Mode_BasicTraining"),
            _ => queueId
        };
    }

    private static async Task<Dictionary<string, ValorantMapInfo>> GetMapsAsync(string apiLocale, CancellationToken cancellationToken)
    {
        if (MapsByLocale.TryGetValue(apiLocale, out var cached)) return cached;
        using var response = await Http.GetAsync($"https://valorant-api.com/v1/maps?language={apiLocale}", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var maps = new Dictionary<string, ValorantMapInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
        {
            var name = ReadString(item, "displayName");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var url = ReadString(item, "mapUrl");
            var uuid = ReadString(item, "uuid");
            var imageKey = !string.IsNullOrWhiteSpace(url) && DiscordMapAssetKeys.TryGetValue(url, out var assetKey)
                ? assetKey
                : ReadString(item, "listViewIconTall") ?? ReadString(item, "splash") ?? ReadString(item, "displayIcon");
            var map = new ValorantMapInfo(name, imageKey);
            if (!string.IsNullOrWhiteSpace(url)) maps[url] = map;
            if (!string.IsNullOrWhiteSpace(uuid)) maps[uuid] = map;
        }
        MapsByLocale[apiLocale] = maps;
        return maps;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private void Publish(string status, string preview, bool connected) =>
        StatusChanged?.Invoke(new DiscordPresenceUpdate(status, preview, connected));
}
