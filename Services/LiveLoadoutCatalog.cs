using System.ComponentModel;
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
    public string TooltipBuddyLine => HasBuddy ? Loc.Format("Skins_BuddyFormat", BuddyName) : Loc.Get("Skins_NoBuddy");
}

internal sealed record ArsenalLoadoutView(
    IReadOnlyList<WeaponSkinSlot> Sidearms,
    IReadOnlyList<WeaponSkinSlot> Smgs,
    IReadOnlyList<WeaponSkinSlot> Shotguns,
    IReadOnlyList<WeaponSkinSlot> Melee,
    IReadOnlyList<WeaponSkinSlot> Rifles,
    IReadOnlyList<WeaponSkinSlot> Snipers,
    IReadOnlyList<WeaponSkinSlot> Heavies);

internal sealed class PickerChromaItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public required string ChromaId { get; init; }
    public required string Name { get; init; }
    public required string? Image { get; init; }
    public required string? SwatchImage { get; init; }
    public required int Index { get; init; }
    public string ShortLabel => SwatchImage is not null ? "" : $"V{Index + 1}";
    public bool HasSwatchImage => !string.IsNullOrWhiteSpace(SwatchImage);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class PickerSkinItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public required string SkinId { get; init; }
    public required string Name { get; init; }
    public required string? PreviewImage { get; init; }
    public required bool IsStandard { get; init; }
    public required string EffectiveLevelId { get; init; }
    public required string LevelSummary { get; init; }
    public required IReadOnlyList<PickerChromaItem> Chromas { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class PickerBuddyItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public required CharmOverrideMode Mode { get; init; }
    public required string Name { get; init; }
    public string? Image { get; init; }
    public string? CharmId { get; init; }
    public string? CharmLevelId { get; init; }
    public string? CharmInstanceId { get; init; }
    public string CopiesLabel { get; init; } = "";
    public bool HasImage => !string.IsNullOrWhiteSpace(Image);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record WeaponPickerOptions(
    string WeaponId,
    string WeaponLabel,
    bool FilteredByOwnership,
    IReadOnlyList<PickerSkinItem> Skins,
    IReadOnlyList<PickerBuddyItem> Buddies);

internal static class LiveLoadoutCatalog
{
    private const string StandardThemeUuid = "5a629df4-4765-0214-bd40-fbb96542941f";
    private const string RandomFavoriteThemeUuid = "0d7a5bfb-4850-098e-1821-d989bbfd58a8";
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

    private sealed record RawChroma(string Uuid, string Name, string? Image, string? Swatch);
    private sealed record RawLevel(string Uuid, string Name, string? Image);
    private sealed record RawSkin(
        string Uuid,
        string Name,
        bool IsStandard,
        bool IsRandomFavorite,
        string? BaseImage,
        IReadOnlyList<RawChroma> Chromas,
        IReadOnlyList<RawLevel> Levels);

    private sealed record WeaponDefinition(
        string Id,
        string DisplayName,
        ArsenalCategory Category,
        int SortOrder,
        int Cost,
        string? DefaultImage,
        IReadOnlyList<RawSkin> Skins);

    private sealed record SkinDefinition(string Name, string? Image, bool IsCustom);
    private sealed record BuddyDefinition(string CharmId, string CharmLevelId, string Name, string? Image);
    private sealed record CatalogCache(
        List<WeaponDefinition> Weapons,
        Dictionary<string, SkinDefinition> Skins,
        Dictionary<string, BuddyDefinition> Buddies);

    private static readonly Dictionary<string, CatalogCache> CacheByLocale = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ArsenalLoadoutView> DescribeArsenalAsync(
        LivePlayerLoadout? player, CancellationToken cancellationToken = default)
    {
        var catalog = await EnsureLoadedAsync(Loc.Instance.ValorantApiLanguage, cancellationToken);
        var equippedByWeapon = new Dictionary<string, LiveWeaponItem>(StringComparer.OrdinalIgnoreCase);
        if (player is not null)
        {
            foreach (var item in player.Weapons)
                equippedByWeapon[item.WeaponId] = item;
        }

        List<WeaponSkinSlot> BuildGroup(ArsenalCategory category) =>
            catalog.Weapons
                .Where(weapon => weapon.Category == category)
                .OrderBy(weapon => weapon.SortOrder)
                .ThenBy(weapon => weapon.Cost)
                .ThenBy(weapon => weapon.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(weapon => BuildSlot(catalog, weapon, player is not null, equippedByWeapon.GetValueOrDefault(weapon.Id)))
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

    public static async Task<ArsenalLoadoutView> DescribePresetArsenalAsync(
        AgentLoadoutPreset? preset, CancellationToken cancellationToken = default)
    {
        var catalog = await EnsureLoadedAsync(Loc.Instance.ValorantApiLanguage, cancellationToken);

        List<WeaponSkinSlot> BuildGroup(ArsenalCategory category) =>
            catalog.Weapons
                .Where(weapon => weapon.Category == category)
                .OrderBy(weapon => weapon.SortOrder)
                .ThenBy(weapon => weapon.Cost)
                .ThenBy(weapon => weapon.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(weapon =>
                {
                    LiveWeaponItem? item = null;
                    if (preset is not null && preset.Guns.TryGetValue(weapon.Id, out var ov))
                    {
                        var buddyKey = ov.CharmMode == CharmOverrideMode.Set
                            ? (ov.CharmLevelId ?? ov.CharmId)
                            : null;
                        item = new LiveWeaponItem(
                            weapon.Id,
                            ov.ChromaId,
                            buddyKey,
                            ov.SkinLevelId ?? ov.SkinId,
                            ov.CharmId);
                    }
                    return BuildSlot(catalog, weapon, item is not null, item);
                })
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

    public static async Task<WeaponPickerOptions?> GetWeaponPickerOptionsAsync(
        string weaponId,
        OwnedCosmeticsSnapshot? owned,
        AgentLoadoutPreset? currentPreset,
        CancellationToken cancellationToken = default)
    {
        var catalog = await EnsureLoadedAsync(Loc.Instance.ValorantApiLanguage, cancellationToken);
        var weapon = catalog.Weapons.FirstOrDefault(w =>
            string.Equals(w.Id, weaponId, StringComparison.OrdinalIgnoreCase));
        if (weapon is null) return null;

        var weaponLabel = weapon.Category == ArsenalCategory.Melee
            ? Loc.Get("Skins_CatMelee")
            : weapon.DisplayName.ToUpperInvariant();

        var pickerSkins = new List<PickerSkinItem>();
        foreach (var skin in weapon.Skins)
        {
            if (skin.IsRandomFavorite || skin.Levels.Count == 0 || skin.Chromas.Count == 0)
                continue;

            string effectiveLevelId;
            string levelSummary;
            List<PickerChromaItem> availableChromas;

            if (skin.IsStandard)
            {
                effectiveLevelId = skin.Levels[0].Uuid;
                levelSummary = Loc.Get("Loadout_DefaultSkinTag");
                availableChromas =
                [
                    new PickerChromaItem
                    {
                        ChromaId = skin.Chromas[0].Uuid,
                        Name = Loc.Format("Skins_StandardFormat", weapon.Category == ArsenalCategory.Melee ? weaponLabel : weapon.DisplayName),
                        Image = skin.Chromas[0].Image ?? weapon.DefaultImage,
                        SwatchImage = skin.Chromas[0].Swatch,
                        Index = 0
                    }
                ];
            }
            else if (owned is not null)
            {
                var unlockedLevels = new List<(int Index, RawLevel Level)>();
                for (var i = 0; i < skin.Levels.Count; i++)
                {
                    if (owned.SkinLevelIds.Contains(skin.Levels[i].Uuid) ||
                        (i == 0 && owned.SkinLevelIds.Contains(skin.Uuid)))
                    {
                        unlockedLevels.Add((i + 1, skin.Levels[i]));
                    }
                }
                if (unlockedLevels.Count == 0) continue;

                var highest = unlockedLevels[^1];
                effectiveLevelId = highest.Level.Uuid;
                levelSummary = Loc.Format("Loadout_LevelBadge", highest.Index, skin.Levels.Count);

                availableChromas = [];
                for (var c = 0; c < skin.Chromas.Count; c++)
                {
                    var chroma = skin.Chromas[c];
                    if (c == 0 || owned.ChromaIds.Contains(chroma.Uuid))
                    {
                        availableChromas.Add(new PickerChromaItem
                        {
                            ChromaId = chroma.Uuid,
                            Name = chroma.Name,
                            Image = chroma.Image ?? skin.BaseImage ?? weapon.DefaultImage,
                            SwatchImage = chroma.Swatch,
                            Index = c
                        });
                    }
                }
            }
            else
            {
                // Strict ownership enforcement: never expose unowned skins when inventory is not loaded.
                continue;
            }

            if (availableChromas.Count == 0) continue;

            var skinDisplayName = skin.IsStandard
                ? Loc.Format("Skins_StandardFormat", weapon.Category == ArsenalCategory.Melee ? weaponLabel : weapon.DisplayName)
                : skin.Name;

            pickerSkins.Add(new PickerSkinItem
            {
                SkinId = skin.Uuid,
                Name = skinDisplayName,
                PreviewImage = availableChromas[0].Image ?? skin.BaseImage ?? weapon.DefaultImage,
                IsStandard = skin.IsStandard,
                EffectiveLevelId = effectiveLevelId,
                LevelSummary = levelSummary,
                Chromas = availableChromas
            });
        }

        pickerSkins = pickerSkins
            .OrderByDescending(item => item.IsStandard)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var pickerBuddies = new List<PickerBuddyItem>
        {
            new()
            {
                Mode = CharmOverrideMode.KeepExisting,
                Name = Loc.Get("Loadout_BuddyKeep")
            },
            new()
            {
                Mode = CharmOverrideMode.Clear,
                Name = Loc.Get("Loadout_BuddyNone")
            }
        };

        if (owned is not null && weapon.Category != ArsenalCategory.Melee)
        {
            var claimedOnOtherWeapons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (currentPreset is not null)
            {
                foreach (var (otherWeaponId, ov) in currentPreset.Guns)
                {
                    if (!string.Equals(otherWeaponId, weaponId, StringComparison.OrdinalIgnoreCase) &&
                        ov.CharmMode == CharmOverrideMode.Set &&
                        !string.IsNullOrWhiteSpace(ov.CharmInstanceId))
                    {
                        claimedOnOtherWeapons.Add(ov.CharmInstanceId);
                    }
                }
            }

            var grouped = new Dictionary<string, (BuddyDefinition Def, List<string> Instances)>(StringComparer.OrdinalIgnoreCase);
            foreach (var inst in owned.BuddyInstances)
            {
                if (!catalog.Buddies.TryGetValue(inst.ItemId, out var def)) continue;
                if (!grouped.TryGetValue(def.CharmId, out var bucket))
                {
                    bucket = (def, []);
                    grouped[def.CharmId] = bucket;
                }
                bucket.Instances.Add(inst.InstanceId);
            }

            foreach (var (def, instances) in grouped.Values.OrderBy(g => g.Def.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var preferredInstance = instances.FirstOrDefault(id => !claimedOnOtherWeapons.Contains(id))
                                        ?? instances[0];
                var freeCount = instances.Count(id => !claimedOnOtherWeapons.Contains(id));
                pickerBuddies.Add(new PickerBuddyItem
                {
                    Mode = CharmOverrideMode.Set,
                    Name = def.Name,
                    Image = def.Image,
                    CharmId = def.CharmId,
                    CharmLevelId = def.CharmLevelId,
                    CharmInstanceId = preferredInstance,
                    CopiesLabel = $"×{freeCount}/{instances.Count}"
                });
            }
        }

        return new WeaponPickerOptions(
            weapon.Id,
            weaponLabel,
            owned is not null,
            pickerSkins,
            pickerBuddies);
    }

    private static WeaponSkinSlot BuildSlot(
        CatalogCache catalog, WeaponDefinition weapon, bool hasActivePlayer, LiveWeaponItem? equipped)
    {
        var cardLabel = weapon.Category == ArsenalCategory.Melee
            ? Loc.Get("Skins_CatMelee")
            : weapon.DisplayName.ToUpperInvariant();

        SkinDefinition? skin = null;
        if (equipped is not null)
        {
            if (!string.IsNullOrWhiteSpace(equipped.SkinId))
                catalog.Skins.TryGetValue(equipped.SkinId, out skin);
            if (skin is null && !string.IsNullOrWhiteSpace(equipped.FallbackSkinId))
                catalog.Skins.TryGetValue(equipped.FallbackSkinId, out skin);
        }

        BuddyDefinition? buddy = null;
        if (equipped is not null)
        {
            if (!string.IsNullOrWhiteSpace(equipped.BuddyId))
                catalog.Buddies.TryGetValue(equipped.BuddyId, out buddy);
            if (buddy is null && !string.IsNullOrWhiteSpace(equipped.FallbackBuddyId))
                catalog.Buddies.TryGetValue(equipped.FallbackBuddyId, out buddy);
        }

        var defaultSkinTitle = Loc.Format("Skins_StandardFormat",
            weapon.Category == ArsenalCategory.Melee ? cardLabel : weapon.DisplayName);
        var skinName = skin is { IsCustom: true }
            ? skin.Name
            : (hasActivePlayer ? defaultSkinTitle : weapon.DisplayName);
        var skinImage = skin?.Image ?? weapon.DefaultImage;
        var isCustom = hasActivePlayer && (skin?.IsCustom ?? false);

        return new WeaponSkinSlot(
            weapon.Id,
            cardLabel,
            skinName,
            skinImage,
            isCustom,
            buddy?.Name ?? "",
            buddy?.Image);
    }

    private static async Task<CatalogCache> EnsureLoadedAsync(string apiLocale, CancellationToken cancellationToken)
    {
        if (CacheByLocale.TryGetValue(apiLocale, out var existing)) return existing;

        await LoadLock.WaitAsync(cancellationToken);
        try
        {
            if (CacheByLocale.TryGetValue(apiLocale, out existing)) return existing;

            var weaponsTask = Http.GetStringAsync($"https://valorant-api.com/v1/weapons?language={apiLocale}", cancellationToken);
            var buddiesTask = Http.GetStringAsync($"https://valorant-api.com/v1/buddies?language={apiLocale}", cancellationToken);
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

                var sortOrder = category == ArsenalCategory.Melee
                    ? 0
                    : CanonicalOrder.TryGetValue(displayName, out var knownOrder)
                        ? knownOrder
                        : 100 + (gridRow * 10);

                var rawSkins = new List<RawSkin>();
                if (weapon.TryGetProperty("skins", out var skinArray) && skinArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var skin in skinArray.EnumerateArray())
                    {
                        var skinUuid = GetString(skin, "uuid") ?? "";
                        var skinName = CleanLabel(GetString(skin, "displayName") ?? displayName);
                        var themeUuid = GetString(skin, "themeUuid") ?? "";
                        var isRandomFav = string.Equals(themeUuid, RandomFavoriteThemeUuid, StringComparison.OrdinalIgnoreCase);
                        var isStandard = string.Equals(themeUuid, StandardThemeUuid, StringComparison.OrdinalIgnoreCase)
                            || isRandomFav
                            || skinName.StartsWith("Standart ", StringComparison.OrdinalIgnoreCase)
                            || skinName.StartsWith("Standard", StringComparison.OrdinalIgnoreCase)
                            || skinName.StartsWith("Стандартн", StringComparison.OrdinalIgnoreCase);

                        var baseSkinImage = GetString(skin, "displayIcon") ?? defaultImage;
                        var rawChromas = new List<RawChroma>();
                        var rawLevels = new List<RawLevel>();

                        if (skin.TryGetProperty("chromas", out var chromas) && chromas.ValueKind == JsonValueKind.Array)
                        {
                            var chromaIndex = 0;
                            foreach (var chroma in chromas.EnumerateArray())
                            {
                                var chromaUuid = GetString(chroma, "uuid") ?? "";
                                var chromaImage = GetString(chroma, "fullRender")
                                    ?? GetString(chroma, "displayIcon")
                                    ?? baseSkinImage;
                                var swatch = GetString(chroma, "swatch");
                                if (chromaIndex == 0 && !string.IsNullOrWhiteSpace(chromaImage))
                                    baseSkinImage = chromaImage;

                                if (!string.IsNullOrWhiteSpace(chromaUuid))
                                {
                                    var chromaName = chromaIndex == 0
                                        ? skinName
                                        : CleanLabel(GetString(chroma, "displayName") ?? skinName);
                                    skins[chromaUuid] = new SkinDefinition(
                                        chromaName,
                                        chromaImage ?? defaultImage,
                                        !isStandard);
                                    rawChromas.Add(new RawChroma(chromaUuid, chromaName, chromaImage ?? defaultImage, swatch));
                                }
                                chromaIndex++;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(skinUuid))
                        {
                            skins[skinUuid] = new SkinDefinition(
                                skinName,
                                baseSkinImage ?? defaultImage,
                                !isStandard);
                        }

                        if (skin.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var level in levels.EnumerateArray())
                            {
                                var levelUuid = GetString(level, "uuid") ?? "";
                                if (string.IsNullOrWhiteSpace(levelUuid)) continue;
                                var levelName = CleanLabel(GetString(level, "displayName") ?? skinName);
                                var levelImage = baseSkinImage ?? GetString(level, "displayIcon") ?? defaultImage;
                                skins[levelUuid] = new SkinDefinition(
                                    skinName,
                                    levelImage ?? defaultImage,
                                    !isStandard);
                                rawLevels.Add(new RawLevel(levelUuid, levelName, levelImage ?? defaultImage));
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(skinUuid))
                        {
                            rawSkins.Add(new RawSkin(
                                skinUuid,
                                skinName,
                                isStandard && !isRandomFav,
                                isRandomFav,
                                baseSkinImage ?? defaultImage,
                                rawChromas,
                                rawLevels));
                        }
                    }
                }

                weaponList.Add(new WeaponDefinition(
                    id, displayName, category.Value, sortOrder, cost, defaultImage, rawSkins));
            }

            foreach (var buddy in buddyJson.RootElement.GetProperty("data").EnumerateArray())
            {
                var buddyUuid = GetString(buddy, "uuid") ?? "";
                if (string.IsNullOrWhiteSpace(buddyUuid)) continue;
                var buddyName = CleanLabel(GetString(buddy, "displayName") ?? "Buddy");
                var buddyIcon = GetString(buddy, "displayIcon");
                var primaryLevelUuid = buddyUuid;

                if (buddy.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                {
                    var isFirstLevel = true;
                    foreach (var level in levels.EnumerateArray())
                    {
                        var levelUuid = GetString(level, "uuid") ?? "";
                        if (string.IsNullOrWhiteSpace(levelUuid)) continue;
                        if (isFirstLevel)
                        {
                            primaryLevelUuid = levelUuid;
                            isFirstLevel = false;
                        }
                        var levelIcon = GetString(level, "displayIcon") ?? buddyIcon;
                        buddies[levelUuid] = new BuddyDefinition(buddyUuid, levelUuid, buddyName, levelIcon);
                    }
                }

                buddies[buddyUuid] = new BuddyDefinition(buddyUuid, primaryLevelUuid, buddyName, buddyIcon);
            }

            var loaded = new CatalogCache(weaponList, skins, buddies);
            CacheByLocale[apiLocale] = loaded;
            return loaded;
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
