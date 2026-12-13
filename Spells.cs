using System.Windows.Media.Imaging;

namespace SkyCharacterStudio;

internal readonly record struct AvatarSize(double Scale, double Height)
{
    public static readonly AvatarSize Normal = new(1, 0);
    // NpcDefs.test_chibi. Height adjusts the torso independently of overall scale.
    public static readonly AvatarSize Chibi = new(0.8, -2);
}

internal enum SpellSlot { Height, Size, Appearance, Body, Hat, Prop, Cape, Voice }

internal sealed record GameSpell(string Id, SpellSlot Slot, string Russian, string English,
    BitmapSource Icon, WardrobeEntry? Item = null, string? Voice = null);

public sealed record SpellTile(string Id, string Title, BitmapSource Icon, bool Active);
public sealed record SpellSection(string Title, IReadOnlyList<SpellTile> Entries);

public sealed partial class MainViewModel
{
    internal const int SpellLimit = 5;
    private readonly List<GameSpell> _spells = [];
    private readonly List<GameSpell> _activeSpells = [];
    private string _spellMessage = "";
    private bool Russian => SelectedLanguage == "Русский";
    private SpellTile Tile(GameSpell spell) => new(spell.Id, Russian ? spell.Russian : spell.English,
        spell.Icon, _activeSpells.Contains(spell));

    public string SpellMessage { get => _spellMessage; private set => Set(ref _spellMessage, value); }
    public bool HasSpells => _activeSpells.Count != 0;
    public string SpellCount => $"{_activeSpells.Count}/{SpellLimit}";
    public IReadOnlyList<SpellTile> ActiveSpells => _activeSpells.Select(Tile).ToArray();
    public IEnumerable<SpellSection> SpellCatalog => _spells.GroupBy(s => s.Slot switch
    {
        SpellSlot.Height or SpellSlot.Size => Russian ? "Рост" : "Height",
        SpellSlot.Hat or SpellSlot.Prop => Russian ? "Предметы" : "Items",
        SpellSlot.Appearance or SpellSlot.Body => Russian ? "Облик" : "Appearance",
        SpellSlot.Cape => Russian ? "Визуальные эффекты" : "Visual effects",
        _ => Russian ? "Голос" : "Voice"
    }).Select(g => new SpellSection(g.Key, g.Select(Tile).ToArray()));

    private static List<GameSpell> ReadSpells(IReadOnlyDictionary<string, string> strings, string? source, IReadOnlyList<WardrobeEntry> items,
        IReadOnlyList<GameVoice> voices)
    {
        var spells = new List<GameSpell>();
        if (source is null) return spells;
        void Add(string id, SpellSlot slot, string ru, string en, string icon, string? outfit = null)
        {
            var item = outfit is null ? null : items.FirstOrDefault(x => x.Name == "CharSkyKid_" + outfit);
            if (outfit is not null && item?.MeshPath is null) return;
            if (slot is not (SpellSlot.Appearance or SpellSlot.Body) && !strings.ContainsKey("consumable_name_" + id)) return;
            if (GameIconLoader.Load(source, icon) is { } bitmap)
                spells.Add(new GameSpell(id, slot, ru, en, bitmap, item));
        }

        Add("shrink", SpellSlot.Height, "Чиби", "Chibi", "UiMenuBuffChibi");
        Add("grow", SpellSlot.Height, "Максимальный рост", "Maximum height", "UiMenuBuffGrow");
        Add("huge", SpellSlot.Size, "Гигант", "Huge", "UiMenuBuffHuge");
        Add("tiny", SpellSlot.Size, "Крошка", "Tiny", "UiMenuBuffTiny");
        if (strings.ContainsKey("consumable_name_shout_manatee_keychain")
            && voices.FirstOrDefault(v => v.Id == "manatee" && v.Available) is { Icon: { } callIcon })
            spells.Add(new GameSpell("shout_manatee_keychain", SpellSlot.Voice, "Голос ламантина", "Manatee call",
                callIcon, Voice: "manatee"));
        Add("outfit_wing_none", SpellSlot.Cape, "Невидимый плащ", "Invisible cape", "UiOutfitCapeNone");
        Add("snowman_head", SpellSlot.Appearance, "Голова снеговика", "Snowman head",
            "UiMenuBuffDOW22SnowmanHead", "Hair_Snowman");
        Add("snowman_body", SpellSlot.Body, "Тело снеговика", "Snowman body",
            "UiMenuBuffDOW22SnowmanBody", "Body_Snowman");
        Add("outfit_prop_cannon_pin", SpellSlot.Prop, "Пушка за спиной", "Cannon on back",
            "UiOutfitPropCannon", "Prop_Cannon_Pin");
        foreach (var (suffix, ru, en) in new[] {
            ("Crab", "Краб", "Crab"), ("Manta", "Манта", "Manta"), ("Crown", "Корона", "Crown"),
            ("Jellyfish", "Медуза", "Jellyfish"), ("Krill", "Тёмный дракон", "Dark dragon") })
        {
            var key = "Horn_Balloon" + suffix;
            var hat = items.FirstOrDefault(x => x.Name == "CharSkyKid_" + key);
            if (hat is not null) Add("outfit_hat_balloon" + suffix.ToLowerInvariant(), SpellSlot.Hat,
                "Шарики · " + ru, en + " balloon hat", hat.Definition.Icon, key);
        }
        return spells;
    }

    private void RefreshSpells()
    {
        OnPropertyChanged(nameof(ActiveSpells));
        OnPropertyChanged(nameof(SpellCatalog));
        OnPropertyChanged(nameof(SpellCount));
        OnPropertyChanged(nameof(HasSpells));
        OnPropertyChanged(nameof(LibraryTitle));
        OnPropertyChanged(nameof(EffectsTitle));
        OnPropertyChanged(nameof(LibraryRows));
    }

    public async Task<bool> ToggleSpellAsync(string id)
    {
        var spell = _spells.FirstOrDefault(s => s.Id == id);
        if (spell is null) return false;
        if (!_activeSpells.Remove(spell))
        {
            if (_activeSpells.Count >= SpellLimit)
            {
                SpellMessage = Russian ? "Уже 5 чар. Снимите одну, чтобы добавить другую." : "Five spells active. Remove one to add another.";
                return false;
            }
            if (_activeSpells.Find(s => s.Slot == spell.Slot) is { } conflict)
            {
                SpellMessage = Russian ? $"Сначала снимите «{conflict.Russian}»." : $"Remove {conflict.English} first.";
                return false;
            }
            _activeSpells.Add(spell);
        }
        await ReapplySpellsAsync(spell.Slot != SpellSlot.Voice);
        return true;
    }

    public async Task ClearSpellsAsync()
    {
        bool updateOutfit = _activeSpells.Any(s => s.Slot != SpellSlot.Voice);
        _activeSpells.Clear();
        await ReapplySpellsAsync(updateOutfit);
    }

    private Task ReapplySpellsAsync(bool updateOutfit)
    {
        SpellMessage = "";
        RefreshSpells();
        RefreshVoices();
        return updateOutfit ? BuildOutfitAsync() : Task.CompletedTask;
    }

    // Work on a snapshot. Equipped items, dyes and the mask restore slot belong to the base look.
    private IEnumerable<WardrobeEntry> PreviewEquipment()
    {
        var slots = new Dictionary<string, WardrobeEntry>(_equippedByType, StringComparer.OrdinalIgnoreCase);
        foreach (var spell in _activeSpells)
        {
            if (spell.Slot == SpellSlot.Cape) slots.Remove("wing");
            if (spell.Item?.Definition is { Type: "body", IsOnesie: true }) slots.Remove("feet");
            if (spell.Item is { } item) slots[item.Definition.Type] = item;
        }
        return slots.Values;
    }

    internal AvatarSize PreviewSize(bool hasChibiMask)
    {
        // The local descriptions distinguish height from size. Non-chibi values
        // are preview proportions, not server-side potion multipliers.
        var body = _activeSpells.Find(s => s.Slot == SpellSlot.Height)?.Id switch
        {
            "grow" => new AvatarSize(1, 1),
            "shrink" => AvatarSize.Chibi,
            _ => hasChibiMask ? AvatarSize.Chibi : AvatarSize.Normal
        };
        var factor = _activeSpells.Find(s => s.Slot == SpellSlot.Size)?.Id switch
        {
            "tiny" => 0.5, "huge" => 1.5, _ => 1.0
        };
        return body with { Scale = body.Scale * factor };
    }
}
