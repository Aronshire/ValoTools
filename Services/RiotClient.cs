using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ValoTools.Services;

public sealed record RiotContext(string PlayerId, string AccessToken, string EntitlementToken,
    string Version, RegionRoute Route);

public sealed record PregameState(string Phase, string? PlayerSelectionState, string? CharacterId = null);

public enum CharmOverrideMode
{
    KeepExisting,
    Set,
    Clear
}

public sealed record PersonalizationGunOverride(
    string WeaponId,
    string SkinId,
    string SkinLevelId,
    string ChromaId,
    CharmOverrideMode CharmMode = CharmOverrideMode.KeepExisting,
    string? CharmInstanceId = null,
    string? CharmId = null,
    string? CharmLevelId = null);

public sealed record PersonalizationGunEntry(
    string WeaponId,
    string SkinId,
    string SkinLevelId,
    string ChromaId,
    string? CharmInstanceId,
    string? CharmId,
    string? CharmLevelId,
    string AttachmentsRawJson,
    string RawGunJson = "{}");

public sealed record RiotPersonalizationSnapshot(
    IReadOnlyList<PersonalizationGunEntry> Guns,
    string? ActiveExpressionsRawJson,
    string? SpraysRawJson,
    string? IdentityRawJson,
    bool Incognito,
    string RawRootJson = "{}",
    string ApiVersion = "v3");

public sealed record OwnedBuddyInstance(string ItemId, string InstanceId);

public sealed record OwnedCosmeticsSnapshot(
    HashSet<string> SkinLevelIds,
    HashSet<string> ChromaIds,
    IReadOnlyList<OwnedBuddyInstance> BuddyInstances);

public sealed record ValorantPresence(string? GameName, string? GameTag)
{
    public string? DisplayName => string.IsNullOrWhiteSpace(GameName) ? null :
        string.IsNullOrWhiteSpace(GameTag) ? GameName : $"{GameName}#{GameTag}";
}

public sealed record ValorantGameState(string SessionLoopState, string? QueueId, string? MapId,
    string? AgentId, int? AllyScore, int? EnemyScore);

public sealed record RiotChatParticipant(string PlayerId, string GameName, string GameTag, string Name);

public sealed record RiotChatConversation(string Id, string Type, bool DirectMessages, bool HistoryAvailable,
    int UnreadCount, IReadOnlyList<RiotChatParticipant> Participants, string DisplayName, string Subtitle, string Initials)
{
    public bool IsSelected { get; set; }
}

public sealed record RiotChatOverview(string CurrentPlayerId, IReadOnlyList<RiotChatConversation> Conversations);

public sealed record RiotChatMessage(string ConversationId, string SenderDisplayName, string Body,
    DateTimeOffset? SentAt, bool IsOutgoing)
{
    public string TimeLabel => SentAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "";
}

public sealed class RiotClient : IDisposable
{
    private const string AgentItemTypeId = "01bb38e1-da47-4e6a-9b3d-945fe4655707";
    private const string SkinLevelItemTypeId = "e7c63390-eda7-46e0-bb7a-a6abdacd2433";
    private const string SkinChromaItemTypeId = "3ad1b2b2-acdb-4524-852f-954a76ddae0a";
    private const string BuddyItemTypeId = "dd3bf334-87f3-40bd-b043-682a57a8dc3a";
    private static readonly HashSet<string> DefaultAgentIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "9f0d8ba9-4140-b941-57d3-a7ad57c6b417", // Brimstone
        "569fdd95-4d10-43ab-ca70-79becc718b46", // Sage
        "320b2a48-4d9b-a075-30f1-1f93a9b638fa", // Sova
        "eb93336a-449b-9c1b-0a54-a891f7921d69", // Phoenix
        "add6443a-41bd-e414-f6ad-e58d267f4e95"  // Jett
    };
    private static readonly string Platform = Convert.ToBase64String(Encoding.UTF8.GetBytes(
        "{\"platformType\":\"PC\",\"platformOS\":\"Windows\",\"platformOSVersion\":\"10.0.19042.1.256.64bit\",\"platformChipset\":\"Unknown\"}"));
    private readonly HttpClient _local;
    private readonly HttpClient _remote = new() { Timeout = TimeSpan.FromSeconds(15) };

    public RiotClient()
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (request, _, _, _) =>
                request.RequestUri?.Host == "127.0.0.1"
        };
        _local = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<ValorantPresence?> GetValorantPresenceAsync(CancellationToken cancellationToken)
    {
        var lockfile = ReadLockfile();
        if (lockfile is null) return null;

        using var sessions = await LocalGetAsync(lockfile.Value, "product-session/v1/external-sessions", cancellationToken);
        var hasValorantSession = sessions.RootElement.EnumerateObject().Any(p =>
            p.Value.TryGetProperty("productId", out var id) && id.GetString() == "valorant");
        if (!hasValorantSession) return null;

        try
        {
            using var chat = await LocalGetAsync(lockfile.Value, "chat/v1/session", cancellationToken);
            var root = chat.RootElement;
            var name = root.TryGetProperty("game_name", out var gameName) ? gameName.GetString() : null;
            var tag = root.TryGetProperty("game_tag", out var gameTag) ? gameTag.GetString() : null;
            return new ValorantPresence(name, tag);
        }
        catch (HttpRequestException) { return new ValorantPresence(null, null); }
        catch (JsonException) { return new ValorantPresence(null, null); }
    }

    public async Task<RiotContext?> GetContextAsync(CancellationToken cancellationToken)
    {
        var lockfile = ReadLockfile();
        if (lockfile is null) return null;
        using var sessions = await LocalGetAsync(lockfile.Value, "product-session/v1/external-sessions", cancellationToken);
        var session = sessions.RootElement.EnumerateObject()
            .Select(p => p.Value)
            .FirstOrDefault(v => v.TryGetProperty("productId", out var id) && id.GetString() == "valorant");
        if (session.ValueKind == JsonValueKind.Undefined) return null;
        var version = session.GetProperty("version").GetString();
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidOperationException(Loc.Get("Riot_ErrVersion"));

        var arguments = session.GetProperty("launchConfiguration").GetProperty("arguments")
            .EnumerateArray().Select(a => a.GetString() ?? "").ToArray();
        var isPbe = session.TryGetProperty("patchlineId", out var patchline) && patchline.GetString() == "pbe";
        var route = RegionResolver.FromSessionArguments(arguments, isPbe);
        if (route is null)
        {
            try
            {
                using var locale = await LocalGetAsync(lockfile.Value, "riotclient/region-locale", cancellationToken);
                if (locale.RootElement.TryGetProperty("region", out var region))
                    route = RegionResolver.FromRegion(region.GetString(), isPbe);
            }
            catch (HttpRequestException) { }
        }
        route ??= RegionResolver.FromLog(ReadRecentShooterLog());
        if (route is null) throw new InvalidOperationException(Loc.Get("Riot_ErrRegion"));

        using var token = await LocalGetAsync(lockfile.Value, "entitlements/v1/token", cancellationToken);
        var root = token.RootElement;
        return new RiotContext(
            root.GetProperty("subject").GetString() ?? throw new InvalidOperationException(Loc.Get("Riot_ErrPlayerId")),
            root.GetProperty("accessToken").GetString() ?? throw new InvalidOperationException(Loc.Get("Riot_ErrAccessToken")),
            root.GetProperty("token").GetString() ?? throw new InvalidOperationException(Loc.Get("Riot_ErrEntitlement")),
            version, route);
    }

    public async Task<RiotChatOverview> GetChatConversationsAsync(CancellationToken cancellationToken)
    {
        var lockfile = ReadLockfile();
        if (lockfile is null) throw new InvalidOperationException(Loc.Get("Riot_ErrClientClosed"));

        using var conversationResponse = await LocalGetAsync(lockfile.Value, "chat/v6/conversations", cancellationToken);
        if (!conversationResponse.RootElement.TryGetProperty("conversations", out var conversationList) ||
            conversationList.ValueKind != JsonValueKind.Array)
            throw new JsonException(Loc.Get("Riot_ErrChatListJson"));

        var participantsTask = LocalGetAsync(lockfile.Value, "chat/v5/participants", cancellationToken);
        var sessionTask = LocalGetAsync(lockfile.Value, "chat/v1/session", cancellationToken);
        await Task.WhenAll(participantsTask, sessionTask);
        using var participantsResponse = await participantsTask;
        using var sessionResponse = await sessionTask;

        var currentPlayerId = ReadString(sessionResponse.RootElement, "puuid") ?? "";
        var participantsByConversation = new Dictionary<string, List<RiotChatParticipant>>(StringComparer.OrdinalIgnoreCase);
        if (participantsResponse.RootElement.TryGetProperty("participants", out var participantList) &&
            participantList.ValueKind == JsonValueKind.Array)
        {
            foreach (var participant in participantList.EnumerateArray())
            {
                var conversationId = ReadString(participant, "cid");
                if (string.IsNullOrWhiteSpace(conversationId)) continue;
                if (!participantsByConversation.TryGetValue(conversationId, out var conversationParticipants))
                {
                    conversationParticipants = [];
                    participantsByConversation[conversationId] = conversationParticipants;
                }

                conversationParticipants.Add(new RiotChatParticipant(
                    ReadString(participant, "puuid") ?? "",
                    ReadString(participant, "game_name") ?? "",
                    ReadString(participant, "game_tag") ?? "",
                    ReadString(participant, "name") ?? ReadString(participant, "pid") ?? ""));
            }
        }

        var conversations = new List<RiotChatConversation>();
        foreach (var item in conversationList.EnumerateArray())
        {
            var id = ReadString(item, "cid");
            if (string.IsNullOrWhiteSpace(id)) continue;

            var type = ReadString(item, "type") ?? "chat";
            var participants = participantsByConversation.GetValueOrDefault(id) ?? [];
            var otherParticipants = participants.Where(participant =>
                string.IsNullOrWhiteSpace(currentPlayerId) ||
                !string.Equals(participant.PlayerId, currentPlayerId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (otherParticipants.Length == 0) otherParticipants = participants.ToArray();
            var names = otherParticipants.Select(GetChatParticipantDisplayName)
                .Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
            var unreadCount = ReadInt(item, "unread_count") ?? 0;
            var isGroup = type.Equals("groupchat", StringComparison.OrdinalIgnoreCase);
            var displayName = isGroup
                ? names.Length switch
                {
                    0 => Loc.Get("Chat_GroupDefault"),
                    1 => names[0],
                    2 => $"{names[0]}, {names[1]}",
                    _ => $"{names[0]}, {names[1]} +{names.Length - 2}"
                }
                : names.FirstOrDefault() ?? Loc.Get("Chat_Unnamed");
            var subtitle = isGroup
                ? Loc.Format("Chat_GroupSubtitle", otherParticipants.Length)
                : Loc.Get("Chat_DirectSubtitle");
            var initials = displayName.Trim().Length == 0 ? "•" : displayName.Trim()[..1].ToUpperInvariant();

            conversations.Add(new RiotChatConversation(id, type,
                ReadBool(item, "direct_messages"), ReadBool(item, "message_history"), unreadCount,
                participants, displayName, subtitle, initials));
        }

        return new RiotChatOverview(currentPlayerId, conversations
            .OrderByDescending(conversation => conversation.UnreadCount)
            .ThenBy(conversation => conversation.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray());
    }

    public async Task<IReadOnlyList<RiotChatMessage>> GetChatHistoryAsync(
        string conversationId, string currentPlayerId, CancellationToken cancellationToken)
    {
        var lockfile = ReadLockfile();
        if (lockfile is null) throw new InvalidOperationException(Loc.Get("Riot_ErrClientClosed"));

        var endpoint = $"chat/v6/messages?cid={Uri.EscapeDataString(conversationId)}";
        using var response = await LocalGetAsync(lockfile.Value, endpoint, cancellationToken);
        if (!response.RootElement.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            throw new JsonException(Loc.Get("Riot_ErrChatHistoryJson"));

        var result = new List<(int Index, RiotChatMessage Message)>();
        var index = 0;
        foreach (var item in messages.EnumerateArray())
        {
            var playerId = ReadString(item, "puuid") ?? "";
            var gameName = ReadString(item, "game_name") ?? "";
            var gameTag = ReadString(item, "game_tag") ?? "";
            var sender = !string.IsNullOrWhiteSpace(currentPlayerId) &&
                         string.Equals(playerId, currentPlayerId, StringComparison.OrdinalIgnoreCase)
                ? Loc.Get("Chat_You")
                : !string.IsNullOrWhiteSpace(gameName)
                    ? string.IsNullOrWhiteSpace(gameTag) ? gameName : $"{gameName}#{gameTag}"
                    : ReadString(item, "name") ?? Loc.Get("Chat_UnknownPlayer");

            result.Add((index++, new RiotChatMessage(
                ReadString(item, "cid") ?? conversationId,
                sender,
                ReadString(item, "body") ?? "",
                ReadChatTimestamp(item),
                !string.IsNullOrWhiteSpace(currentPlayerId) &&
                string.Equals(playerId, currentPlayerId, StringComparison.OrdinalIgnoreCase))));
        }

        return result.OrderBy(entry => entry.Message.SentAt ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Message)
            .ToArray();
    }

    public async Task<string?> GetPregameMatchIdAsync(RiotContext context, CancellationToken cancellationToken)
    {
        using var result = await RemoteAsync(context, HttpMethod.Get,
            $"pregame/v1/players/{Uri.EscapeDataString(context.PlayerId)}", cancellationToken, allowNotFound: true);
        return result?.RootElement.GetProperty("MatchID").GetString();
    }

    public async Task<string?> GetCurrentGameMatchIdAsync(RiotContext context, CancellationToken cancellationToken)
    {
        using var current = await RemoteAsync(context, HttpMethod.Get,
            $"core-game/v1/players/{Uri.EscapeDataString(context.PlayerId)}", cancellationToken, allowNotFound: true);
        return current?.RootElement.TryGetProperty("MatchID", out var id) == true ? id.GetString() : null;
    }

    public async Task<ValorantGameState?> GetGameStateForDiscordAsync(CancellationToken cancellationToken)
    {
        var lockfile = ReadLockfile();
        if (lockfile is null)
        {
            DebugConsole.WriteLine("[DISCORD STATE] No Riot lockfile found.");
            return null;
        }
        var context = await GetContextAsync(cancellationToken);
        if (context is null)
        {
            DebugConsole.WriteLine("[DISCORD STATE] Riot session context is not ready.");
            return null;
        }

        using var presences = await LocalGetAsync(lockfile.Value, "chat/v4/presences", cancellationToken);
        if (!presences.RootElement.TryGetProperty("presences", out var list))
        {
            DebugConsole.WriteLine("[DISCORD STATE] Presence response has no 'presences' field.");
            return null;
        }
        if (list.ValueKind != JsonValueKind.Array)
        {
            DebugConsole.WriteLine($"[DISCORD STATE] Presence list has unexpected JSON type: {list.ValueKind}.");
            return null;
        }

        JsonElement playerPresence = default;
        var presenceCount = list.GetArrayLength();
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.TryGetProperty("puuid", out var puuid) &&
                string.Equals(puuid.GetString(), context.PlayerId, StringComparison.OrdinalIgnoreCase))
            {
                playerPresence = entry;
                break;
            }
        }
        if (playerPresence.ValueKind != JsonValueKind.Object)
        {
            DebugConsole.WriteLine($"[DISCORD STATE] No self-presence matched in {presenceCount} entries.");
            return null;
        }
        if (!playerPresence.TryGetProperty("private", out var privateValue) ||
            privateValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(privateValue.GetString()))
        {
            DebugConsole.WriteLine("[DISCORD STATE] Self-presence has no private game-state payload.");
            return null;
        }

        using var privateData = JsonDocument.Parse(Convert.FromBase64String(privateValue.GetString()!));
        var details = privateData.RootElement;
        // Riot has moved match fields into nested matchPresenceData / partyPresenceData
        // objects in newer presence payloads. Keep the flat lookup for older clients,
        // then search nested objects so the game phase still resolves across versions.
        var state = ReadString(details, "sessionLoopState") ?? ReadNestedString(details, "sessionLoopState");
        if (string.IsNullOrWhiteSpace(state))
        {
            var propertyNames = details.ValueKind == JsonValueKind.Object
                ? string.Join(",", details.EnumerateObject().Select(property => property.Name))
                : details.ValueKind.ToString();
            DebugConsole.WriteLine($"[DISCORD STATE] Private payload has no sessionLoopState; fields={propertyNames}.");
            return null;
        }
        var queueId = ReadString(details, "queueId") ?? ReadNestedString(details, "queueId");
        var allyScore = ReadScore(details, "partyOwnerMatchScoreAllyTeam", "matchScoreAllyTeam", "scoreAllyTeam");
        var enemyScore = ReadScore(details, "partyOwnerMatchScoreEnemyTeam", "matchScoreEnemyTeam", "scoreEnemyTeam");
        DebugConsole.WriteLine($"[DISCORD STATE] Detected phase {state}; queue={(string.IsNullOrWhiteSpace(queueId) ? "empty" : "present")}; score={(allyScore is >= 0 && enemyScore is >= 0 ? $"{allyScore}-{enemyScore}" : "none")}.");
        string? mapId = null;
        string? agentId = null;

        if (state.Equals("PREGAME", StringComparison.OrdinalIgnoreCase))
        {
            var matchId = await GetPregameMatchIdAsync(context, cancellationToken);
            if (!string.IsNullOrWhiteSpace(matchId))
            {
                using var match = await RemoteAsync(context, HttpMethod.Get,
                    $"pregame/v1/matches/{Uri.EscapeDataString(matchId)}", cancellationToken, allowNotFound: true);
                if (match is not null)
                {
                    mapId = ReadString(match.RootElement, "MapID");
                    if (string.IsNullOrWhiteSpace(queueId)) queueId = ReadString(match.RootElement, "ProvisioningFlow");
                    if (match.RootElement.TryGetProperty("AllyTeam", out var allyTeam) &&
                        allyTeam.TryGetProperty("Players", out var players) && players.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var player in players.EnumerateArray())
                            if (string.Equals(ReadString(player, "Subject"), context.PlayerId, StringComparison.OrdinalIgnoreCase))
                            {
                                agentId = ReadString(player, "CharacterID");
                                break;
                            }
                    }
                }
            }
        }
        else if (state.Equals("INGAME", StringComparison.OrdinalIgnoreCase))
        {
            var matchId = await GetCurrentGameMatchIdAsync(context, cancellationToken);
            if (!string.IsNullOrWhiteSpace(matchId))
            {
                using var match = await RemoteAsync(context, HttpMethod.Get,
                    $"core-game/v1/matches/{Uri.EscapeDataString(matchId)}", cancellationToken, allowNotFound: true);
                if (match is not null)
                {
                    mapId = ReadString(match.RootElement, "MapID");
                    if (string.IsNullOrWhiteSpace(queueId)) queueId = ReadString(match.RootElement, "ProvisioningFlow");
                    if (match.RootElement.TryGetProperty("Players", out var players) && players.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var player in players.EnumerateArray())
                            if (string.Equals(ReadString(player, "Subject"), context.PlayerId, StringComparison.OrdinalIgnoreCase))
                            {
                                agentId = ReadString(player, "CharacterID");
                                break;
                            }
                    }
                }
            }
        }

        return new ValorantGameState(state, queueId, mapId, agentId, allyScore, enemyScore);
    }

    public async Task<Dictionary<string, (string GameName, string TagLine)>> GetPlayerNamesAsync(
        RiotContext context, IReadOnlyCollection<string> playerIds, CancellationToken cancellationToken)
    {
        var url = $"https://pd.{context.Route.Shard}.a.pvp.net/name-service/v2/players";
        using var request = new HttpRequestMessage(HttpMethod.Put, url);
        AddRemoteHeaders(request, context);
        request.Content = new StringContent(JsonSerializer.Serialize(playerIds), Encoding.UTF8, "application/json");
        DebugConsole.WriteLine($"[HTTP] PUT {url} ({playerIds.Count} player IDs)");
        using var response = await _remote.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode}; name response body hidden");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Name service HTTP {(int)response.StatusCode}", null, response.StatusCode);

        using var json = JsonDocument.Parse(body);
        var names = new Dictionary<string, (string GameName, string TagLine)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in json.RootElement.EnumerateArray())
        {
            var subject = item.TryGetProperty("Subject", out var subjectValue) ? subjectValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(subject)) continue;
            names[subject] = (
                item.TryGetProperty("GameName", out var gameName) ? gameName.GetString() ?? "" : "",
                item.TryGetProperty("TagLine", out var tagLine) ? tagLine.GetString() ?? "" : "");
        }
        return names;
    }

    public async Task<List<LivePlayerLoadout>?> GetLivePlayerLoadoutsAsync(RiotContext context, string matchId, CancellationToken cancellationToken)
    {
        using var match = await RemoteAsync(context, HttpMethod.Get,
            $"core-game/v1/matches/{Uri.EscapeDataString(matchId)}", cancellationToken, allowNotFound: true);
        using var loadouts = await RemoteAsync(context, HttpMethod.Get,
            $"core-game/v1/matches/{Uri.EscapeDataString(matchId)}/loadouts", cancellationToken, allowNotFound: true);
        if (match is null || loadouts is null) return null;

        var playerInfo = new Dictionary<string, (string Team, string Agent)>(StringComparer.OrdinalIgnoreCase);
        foreach (var player in match.RootElement.GetProperty("Players").EnumerateArray())
        {
            var subject = player.GetProperty("Subject").GetString();
            if (string.IsNullOrWhiteSpace(subject)) continue;
            playerInfo[subject] = (
                player.TryGetProperty("TeamID", out var team) ? team.GetString() ?? "Team" : "Team",
                player.TryGetProperty("CharacterID", out var agent) ? agent.GetString() ?? "" : "");
        }

        var result = new List<LivePlayerLoadout>();
        foreach (var entry in loadouts.RootElement.GetProperty("Loadouts").EnumerateArray())
        {
            var loadout = entry.GetProperty("Loadout");
            var subject = loadout.GetProperty("Subject").GetString();
            if (string.IsNullOrWhiteSpace(subject)) continue;
            var (team, agent) = playerInfo.GetValueOrDefault(subject, ("Team", ""));
            var weapons = new List<LiveWeaponItem>();
            if (loadout.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in items.EnumerateObject())
                {
                    var weaponId = item.Value.TryGetProperty("ID", out var idValue) ? idValue.GetString() : item.Name;
                    if (string.IsNullOrWhiteSpace(weaponId)) continue;
                    string? skinId = null;
                    string? skinLevelId = null;
                    string? baseSkinId = null;
                    string? buddyLevelId = null;
                    string? buddyId = null;
                    if (item.Value.TryGetProperty("Sockets", out var sockets))
                    {
                        skinId = GetSocketItemId(sockets, "3ad1b2b2-acdb-4524-852f-954a76ddae0a");
                        skinLevelId = GetSocketItemId(sockets, "e7c63390-eda7-46e0-bb7a-a6abdacd2433");
                        baseSkinId = GetSocketItemId(sockets, "bcef87d6-209b-46c6-8b19-fbe40bd95abc");
                        buddyLevelId = GetSocketItemId(sockets, "77258665-71d1-4623-bc72-44db9bd5b3b3");
                        buddyId = GetSocketItemId(sockets, "dd3bf334-87f3-40bd-b043-682a57a8dc3a");
                    }
                    weapons.Add(new LiveWeaponItem(
                        weaponId,
                        skinId ?? skinLevelId ?? baseSkinId,
                        buddyId ?? buddyLevelId,
                        skinLevelId ?? baseSkinId,
                        buddyLevelId));
                }
            }
            result.Add(new LivePlayerLoadout(subject, team, agent, weapons));
        }
        return result;
    }

    private static string? GetSocketItemId(JsonElement sockets, string socketId) =>
        sockets.TryGetProperty(socketId, out var socket) && socket.TryGetProperty("Item", out var item) &&
        item.TryGetProperty("ID", out var id) ? id.GetString() : null;

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static string GetChatParticipantDisplayName(RiotChatParticipant participant) =>
        !string.IsNullOrWhiteSpace(participant.GameName)
            ? string.IsNullOrWhiteSpace(participant.GameTag)
                ? participant.GameName
                : $"{participant.GameName}#{participant.GameTag}"
            : participant.Name;

    private static DateTimeOffset? ReadChatTimestamp(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("time", out var value)) return null;
        string? raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(raw)) return null;

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMilliseconds))
        {
            try { return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? ReadNestedString(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in element.EnumerateObject())
            {
                if (string.Equals(child.Name, property, StringComparison.OrdinalIgnoreCase) &&
                    child.Value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(child.Value.GetString()))
                    return child.Value.GetString();

                var nested = ReadNestedString(child.Value, property);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                var nested = ReadNestedString(child, property);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }

        return null;
    }

    private static int? ReadInt(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        return TryParseInt(value);
    }

    private static int? ReadScore(JsonElement element, params string[] propertyNames)
    {
        foreach (var property in propertyNames)
        {
            var value = ReadInt(element, property) ?? ReadNestedInt(element, property);
            if (value is not null) return value;
        }
        return null;
    }

    private static int? ReadNestedInt(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in element.EnumerateObject())
            {
                if (string.Equals(child.Name, property, StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = TryParseInt(child.Value);
                    if (parsed is not null) return parsed;
                }

                var nested = ReadNestedInt(child.Value, property);
                if (nested is not null) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                var nested = ReadNestedInt(child, property);
                if (nested is not null) return nested;
            }
        }

        return null;
    }

    private static int? TryParseInt(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
               int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    public async Task<HashSet<string>> GetOwnedAgentIdsAsync(RiotContext context, CancellationToken cancellationToken)
    {
        var url = $"https://pd.{context.Route.Shard}.a.pvp.net/store/v1/entitlements/" +
                  $"{Uri.EscapeDataString(context.PlayerId)}/{AgentItemTypeId}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddRemoteHeaders(request, context);
        DebugConsole.WriteLine($"[HTTP] GET {url.Replace(Uri.EscapeDataString(context.PlayerId), "{puuid}", StringComparison.OrdinalIgnoreCase)}");
        using var response = await _remote.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode} ({responseBody.Length} chars)");
        DebugConsole.WriteLine($"[HTTP BODY] {LimitForConsole(responseBody)}");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Owned agents API HTTP {(int)response.StatusCode} {response.StatusCode}",
                null, response.StatusCode);
        using var json = JsonDocument.Parse(responseBody);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entitlementLists = new List<JsonElement>();
        if (json.RootElement.TryGetProperty("Entitlements", out var directEntitlements) &&
            directEntitlements.ValueKind == JsonValueKind.Array)
            entitlementLists.Add(directEntitlements);
        else if (json.RootElement.TryGetProperty("EntitlementsByTypes", out var groups) &&
                 groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
                if (group.TryGetProperty("ItemTypeID", out var itemTypeId) &&
                    itemTypeId.ValueKind == JsonValueKind.String &&
                    string.Equals(itemTypeId.GetString(), AgentItemTypeId, StringComparison.OrdinalIgnoreCase) &&
                    group.TryGetProperty("Entitlements", out var nestedEntitlements) &&
                    nestedEntitlements.ValueKind == JsonValueKind.Array)
                    entitlementLists.Add(nestedEntitlements);
        }
        else
        {
            var fields = json.RootElement.ValueKind == JsonValueKind.Object
                ? string.Join(", ", json.RootElement.EnumerateObject().Select(property => property.Name))
                : json.RootElement.ValueKind.ToString();
            throw new JsonException($"Ajan sahipliği yanıtı beklenen biçimde değil ({fields}).");
        }

        if (entitlementLists.Count == 0)
            throw new JsonException("Ajan sahipliği yanıtında Agents ItemTypeID grubu bulunamadı.");

        foreach (var entitlements in entitlementLists)
            foreach (var entitlement in entitlements.EnumerateArray())
                if (entitlement.TryGetProperty("ItemID", out var itemId) &&
                    itemId.ValueKind == JsonValueKind.String && itemId.GetString() is { Length: > 0 } id)
                    ids.Add(id);
        ids.UnionWith(DefaultAgentIds);
        return ids;
    }

    public async Task<OwnedCosmeticsSnapshot> GetOwnedCosmeticsAsync(RiotContext context, CancellationToken cancellationToken)
    {
        var levelItems = await FetchEntitlementItemsAsync(context, SkinLevelItemTypeId, cancellationToken);
        var chromaItems = await FetchEntitlementItemsAsync(context, SkinChromaItemTypeId, cancellationToken);
        var buddyItems = await FetchEntitlementItemsAsync(context, BuddyItemTypeId, cancellationToken);

        var levelIds = new HashSet<string>(
            levelItems.Select(item => item.ItemId),
            StringComparer.OrdinalIgnoreCase);
        var chromaIds = new HashSet<string>(
            chromaItems.Select(item => item.ItemId),
            StringComparer.OrdinalIgnoreCase);
        var buddies = buddyItems
            .Where(item => !string.IsNullOrWhiteSpace(item.InstanceId))
            .Select(item => new OwnedBuddyInstance(item.ItemId, item.InstanceId!))
            .ToList();

        return new OwnedCosmeticsSnapshot(levelIds, chromaIds, buddies);
    }

    private async Task<List<(string ItemId, string? InstanceId)>> FetchEntitlementItemsAsync(
        RiotContext context, string targetItemTypeId, CancellationToken cancellationToken)
    {
        var escapedPlayer = Uri.EscapeDataString(context.PlayerId);
        var url = $"https://pd.{context.Route.Shard}.a.pvp.net/store/v1/entitlements/{escapedPlayer}/{targetItemTypeId}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddRemoteHeaders(request, context);
        DebugConsole.WriteLine($"[HTTP] GET {url.Replace(escapedPlayer, "{puuid}", StringComparison.OrdinalIgnoreCase)}");
        using var response = await _remote.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode}; entitlements body hidden");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Entitlements API HTTP {(int)response.StatusCode}", null, response.StatusCode);

        using var json = JsonDocument.Parse(body);
        var lists = new List<JsonElement>();
        if (json.RootElement.TryGetProperty("Entitlements", out var direct) && direct.ValueKind == JsonValueKind.Array)
        {
            lists.Add(direct);
        }
        else if (json.RootElement.TryGetProperty("EntitlementsByTypes", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                if (group.TryGetProperty("ItemTypeID", out var typeProp) &&
                    string.Equals(typeProp.GetString(), targetItemTypeId, StringComparison.OrdinalIgnoreCase) &&
                    group.TryGetProperty("Entitlements", out var nested) &&
                    nested.ValueKind == JsonValueKind.Array)
                {
                    lists.Add(nested);
                }
            }
        }

        var items = new List<(string ItemId, string? InstanceId)>();
        foreach (var list in lists)
        {
            foreach (var entry in list.EnumerateArray())
            {
                var itemId = ReadString(entry, "ItemID");
                if (string.IsNullOrWhiteSpace(itemId)) continue;
                items.Add((itemId, ReadString(entry, "InstanceID")));
            }
        }
        return items;
    }

    public async Task<string?> GetLocalSessionLoopStateAsync(string playerId, CancellationToken cancellationToken)
    {
        try
        {
            var lockfile = ReadLockfile();
            if (lockfile is null) return null;
            using var presences = await LocalGetAsync(lockfile.Value, "chat/v4/presences", cancellationToken);
            if (!presences.RootElement.TryGetProperty("presences", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var entry in list.EnumerateArray())
            {
                if (!entry.TryGetProperty("puuid", out var puuid) ||
                    !string.Equals(puuid.GetString(), playerId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!entry.TryGetProperty("private", out var privateValue) ||
                    privateValue.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(privateValue.GetString()))
                    return null;

                using var privateData = JsonDocument.Parse(Convert.FromBase64String(privateValue.GetString()!));
                return ReadString(privateData.RootElement, "sessionLoopState") ??
                       ReadNestedString(privateData.RootElement, "sessionLoopState");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { }

        return null;
    }

    public async Task<RiotPersonalizationSnapshot> GetPlayerPersonalizationAsync(
        RiotContext context, CancellationToken cancellationToken)
    {
        var escapedPlayer = Uri.EscapeDataString(context.PlayerId);
        var apiVersion = "v3";
        var (statusCode, body) = await SendPersonalizationGetAsync(context, escapedPlayer, apiVersion, cancellationToken);
        if (statusCode == HttpStatusCode.NotFound)
        {
            apiVersion = "v2";
            (statusCode, body) = await SendPersonalizationGetAsync(context, escapedPlayer, apiVersion, cancellationToken);
        }

        if ((int)statusCode is < 200 or >= 300)
            throw new HttpRequestException($"Personalization GET HTTP {(int)statusCode}", null, statusCode);

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var guns = new List<PersonalizationGunEntry>();
        if (root.TryGetProperty("Guns", out var gunsArray) && gunsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var gun in gunsArray.EnumerateArray())
            {
                var id = ReadString(gun, "ID");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var attachmentsJson = gun.TryGetProperty("Attachments", out var att) && att.ValueKind == JsonValueKind.Array
                    ? att.GetRawText()
                    : "[]";
                guns.Add(new PersonalizationGunEntry(
                    id,
                    ReadString(gun, "SkinID") ?? "",
                    ReadString(gun, "SkinLevelID") ?? "",
                    ReadString(gun, "ChromaID") ?? "",
                    ReadString(gun, "CharmInstanceID"),
                    ReadString(gun, "CharmID"),
                    ReadString(gun, "CharmLevelID"),
                    attachmentsJson,
                    gun.GetRawText()));
            }
        }

        var activeExpressionsJson = root.TryGetProperty("ActiveExpressions", out var activeExpr) &&
                                    activeExpr.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            ? activeExpr.GetRawText()
            : null;
        var spraysJson = root.TryGetProperty("Sprays", out var sprays) &&
                         sprays.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            ? sprays.GetRawText()
            : null;
        var identityJson = root.TryGetProperty("Identity", out var identity) && identity.ValueKind == JsonValueKind.Object
            ? identity.GetRawText()
            : null;
        var incognito = ReadBool(root, "Incognito");

        return new RiotPersonalizationSnapshot(
            guns, activeExpressionsJson, spraysJson, identityJson, incognito, body, apiVersion);
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendPersonalizationGetAsync(
        RiotContext context, string escapedPlayer, string apiVersion, CancellationToken cancellationToken)
    {
        var url = $"https://pd.{context.Route.Shard}.a.pvp.net/personalization/{apiVersion}/players/{escapedPlayer}/playerloadout";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddRemoteHeaders(request, context);
        DebugConsole.WriteLine($"[HTTP] GET {url.Replace(escapedPlayer, "{puuid}", StringComparison.OrdinalIgnoreCase)}");
        using var response = await _remote.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode}; personalization body hidden");
        return (response.StatusCode, body);
    }

    public async Task SetPlayerPersonalizationAsync(
        RiotContext context,
        IReadOnlyDictionary<string, PersonalizationGunOverride> gunOverrides,
        string? activeExpressionsRawJson,
        string? spraysRawJson,
        string? identityRawJson,
        CancellationToken cancellationToken)
    {
        var current = await GetPlayerPersonalizationAsync(context, cancellationToken);

        var claimedCharmInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ov in gunOverrides.Values)
        {
            if (ov.CharmMode == CharmOverrideMode.Set && !string.IsNullOrWhiteSpace(ov.CharmInstanceId))
                claimedCharmInstances.Add(ov.CharmInstanceId);
        }

        var usedCharmInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var currentRootDoc = JsonDocument.Parse(current.RawRootJson);
        using var buffer = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var wroteGuns = false;

            foreach (var topProp in currentRootDoc.RootElement.EnumerateObject())
            {
                if (topProp.NameEquals("Subject") || topProp.NameEquals("Version"))
                    continue;

                if (topProp.NameEquals("Guns"))
                {
                    wroteGuns = true;
                    WriteMergedGunsArray(writer, current.Guns, gunOverrides, claimedCharmInstances, usedCharmInstances);
                }
                else if (topProp.NameEquals("ActiveExpressions") && !string.IsNullOrWhiteSpace(activeExpressionsRawJson))
                {
                    writer.WritePropertyName("ActiveExpressions");
                    using var exprDoc = JsonDocument.Parse(activeExpressionsRawJson);
                    exprDoc.RootElement.WriteTo(writer);
                }
                else if (topProp.NameEquals("Sprays") && !string.IsNullOrWhiteSpace(spraysRawJson))
                {
                    writer.WritePropertyName("Sprays");
                    using var spraysDoc = JsonDocument.Parse(spraysRawJson);
                    spraysDoc.RootElement.WriteTo(writer);
                }
                else if (topProp.NameEquals("Identity") && !string.IsNullOrWhiteSpace(identityRawJson))
                {
                    writer.WritePropertyName("Identity");
                    using var identityDoc = JsonDocument.Parse(identityRawJson);
                    identityDoc.RootElement.WriteTo(writer);
                }
                else
                {
                    topProp.WriteTo(writer);
                }
            }

            if (!wroteGuns)
                WriteMergedGunsArray(writer, current.Guns, gunOverrides, claimedCharmInstances, usedCharmInstances);

            writer.WriteEndObject();
        }

        var payloadJson = Encoding.UTF8.GetString(buffer.ToArray());
        var escapedPlayer = Uri.EscapeDataString(context.PlayerId);
        var url = $"https://pd.{context.Route.Shard}.a.pvp.net/personalization/{current.ApiVersion}/players/{escapedPlayer}/playerloadout";
        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        AddRemoteHeaders(request, context);
        DebugConsole.WriteLine($"[HTTP] PUT {url.Replace(escapedPlayer, "{puuid}", StringComparison.OrdinalIgnoreCase)} ({gunOverrides.Count} gun overrides)");
        using var response = await _remote.SendAsync(request, cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode}; personalization PUT response hidden");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Personalization PUT HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    private static void WriteMergedGunsArray(
        Utf8JsonWriter writer,
        IReadOnlyList<PersonalizationGunEntry> currentGuns,
        IReadOnlyDictionary<string, PersonalizationGunOverride> gunOverrides,
        HashSet<string> claimedCharmInstances,
        HashSet<string> usedCharmInstances)
    {
        writer.WritePropertyName("Guns");
        writer.WriteStartArray();

        foreach (var gun in currentGuns)
        {
            writer.WriteStartObject();
            writer.WriteString("ID", gun.WeaponId);

            if (gunOverrides.TryGetValue(gun.WeaponId, out var ov))
            {
                writer.WriteString("SkinID", ov.SkinId);
                writer.WriteString("SkinLevelID", ov.SkinLevelId);
                writer.WriteString("ChromaID", ov.ChromaId);

                if (ov.CharmMode == CharmOverrideMode.Set &&
                    !string.IsNullOrWhiteSpace(ov.CharmInstanceId) &&
                    !string.IsNullOrWhiteSpace(ov.CharmId) &&
                    !string.IsNullOrWhiteSpace(ov.CharmLevelId) &&
                    usedCharmInstances.Add(ov.CharmInstanceId))
                {
                    writer.WriteString("CharmInstanceID", ov.CharmInstanceId);
                    writer.WriteString("CharmID", ov.CharmId);
                    writer.WriteString("CharmLevelID", ov.CharmLevelId);
                }
                else if (ov.CharmMode == CharmOverrideMode.KeepExisting &&
                         !string.IsNullOrWhiteSpace(gun.CharmInstanceId) &&
                         !string.IsNullOrWhiteSpace(gun.CharmId) &&
                         !string.IsNullOrWhiteSpace(gun.CharmLevelId) &&
                         !claimedCharmInstances.Contains(gun.CharmInstanceId) &&
                         usedCharmInstances.Add(gun.CharmInstanceId))
                {
                    writer.WriteString("CharmInstanceID", gun.CharmInstanceId);
                    writer.WriteString("CharmID", gun.CharmId);
                    writer.WriteString("CharmLevelID", gun.CharmLevelId);
                }
            }
            else
            {
                writer.WriteString("SkinID", gun.SkinId);
                writer.WriteString("SkinLevelID", gun.SkinLevelId);
                writer.WriteString("ChromaID", gun.ChromaId);

                if (!string.IsNullOrWhiteSpace(gun.CharmInstanceId) &&
                    !string.IsNullOrWhiteSpace(gun.CharmId) &&
                    !string.IsNullOrWhiteSpace(gun.CharmLevelId) &&
                    !claimedCharmInstances.Contains(gun.CharmInstanceId) &&
                    usedCharmInstances.Add(gun.CharmInstanceId))
                {
                    writer.WriteString("CharmInstanceID", gun.CharmInstanceId);
                    writer.WriteString("CharmID", gun.CharmId);
                    writer.WriteString("CharmLevelID", gun.CharmLevelId);
                }
            }

            writer.WritePropertyName("Attachments");
            using (var attDoc = JsonDocument.Parse(gun.AttachmentsRawJson))
                attDoc.RootElement.WriteTo(writer);

            if (!string.IsNullOrWhiteSpace(gun.RawGunJson))
            {
                using var gunDoc = JsonDocument.Parse(gun.RawGunJson);
                if (gunDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var extraProp in gunDoc.RootElement.EnumerateObject())
                    {
                        if (extraProp.NameEquals("ID") ||
                            extraProp.NameEquals("SkinID") ||
                            extraProp.NameEquals("SkinLevelID") ||
                            extraProp.NameEquals("ChromaID") ||
                            extraProp.NameEquals("CharmInstanceID") ||
                            extraProp.NameEquals("CharmID") ||
                            extraProp.NameEquals("CharmLevelID") ||
                            extraProp.NameEquals("Attachments"))
                            continue;
                        extraProp.WriteTo(writer);
                    }
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    public async Task<PregameState?> GetPregameStateAsync(RiotContext context, string matchId, CancellationToken cancellationToken)
    {
        using var result = await RemoteAsync(context, HttpMethod.Get,
            $"pregame/v1/matches/{Uri.EscapeDataString(matchId)}", cancellationToken, allowNotFound: true);
        if (result is null) return null;
        var root = result.RootElement;
        var phase = root.GetProperty("PregameState").GetString() ?? "";
        if (phase != "character_select_active") return new PregameState(phase, null);
        if (!root.TryGetProperty("AllyTeam", out var team) || team.ValueKind != JsonValueKind.Object) return null;
        var players = team.GetProperty("Players").EnumerateArray();
        foreach (var player in players)
        {
            if (player.GetProperty("Subject").GetString() == context.PlayerId)
                return new PregameState(
                    phase,
                    player.GetProperty("CharacterSelectionState").GetString(),
                    ReadString(player, "CharacterID"));
        }
        throw new InvalidOperationException(Loc.Get("Riot_ErrPlayerNotInMatch"));
    }

    public async Task<bool> LockAgentAsync(RiotContext context, string matchId, string agentId, CancellationToken cancellationToken)
    {
        using var result = await RemoteAsync(context, HttpMethod.Post,
            $"pregame/v1/matches/{Uri.EscapeDataString(matchId)}/lock/{Uri.EscapeDataString(agentId)}",
            cancellationToken, allowNotFound: false);
        if (result is null) return false;
        var players = result.RootElement.GetProperty("AllyTeam").GetProperty("Players").EnumerateArray();
        foreach (var player in players)
        {
            if (player.GetProperty("Subject").GetString() == context.PlayerId)
                return player.GetProperty("CharacterSelectionState").GetString() == "locked"
                    && string.Equals(player.GetProperty("CharacterID").GetString(), agentId, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private async Task<JsonDocument> LocalGetAsync((int Port, string Password) lockfile, string endpoint, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{lockfile.Port}/{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"riot:{lockfile.Password}")));
        var queryIndex = endpoint.IndexOf('?');
        var logEndpoint = queryIndex >= 0 ? $"{endpoint[..queryIndex]}?[query hidden]" : endpoint;
        DebugConsole.WriteLine($"[LOCAL] GET https://127.0.0.1:{lockfile.Port}/{logEndpoint} (credentials hidden)");
        using var response = await _local.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        DebugConsole.WriteLine($"[LOCAL] {(int)response.StatusCode} {response.StatusCode}; response body hidden for safety");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument?> RemoteAsync(RiotContext context, HttpMethod method, string endpoint,
        CancellationToken cancellationToken, bool allowNotFound)
    {
        var url = $"https://glz-{context.Route.Region}-1.{context.Route.Shard}.a.pvp.net/{endpoint}";
        using var request = new HttpRequestMessage(method, url);
        AddRemoteHeaders(request, context);
        if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        DebugConsole.WriteLine($"[HTTP] {method} {url}");
        using var response = await _remote.SendAsync(request, cancellationToken);
        DebugConsole.WriteLine($"[HTTP] {(int)response.StatusCode} {response.StatusCode}; response body hidden for safety");
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"VALORANT API HTTP {(int)response.StatusCode}", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static string LimitForConsole(string value) => value.Length <= 12000
        ? value : value[..12000] + " … [truncated]";

    private static void AddRemoteHeaders(HttpRequestMessage request, RiotContext context)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Add("X-Riot-Entitlements-JWT", context.EntitlementToken);
        request.Headers.Add("X-Riot-ClientVersion", context.Version);
        request.Headers.Add("X-Riot-ClientPlatform", Platform);
    }

    private static (int Port, string Password)? ReadLockfile()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var file = Path.Combine(folder, "Riot Games", "Riot Client", "Config", "lockfile");
        if (!File.Exists(file)) return null;
        // Riot Client dosyayı açık tutarken File.ReadAllText paylaşım hatası verebilir.
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var parts = reader.ReadToEnd().Trim().Split(':');
        if (parts.Length < 5 || !int.TryParse(parts[2], out var port) || port is < 1 or > 65535 || parts[3].Length == 0)
            throw new InvalidOperationException(Loc.Get("Riot_ErrLockfile"));
        return (port, parts[3]);
    }

    private static string? ReadRecentShooterLog()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var file = Path.Combine(folder, "VALORANT", "Saved", "Logs", "ShooterGame.log");
        if (!File.Exists(file)) return null;
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(15)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(Math.Max(0, stream.Length - 2_000_000), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void Dispose() { _local.Dispose(); _remote.Dispose(); }
}

public sealed record LivePlayerLoadout(string PlayerId, string Team, string AgentId, List<LiveWeaponItem> Weapons) : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isSelected;

    public string GameName { get; init; } = "";
    public string TagLine { get; init; } = "";
    public string AgentName { get; init; } = "";
    public string? AgentIconUrl { get; init; }
    public bool IsBlueTeam => !Team.Equals("Red", StringComparison.OrdinalIgnoreCase);
    public string DisplayName => string.IsNullOrWhiteSpace(GameName)
        ? AgentName : string.IsNullOrWhiteSpace(TagLine) ? GameName : $"{GameName}#{TagLine}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed record LiveWeaponItem(
    string WeaponId,
    string? SkinId,
    string? BuddyId,
    string? FallbackSkinId = null,
    string? FallbackBuddyId = null);
