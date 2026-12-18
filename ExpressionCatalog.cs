using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace SkyCharacterStudio;

internal sealed record ExpressionMotion(int Number, SkyClipEntry Main, SkyClipEntry? Intro = null, SkyClipEntry? Exit = null)
{
    public IEnumerable<SkyClipEntry> Parts
    {
        get
        {
            if (Intro is not null) yield return Intro;
            yield return Main;
            if (Exit is not null) yield return Exit;
        }
    }
}

internal sealed record ExpressionItem(string Id, string Category, string Russian, string English, BitmapSource? Icon,
    int MaxLevel, IReadOnlyList<ExpressionMotion> Motions)
{
    public bool Available => Motions.Count > 0;
    public string Label(bool russian) => russian ? Russian : English;
}

// Collectible names identify expressions. Clip names vary with the pack generation.
// Match complete stems and phases so that e.g. wave cannot select armWave or capeWave.
internal static class ExpressionCatalog
{
    internal static List<ExpressionItem> Read(string install, IReadOnlyList<AnimationPackOption> packs)
    {
        var data = Path.Combine(install, "data", "assets", "initial", "Data");
        var defs = Path.Combine(data, "Resources", "CollectibleDefs.json");
        var list = Path.Combine(data, "Meshes", "Bin", "AnimationList.dat");
        if (!File.Exists(defs) || !File.Exists(list) || packs.Count == 0) return [];
        var names = packs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var index = SkyAnimationReader.ReadIndex(File.ReadAllBytes(list), names.Contains)
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(File.ReadAllBytes(defs));
        var result = new List<ExpressionItem>();
        foreach (var item in json.RootElement.EnumerateArray())
        {
            string Field(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            if (item.ValueKind != JsonValueKind.Object || Field("type") != "emote" || Field("name") is not { Length: > 0 } id) continue;
            var max = item.TryGetProperty("max_level", out var n) && n.TryGetInt32(out int levels) ? Math.Clamp(levels, 1, 16) : 1;
            var action = Field("params").Replace("Emote", "", StringComparison.OrdinalIgnoreCase);
            var english = Regex.Replace(action.Length == 0 ? id : action, @"(?<=[a-z])(?=[A-Z])", " ");
            english = char.ToUpperInvariant(english[0]) + english[1..];
            var motions = new List<ExpressionMotion>();
            for (int i = 1; i <= (max + 1) / 2; i++)
                if (Resolve(index, id, action, i) is { } motion) motions.Add(motion);
            var icon = GameIconLoader.Load(packs[0].Path, Field("icon"));
            result.Add(new(id, Field("emote_category"), Labels.GetValueOrDefault(id, english), english, icon, max, motions));
        }
        return result;
    }

    private static ExpressionMotion? Resolve(Dictionary<string, SkyClipEntry> index, string id, string action, int n)
    {
        SkyClipEntry? Get(string name) => index.GetValueOrDefault(name);
        ExpressionMotion? Single(string name) => Get(name) is { } clip ? new(n, clip) : null;
        switch (id)
        {
            case "sit": return Get("sit") is { } sit ? new(n, sit, Get("goSit")) : null;
            case "wave": return Single(n switch { 1 => "waveSmall", 2 => "waveMedium", _ => "waveLarge" });
            case "juggle": return Single(n == 1 ? "JuggleEmote" : "JuggleEmote_4");
            case "shy" when n == 1: return Single("emoteShy");
            case "point" when n == 1: action = "pointForward"; break;
            case "seek": action = "hideSeek"; break;
            case "doze": action = "dozingOff"; break;
            case "frustration": action = "frustrated"; break;
            case "draw": action = "drawing"; break;
            case "mope": action = "mopey"; break;
            case "muscle":
                return Get($"ap21MusclePose{n}") is { } pose ? new(n, pose, Get($"ap21MuscleIntro{n}"), Get($"ap21MusclePose{n}End")) : null;
            case "dance":
                string prefix = n == 1 ? "dancePose" : "dancePoseHuge";
                return Get(prefix + "15") is { } dance ? new(n, dance, Get(prefix + "Intro15")) : null;
            case "slowwalk":
                return Get($"slowWalkLv{n}Idle") is { } idle ? new(n, idle, Get($"slowWalkLv{n}Idle_Enter")) : null;
            case "flag" when n == 2:
                return Get("flagEmotePose1") is { } flag ? new(n, flag, Get("flagEmoteIntro1")) : null;
            case "sparkler" when n == 2: return Single("sparklerPose1Lv2");
        }
        if (action.Length == 0) return null;
        // Never fall back to NPC, silent, cutscene or in-motion versions.
        var suffixes = new[] { "Lv" + n, "lvl" + n, "_" + n, n.ToString(), n == 1 ? "lvl" : null, n == 1 ? "" : null };
        var roots = new[] { action + "Emote", action + "_Emote", action, action + "_" };
        SkyClipEntry? Find(string phase)
        {
            foreach (var suffix in suffixes)
            {
                if (suffix is null) continue;
                foreach (var root in roots)
                {
                    if (suffix == "" && phase == "" && root == action) continue;
                    if ((Get(root + phase + suffix) ?? Get(root + suffix + phase) ??
                         Get(root + suffix + "_" + phase)) is { } entry) return entry;
                }
            }
            return null;
        }
        var loop = Find("Loop");
        if (id == "dizzy" && n == 2) loop ??= Get("dizzyyEmoteLoopLv2");
        if (id == "rhythmicclap") loop ??= Get($"rhythmicClapEmoteLoopLv{n}_1");
        if (loop is not null) return new(n, loop, Find("Enter"), Find("Exit") ?? Find("End"));
        return Find("") is { } main ? new(n, main) : null;
    }

    // Localized name_* in the game names the spirit, not its gesture.
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["sit"]="Сесть", ["point"]="Указать", ["come"]="Иди за мной", ["nothanks"]="Нет, спасибо", ["welcome"]="Добро пожаловать",
        ["nod"]="Кивок", ["tsktsk"]="Погрозить пальцем", ["butterfly"]="Бабочка", ["thumbsup"]="Класс", ["wave"]="Помахать",
        ["laugh"]="Смех", ["yawn"]="Зевнуть", ["wipe"]="Вытереть лоб", ["beacon"]="Собраться вместе", ["kiss"]="Воздушный поцелуй",
        ["gratitude"]="Благодарность", ["bellyscratch"]="Почесать живот", ["chuckle"]="Хихикнуть", ["cold"]="Замёрзнуть", ["seek"]="Прятки",
        ["pout"]="Надуться", ["shy"]="Смущение", ["ohno"]="Потрясение", ["sorry"]="Извиниться", ["cry"]="Плакать",
        ["sarcastic"]="Сарказм", ["shrug"]="Пожать плечами", ["grumpy"]="Недовольство", ["peek"]="Подглядеть", ["eww"]="Отвращение",
        ["facepalm"]="Ладонь к лицу", ["handstand"]="Стойка на руках", ["backflip"]="Сальто назад", ["bow"]="Поклон", ["cheer"]="Ликовать",
        ["joy"]="Радость", ["tripleaxel"]="Тройной аксель", ["celebrate"]="Праздновать", ["loopdance"]="Танец по кругу", ["dance"]="Танец",
        ["juggle"]="Жонглировать", ["crabwalk"]="Походка краба", ["rally"]="Подбодрить", ["spintrick"]="Вращение", ["showdance"]="Танцевальное шоу",
        ["scared"]="Пригнуться", ["die"]="Обморок", ["respect"]="Уважение", ["lookaround"]="Осмотреться", ["salute"]="Отдать честь",
        ["acknowledge"]="Признание", ["kungfu"]="Кунг-фу", ["dontgo"]="Не уходи", ["scare"]="Напугать", ["dustoff"]="Отряхнуться",
        ["chestpound"]="Ударить себя в грудь", ["marching"]="Маршировать", ["force"]="Сила", ["float"]="Парить", ["pray"]="Молитва",
        ["salutation"]="Приветствие", ["shh"]="Тише", ["sparkler"]="Бенгальский огонь", ["think"]="Задуматься", ["doze"]="Дремать",
        ["balance"]="Равновесие", ["deepbreath"]="Глубокий вдох", ["bubbles"]="Пузыри", ["beckon"]="Подозвать", ["gloat"]="Злорадство",
        ["stretch"]="Потянуться", ["sneeze"]="Чихнуть", ["slouch"]="Ссутулиться", ["scheme"]="Замысел", ["voila"]="Вуаля",
        ["pointup"]="Указать вверх", ["wait"]="Подожди", ["evillaugh"]="Злодейский смех", ["ouch"]="Больно", ["anxious"]="Тревога",
        ["headbob"]="Качать головой", ["awww"]="Умиление", ["armwave"]="Взмахи руками", ["raisetheroof"]="Руки вверх", ["twirl"]="Кружиться",
        ["rhythmicclap"]="Ритмичные хлопки", ["conduct"]="Дирижировать", ["silentclap"]="Тихие аплодисменты", ["skip"]="Вприпрыжку",
        ["plead"]="Умолять", ["tiptoe"]="Красться", ["grief"]="Скорбь", ["hackysack"]="Сокс", ["roll"]="Перекат", ["mope"]="Хандрить",
        ["pullup"]="Подтянуться", ["jollydance"]="Весёлый танец", ["windpose"]="Поза на ветру", ["penguindance"]="Танец пингвина",
        ["whistle"]="Свист", ["muscle"]="Показать мышцы", ["floatdance"]="Танец в воздухе", ["reading"]="Читать", ["cartwheel"]="Колесо",
        ["hearthands"]="Сердце руками", ["hypedance"]="Зажигательный танец", ["cough"]="Кашель", ["amazed"]="Восторг", ["flag"]="Флажки",
        ["airplanearms"]="Самолётик", ["jellydance"]="Танец медузы", ["dizzy"]="Головокружение", ["cuteclap"]="Милые хлопки",
        ["approve"]="Одобрить", ["breakdance"]="Брейк-данс", ["balltrick"]="Трюк с мячом", ["write"]="Писать", ["frustration"]="Досада",
        ["slowwalk"]="Медленная прогулка", ["bask"]="Греться", ["draw"]="Рисовать", ["wallow"]="Валяться", ["hesitate"]="Сомнение",
        ["showoff"]="Хвастаться", ["armwrestle"]="Армрестлинг"
    };
}
