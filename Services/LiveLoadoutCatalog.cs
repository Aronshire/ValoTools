using System.Net.Http;
using System.Text.Json;

namespace ValoTools.Services;

internal enum ArsenalCategory
{
    Sidearm,
    Smg,
    Shotgun,
    Melee,
    Rifle,
    Sniper,
    Heavy
}

internal sealed record WeaponSkinSlot(
    string WeaponId,
    string WeaponLabel,
    string SkinName,
    string? SkinImage,
    bool IsCustomSkin,
    string BuddyName,
    string? BuddyImage)
{
    public bool HasBuddy => !string.IsNullOrWhiteSpace(BuddyImage);
    public string HoverSkinBadge => IsCustomSkin ? SkinName : "";
    public string TooltipHeader => string.IsNullOrWhiteSpace(SkinName) ? WeaponLabel : SkinName;
    public string TooltipBuddyLine => HasBuddy ? $"Uğur: {BuddyName}" : "Uğur takılı değil";
}

internal sealed record ArsenalLoadoutView(
    IReadOnlyList<WeaponSkinSlot> Sidearms,
    IReadOnlyList<WeaponSkinSlot> Smgs,
    IReadOnlyList<WeaponSkinSlot> Shotguns,
    IReadOnlyList<WeaponSkinSlot> Melee,
    IReadOnlyList<WeaponSkinSlot> Rifles,
    IReadOnlyList<WeaponSkinSlot> Snipers,
    IReadOnlyList<WeaponSkinSlot> Heavies);

internal static class LiveLoadoutCatalog
{
    private const string StandardThemeUuid = "5a629df4-4765-0214-bd40-fbb96542941f";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim LoadLock = new(1, 1);

    private static readonly Dictionary<string, int> CanonicalOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Classic"] = 0,
        ["Shorty"] = 1,
        ["Frenzy"] = 2,
        ["Ghost"] = 3,
        ["Bandit"] = 4,
        ["Sheriff"] = 5,
        ["Stinger"] = 0,
        ["Spectre"] = 1,
        ["Bucky"] = 0,
        ["Judge"] = 1,
        ["Melee"] = 0,
        ["Yakın Dövüş"] = 0,
        ["Bulldog"] = 0,
        ["Guardian"] = 1,
        ["Warden"] = 2,
        ["Phantom"] = 3,
        ["Vandal"] = 4,
        ["Marshal"] = 0,
        ["Outlaw"] = 1,
        ["Operator"] = 2,
        ["Ares"] = 0,
        ["Odin"] = 1
    };

    private sealed record WeaponDefinition(
        string Id,
        string DisplayName,
        string CardLabel,
        ArsenalCategory Category,
        int SortOrder,
        int Cost,
        string? DefaultImage);

    private sealed record SkinDefinition(string Name, string? Image, bool IsCustom);
    private sealed record BuddyDefinition(string Name, string? Image);

    private static List<WeaponDefinition>? _weaponList;
    private static Dictionary<string, SkinDefinition>? _skins;
    private static Dictionary<string, BuddyDefinition>? _buddies;

    public static async Task<ArsenalLoadoutView> DescribeArsenalAsync(
        LivePlayerLoadout? player, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        var equippedByWeapon = new Dictionary<string, LiveWeaponItem>(StringComparer.OrdinalIgnoreCase);
        if (player is not null)
        {
            foreach (var item in player.Weapons)
                equippedByWeapon[item.WeaponId] = item;
        }

        List<WeaponSkinSlot> BuildGroup(ArsenalCategory category) =>
            _weaponList!
                .Where(weapon => weapon.Category == category)
                .OrderBy(weapon => weapon.SortOrder)
                .ThenBy(weapon => weapon.Cost)
                .ThenBy(weapon => weapon.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(weapon => BuildSlot(weapon, player is not null, equippedByWeapon.GetValueOrDefault(weapon.Id)))
                .ToList();

        return new ArsenalLoadoutView(
            BuildGroup(ArsenalCategory.Sidearm),
            BuildGroup(ArsenalCategory.Smg),
            BuildGroup(ArsenalCategory.Shotgun),
            BuildGroup(ArsenalCategory.Melee),
            BuildGroup(ArsenalCategory.Rifle),
            BuildGroup(ArsenalCategory.Sniper),
            BuildGroup(ArsenalCategory.Heavy));
    }

    private static WeaponSkinSlot BuildSlot(WeaponDefinition weapon, bool hasActivePlayer, LiveWeaponItem? equipped)
    {
        SkinDefinition? skin = null;
        if (equipped is not null)
        {
            if (!string.IsNullOrWhiteSpace(equipped.SkinId))
                _skins!.TryGetValue(equipped.SkinId, out skin);
            if (skin is null && !string.IsNullOrWhiteSpace(equipped.FallbackSkinId))
                _skins!.TryGetValue(equipped.FallbackSkinId, out skin);
        }

        BuddyDefinition? buddy = null;
        if (equipped is not null)
        {
            if (!string.IsNullOrWhiteSpace(equipped.BuddyId))
                _buddies!.TryGetValue(equipped.BuddyId, out buddy);
            if (buddy is null && !string.IsNullOrWhiteSpace(equipped.FallbackBuddyId))
                _buddies!.TryGetValue(equipped.FallbackBuddyId, out buddy);
        }

        var skinName = skin?.Name ?? (hasActivePlayer ? $"Standart {weapon.DisplayName}" : weapon.DisplayName);
        var skinImage = skin?.Image ?? weapon.DefaultImage;
        var isCustom = hasActivePlayer && (skin?.IsCustom ?? false);

        return new WeaponSkinSlot(
            weapon.Id,
            weapon.CardLabel,
            skinName,
            skinImage,
            isCustom,
            buddy?.Name ?? "",
            buddy?.Image);
    }

    private static async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_weaponList is not null && _skins is not null && _buddies is not null) return;

        await LoadLock.WaitAsync(cancellationToken);
        try
        {
            if (_weaponList is not null && _skins is not null && _buddies is not null) return;

            var weaponsTask = Http.GetStringAsync("https://valorant-api.com/v1/weapons?language=tr-TR", cancellationToken);
            var buddiesTask = Http.GetStringAsync("https://valorant-api.com/v1/buddies?language=tr-TR", cancellationToken);
            await Task.WhenAll(weaponsTask, buddiesTask);

            using var weaponJson = JsonDocument.Parse(await weaponsTask);
            using var buddyJson = JsonDocument.Parse(await buddiesTask);

            var weaponList = new List<WeaponDefinition>();
            var skins = new Dictionary<string, SkinDefinition>(StringComparer.OrdinalIgnoreCase);
            var buddies = new Dictionary<string, BuddyDefinition>(StringComparer.OrdinalIgnoreCase);

            foreach (var weapon in weaponJson.RootElement.GetProperty("data").EnumerateArray())
            {
                var id = GetString(weapon, "uuid") ?? "";
                if (string.IsNullOrWhiteSpace(id)) continue;

                var rawCategory = GetString(weapon, "category") ?? "";
                var category = ParseCategory(rawCategory);
                if (category is null) continue;

                var displayName = CleanLabel(GetString(weapon, "displayName") ?? "Weapon");
                var defaultImage = GetString(weapon, "displayIcon");
                var cardLabel = category == ArsenalCategory.Melee
                    ? "YAKIN DÖVÜŞ SİLAHI"
                    : displayName.ToUpperInvariant();

                var cost = 0;
                var gridRow = 99;
                if (weapon.TryGetProperty("shopData", out var shopData) && shopData.ValueKind == JsonValueKind.Object)
                {
                    if (shopData.TryGetProperty("cost", out var costProp) && costProp.TryGetInt32(out var parsedCost))
                        cost = parsedCost;
                    if (shopData.TryGetProperty("gridPosition", out var gridPos) &&
                        gridPos.ValueKind == JsonValueKind.Object &&
                        gridPos.TryGetProperty("row", out var rowProp) &&
                        rowProp.TryGetInt32(out var parsedRow))
                        gridRow = parsedRow;
                }

                var sortOrder = CanonicalOrder.TryGetValue(displayName, out var knownOrder)
                    ? knownOrder
                    : 100 + (gridRow * 10);

                if (weapon.TryGetProperty("skins", out var skinArray) && skinArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var skin in skinArray.EnumerateArray())
                    {
                        var skinUuid = GetString(skin, "uuid") ?? "";
                        var skinName = CleanLabel(GetString(skin, "displayName") ?? displayName);
                        var themeUuid = GetString(skin, "themeUuid") ?? "";
                        var isStandard = string.Equals(themeUuid, StandardThemeUuid, StringComparison.OrdinalIgnoreCase)
                            || skinName.StartsWith("Standart ", StringComparison.OrdinalIgnoreCase)
                            || skinName.StartsWith("Standard ", StringComparison.OrdinalIgnoreCase)
                            || skinName.Contains("Rastgele Favori", StringComparison.OrdinalIgnoreCase)
                            || skinName.Contains("Random Favorite", StringComparison.OrdinalIgnoreCase);

                        var baseSkinImage = GetString(skin, "displayIcon") ?? defaultImage;

                        if (skin.TryGetProperty("chromas", out var chromas) && chromas.ValueKind == JsonValueKind.Array)
                        {
                            var chromaIndex = 0;
                            foreach (var chroma in chromas.EnumerateArray())
                            {
                                var chromaUuid = GetString(chroma, "uuid") ?? "";
                                var chromaImage = GetString(chroma, "fullRender")
                                    ?? GetString(chroma, "displayIcon")
                                    ?? baseSkinImage;
                                if (chromaIndex == 0 && !string.IsNullOrWhiteSpace(chromaImage))
                                    baseSkinImage = chromaImage;

                                if (!string.IsNullOrWhiteSpace(chromaUuid))
                                {
                                    var chromaName = chromaIndex == 0
                                        ? skinName
                                        : CleanLabel(GetString(chroma, "displayName") ?? skinName);
                                    skins[chromaUuid] = new SkinDefinition(
                                        isStandard ? $"Standart {displayName}" : chromaName,
                                        chromaImage ?? defaultImage,
                                        !isStandard);
                                }
                                chromaIndex++;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(skinUuid))
                        {
                            skins[skinUuid] = new SkinDefinition(
                                isStandard ? $"Standart {displayName}" : skinName,
                                baseSkinImage ?? defaultImage,
                                !isStandard);
                        }

                        if (skin.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var level in levels.EnumerateArray())
                            {
                                var levelUuid = GetString(level, "uuid") ?? "";
                                if (string.IsNullOrWhiteSpace(levelUuid)) continue;
                                var levelImage = baseSkinImage ?? GetString(level, "displayIcon") ?? defaultImage;
                                skins[levelUuid] = new SkinDefinition(
                                    isStandard ? $"Standart {displayName}" : skinName,
                                    levelImage ?? defaultImage,
                                    !isStandard);
                            }
                        }
                    }
                }

                weaponList.Add(new WeaponDefinition(
                    id, displayName, cardLabel, category.Value, sortOrder, cost, defaultImage));
            }

            foreach (var buddy in buddyJson.RootElement.GetProperty("data").EnumerateArray())
            {
                var buddyUuid = GetString(buddy, "uuid") ?? "";
                var buddyName = CleanLabel(GetString(buddy, "displayName") ?? "Uğur");
                var buddyIcon = GetString(buddy, "displayIcon");
                var definition = new BuddyDefinition(buddyName, buddyIcon);

                if (!string.IsNullOrWhiteSpace(buddyUuid))
                    buddies[buddyUuid] = definition;

                if (buddy.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var level in levels.EnumerateArray())
                    {
                        var levelUuid = GetString(level, "uuid") ?? "";
                        if (string.IsNullOrWhiteSpace(levelUuid)) continue;
                        var levelIcon = GetString(level, "displayIcon") ?? buddyIcon;
                        buddies[levelUuid] = new BuddyDefinition(buddyName, levelIcon);
                    }
                }
            }

            _weaponList = weaponList;
            _skins = skins;
            _buddies = buddies;
        }
        finally
        {
            LoadLock.Release();
        }
    }

    private static ArsenalCategory? ParseCategory(string rawCategory)
    {
        if (rawCategory.EndsWith("::Sidearm", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Sidearm;
        if (rawCategory.EndsWith("::SMG", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Smg;
        if (rawCategory.EndsWith("::Shotgun", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Shotgun;
        if (rawCategory.EndsWith("::Melee", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Melee;
        if (rawCategory.EndsWith("::Rifle", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Rifle;
        if (rawCategory.EndsWith("::Sniper", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Sniper;
        if (rawCategory.EndsWith("::Heavy", StringComparison.OrdinalIgnoreCase)) return ArsenalCategory.Heavy;
        return null;
    }

    private static string CleanLabel(string value) =>
        value.Replace("\r\n", " • ").Replace('\n', ' ').Replace("  ", " ").Trim();

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
