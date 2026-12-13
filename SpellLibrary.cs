using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace SkyCharacterStudio;

internal sealed record SpellText(string Id, string Russian, string English, string DescriptionRu,
    string DescriptionEn, bool Effect, BitmapSource? Icon, bool CategoryIcon, string? Preview);

public sealed record SpellRow(string Id, string Title, string Description, BitmapSource? Icon,
    string IconHint, string Detail, string? Preview, string Action)
{
    public bool CanPreview => Preview != null;
}

public sealed partial class MainViewModel
{
    private IReadOnlyList<SpellText> _spellTexts = [];
    private string _spellQuery = "";
    private bool _showEffectTypes;

    public string LibraryTitle => (Russian ? "Все чары" : "All spells") + " · " + _spellTexts.Count(s => !s.Effect);
    public string EffectsTitle => (Russian ? "Типы эффектов" : "Effect types") + " · " + _spellTexts.Count(s => s.Effect);
    public string SpellQuery
    {
        get => _spellQuery;
        set { if (Set(ref _spellQuery, value)) OnPropertyChanged(nameof(LibraryRows)); }
    }
    public bool ShowEffectTypes
    {
        get => _showEffectTypes;
        set { if (Set(ref _showEffectTypes, value)) OnPropertyChanged(nameof(LibraryRows)); }
    }

    public IReadOnlyList<SpellRow> LibraryRows
    {
        get
        {
            var query = SpellQuery.Trim();
            bool Matches(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            var rows = new List<SpellRow>();
            foreach (var text in _spellTexts.Where(s => s.Effect == ShowEffectTypes))
            {
                var spell = _spells.Find(s => s.Id == text.Preview);
                if (!Matches(text.Id) && !Matches(text.Russian) && !Matches(text.English) &&
                    !Matches(spell?.Russian) && !Matches(spell?.English)) continue;
                string detail = spell is null ? UnavailableReason(text) :
                    (Russian ? "В примерке · " + spell.Russian : "Preview · " + spell.English);
                var hint = text.CategoryIcon ? (Russian ? "Общий значок чар" : "Spell category icon") : text.Id;
                var action = spell != null && _activeSpells.Contains(spell)
                    ? (Russian ? "Снять" : "Remove") : (Russian ? "Применить" : "Apply");
                rows.Add(new SpellRow(text.Id, Russian ? text.Russian : text.English,
                    Russian ? text.DescriptionRu : text.DescriptionEn, text.Icon, hint, detail, spell?.Id, action));
            }
            return rows.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.Id).ToArray();
        }
    }

    private string UnavailableReason(SpellText entry)
    {
        if (entry.Effect) return Russian ? "Тип эффекта, отдельно не применяется" : "Effect type only";
        if (entry.Id is "shout_crab" or "shout_manta" or "shout_jelly")
            return Russian ? "Нужны существа в игровой локации" : "Requires creatures in the game world";
        if (entry.Id == "shout_manatee_keychain")
            return Russian ? "Недоступны ресурсы голоса ламантина" : "Manatee call resources unavailable";
        if (entry.Id is "outfit_prop_birthdaycake_giant" or "beachball" or "bonfire" or "teaset"
            or "swing" or "seesaw" or "table" or "tablexmas" or "placeablerace_generic"
            or "birthdaycake_small" or "birthdaycake_medium" or "birthdaycake_large")
            return Russian ? "Нужно размещение предмета в игре" : "Requires placement in the game world";
        return entry.Id.Split('_')[0] switch
        {
            "teleport" or "timeline" => Russian ? "Нужна игровая локация" : "Needs a game location",
            "relationship" or "message" or "dnd" => Russian ? "Нужны сетевые функции игры" : "Requires online play",
            "resize" => Russian ? "Меняет постоянный рост в игре" : "Permanent height change in game",
            "shout" => Russian ? "Нет подтверждённой привязки зова" : "No verified call mapping",
            "outfit" => Russian ? "Нет проверенного комплекта ресурсов" : "No verified outfit resources",
            _ => Russian ? "Для этого эффекта нет предпросмотра" : "No preview for this effect"
        };
    }

    private static Dictionary<string, string> ReadSpellStrings(string root, string language)
    {
        var path = Path.Combine(root, "data", "Strings", language + ".lproj", "Localizable.strings");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith("\"consumable_", StringComparison.Ordinal) &&
                    !line.StartsWith("\"buff_effect_", StringComparison.Ordinal)) continue;
                int split = line.IndexOf("\" = \"", StringComparison.Ordinal);
                if (split < 2 || !line.EndsWith("\";", StringComparison.Ordinal)) continue;
                var value = line[(split + 5)..^2].Replace("\\n", " ").Replace("\\\"", "\"");
                value = value.Replace("<event_candle/>", language == "ru" ? "свечой события" : "an event candle");
                value = Regex.Replace(value, @"<[^>]*>", "").Trim();
                // Duration is supplied by the game. Keep the effect description without inventing a timer.
                if (value.Contains("{{1}}"))
                {
                    value = Regex.Replace(value, @"^For the next \{\{1\}\} mins, ", "Temporarily, ")
                        .Replace(" for the next {{1}} mins.", ".").Replace(" for the next {{1}} minutes.", ".");
                    value = Regex.Replace(value, @"^(?:В течение (?:следующих )?|В следующие |Следующие )\{\{1\}\} мин\.\s*", "Временно ");
                    value = Regex.Replace(value, @" (?:на |(?:в течение )?(?:следующих |следующей |следующие )?)?\{\{1\}\} (мин|минуты)\.", ".");
                }
                result[line[1..split]] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    private static List<SpellText> ReadSpellLibrary(string root, string? source, IReadOnlyList<GameSpell> previews,
        IReadOnlyDictionary<string, string> english)
    {
        var russian = ReadSpellStrings(root, "ru");
        var rows = new List<SpellText>();
        var icons = new Dictionary<string, BitmapSource?>();
        BitmapSource? Load(string key)
        {
            if (source is null) return null;
            if (!icons.TryGetValue(key, out var icon)) icons[key] = icon = GameIconLoader.Load(source, key);
            return icon;
        }

        // Entries and aliases come from the installed language tables. A STAR
        // variant can share a local preview without duplicating an active slot.
        const string names = "consumable_name_", effects = "buff_effect_";
        foreach (var key in english.Keys.Union(russian.Keys))
        {
            bool effect = key.StartsWith(effects, StringComparison.Ordinal);
            if (!effect && !key.StartsWith(names, StringComparison.Ordinal)) continue;
            var id = key[(effect ? effects : names).Length..];
            var previewId = id switch
            {
                "height_small_3x_handhold" => "shrink",
                "potion_growth_keychain" => "grow",
                "potion_growth_huge" => "huge",
                "potion_growth_tiny" => "tiny",
                _ => id.Replace("outfit_horn_balloon", "outfit_hat_balloon", StringComparison.Ordinal)
            };
            var preview = effect ? null : previews.FirstOrDefault(x => x.Id == previewId);
            var icon = preview?.Icon ?? (SpellIcon(id) is { } iconKey ? Load(iconKey) : null);
            var title = english.GetValueOrDefault(key) ?? russian[key];
            var description = "consumable_description_" + id;
            var en = effect ? "" : english.GetValueOrDefault(description, "");
            var ru = russian.GetValueOrDefault(key, title);
            // Some Russian names are fragments of the game's "Чары {{1}}" template.
            if (ru.Length > 0 && char.IsLower(ru[0]))
                ru = id is "gravity" or "energy" or "huge" or "peewee" or "tiny" or "tablexmas" or "message_boat"
                    or "wax" or "rainbow" or "table" or "grow" or "glow" or "fireworks"
                    ? russian.GetValueOrDefault("consumable_name", "Чары {{1}}").Replace("{{1}}", ru)
                    : char.ToUpperInvariant(ru[0]) + ru[1..];
            rows.Add(new SpellText(effect ? key : id, ru, title,
                effect ? "" : russian.GetValueOrDefault(description, en), en, effect, icon ?? Load("UiMenuConsumables"),
                icon is null, preview?.Id));
        }
        foreach (var preview in previews.Where(s => !rows.Any(x => x.Id == s.Id)))
            rows.Add(new SpellText(preview.Id, preview.Russian, preview.English, "", "", false, preview.Icon, false, preview.Id));
        return rows;
    }

    // Only use dedicated icons when the game atlas identifies the effect or item.
    private static string? SpellIcon(string id) => id switch
    {
        "bonfire" => "UiMenuBuffBonfire", "gravity" => "UiMenuBuffAntiGravity",
        "butterfly_pastel" => "UiMenuBuffButterfly", "candle_trick" => "UiMenuBuffCandleDuck",
        "currency_trick" => "UiMenuBuffEventCurrencyDuck", "diving" => "UiMenuDiving",
        "dragon_dance" => "UiSocialJoinDragonDance", "ground_trail_star" => "UiMenuBuffFlairStarSmoke",
        "ground_trail_rainbow" => "UiMenuBuffFlairRainbowSmoke", "color_collector" => "UiMenuDyeAutoCollect",
        "relationship_allow_carry" => "UiSocialCarryA", "relationship_allow_princesscarry" => "UiSocialPrincessCarryA",
        "relationship_allow_side_hug" => "UiSocialSideHugA", "relationship_allow_playfight" => "UiSocialPlayfight",
        "relationship_allow_duet_bow_special" => "UiSocialDuetBowA", "relationship_allow_warp" => "UiSocialTeleport",
        "placeablerace_generic" => "UiOutfitPropPlaceableRace", "teaset" => "UiOutfitPropTea",
        "skyballgoals_casualwood" => "UiOutfitPropDOW22SkyBallGoals",
        "outfit_prop_birthdaycake_giant" => "UiOutfitPropBirthdayCakeL",
        "outfit_prop_bluebird_swing" => "UiOutfitPropSwing",
        "teleport_oreo" or "timeline_oreo" => "UiMenuOreoPlayground",
        "teleport_nature_turtle" or "timeline_nature_turtle" => "UiMenuBuffSeaTurtle",
        _ when id.StartsWith("teleport_", StringComparison.Ordinal) => "UiSocialTeleport",
        "cat_curse" => "UiMenuBuffCatCurse", "crab_curse" or "crab_curse_starpin" => "UiMenuBuffCrabCurse",
        "crab_rock_trick" => "UiMenuBuffCrabRock", "dark_creature_curse" => "UiMenuBuffKrillCurse",
        "energy" => "UiMenuBuffFastCharge", "energy_potion" => "UiMenuBuffFullCharge", "wax" => "UiMenuBuffDoubleWax",
        "hairtint" or "hairtint_rainbow" => "UiMenuBuffHairTint", "dnd" => "UiMenuDND",
        "memory_candle" => "UiMenuBuffSharedMemory", "sharedspace_candle" => "UiMenuBuffSharedSpace",
        "message_boat" => "UiMenuBuffBoat", "message_crane" => "UiMenuBuffCraneBoat",
        "message_gondola" => "UiMenuBuffGondola", "message_lantern" => "UiMenuBuffLanternBoat",
        "message_rose" => "UiMenuBuffRoseBoat", "rainbow" or "rainbow_handhold" => "UiMenuBuffRainbow",
        "trail" or "trail_bicolor" or "trail_rainbow" => "UiMenuBuffTrail",
        "resize_potion" => "UiMenuBuffRerollHeight", "repellant_krill" => "UiMenuBuffKrillRepellent",
        "rabbit_form" or "rabbit_form_pin" => "UiMenuBuffRabbitForm", "penguin_form" => "UiMenuBuffPenguin",
        "shout_manta" => "UiEmoteCallManta", "shout_jelly" => "UiEmoteCallJellyfish", "shout_crab" => "UiEmoteCallCrab",
        "beachball" => "UiOutfitPropBeachBall", "swing" => "UiOutfitPropSwing", "seesaw" => "UiOutfitPropSeesaw",
        "pinwheel" => "UiOutfitPropPinwheel", "tablexmas" => "UiOutfitPropChairXmas",
        "fireworks" => "UiOutfitPropFireworks", "firework_crab" => "UiOutfitPropDOL23CrabFireworks",
        "firework_manta" => "UiOutfitPropDOL23MantaFireworks", "firework_jelly" => "UiOutfitPropDOL23JellyFireworks",
        "birthdaycake_small" => "UiOutfitPropBirthdayCakeS", "birthdaycake_medium" => "UiOutfitPropBirthdayCakeM",
        "birthdaycake_large" => "UiOutfitPropBirthdayCakeL",
        _ => null
    };
}
