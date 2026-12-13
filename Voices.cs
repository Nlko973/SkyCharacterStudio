using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using NAudio.Wave;

namespace SkyCharacterStudio;

internal sealed record GameVoice(string Id, string Russian, string English, BitmapSource? Icon,
    IReadOnlyList<VoiceSample> Samples, string Bank)
{
    public int NextSample { get; set; }
    public bool Unreadable { get; set; }
    public bool Available => !Unreadable && Samples.Count > 0;
}

public sealed record VoiceTile(string Id, string Title, BitmapSource? Icon, bool Selected, bool Available, string Detail);

public sealed partial class MainViewModel
{
    private IReadOnlyList<GameVoice> _voices = [];
    private string? _selectedVoiceId;
    private string _playbackText = "";
    private WaveOutEvent? _output;
    private RawSourceWaveStream? _input;

    public string? SelectedVoiceId => _selectedVoiceId;
    public string? EffectiveVoiceId => _activeSpells.Find(s => s.Slot == SpellSlot.Voice)?.Voice ?? _selectedVoiceId;
    public bool VoiceOverridden => _activeSpells.Any(s => s.Slot == SpellSlot.Voice);
    public string EffectiveVoiceName => VoiceName(_voices.FirstOrDefault(v => v.Id == EffectiveVoiceId));
    public bool CanPlayVoice => _voices.Any(v => v.Id == EffectiveVoiceId && v.Available);
    public string PlaybackText { get => _playbackText; private set => Set(ref _playbackText, value); }
    public bool PlayingVoice => _output is not null;
    public IReadOnlyList<VoiceTile> Voices => _voices.Select(v => new VoiceTile(v.Id, VoiceName(v), v.Icon,
        v.Id == SelectedVoiceId, v.Available, v.Available
            ? (Russian ? $"Образцов · {v.Samples.Count}" : $"Samples · {v.Samples.Count}")
            : (Russian ? $"Нет образцов · {v.Bank}" : $"Samples unavailable · {v.Bank}"))).ToArray();

    private string VoiceName(GameVoice? voice) => voice is null ? "—" : Russian ? voice.Russian : voice.English;

    private static List<GameVoice> ReadVoices(string root, string? source)
    {
        var data = Path.Combine(root, "data", "assets", "initial", "Data");
        var bankDir = Path.Combine(data, "Audio", "Fmod", "fmodswitch");
        var voices = new List<GameVoice>();
        var banks = new Dictionary<string, List<VoiceSample>>();
        try
        {
            using var file = File.OpenRead(Path.Combine(data, "Resources", "CollectibleDefs.json"));
            using var defs = JsonDocument.Parse(file);
            foreach (var def in defs.RootElement.EnumerateArray())
            {
                string? Field(string key) => def.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                if (def.ValueKind != JsonValueKind.Object || Field("type") != "voice" || Field("event") != "SetVoice"
                    || Field("name") is not { Length: > 0 } id || Field("params") is not { Length: > 0 } call) continue;
                var icon = Field("icon") ?? "";
                var (ru, en) = id switch
                {
                    "skykid" => ("Дитя Света", "Sky Kid"), "bird" => ("Птица", "Bird"),
                    "whale" => ("Кит", "Whale"), "manta" => ("Манта", "Manta"),
                    "ghost" => ("Призрачная манта", "Ghost manta"), "crabvoice" => ("Краб", "Crab"),
                    "jelly" => ("Медуза", "Jellyfish"), "babymanta" => ("Малыш манты", "Baby manta"),
                    "nightbird" => ("Ночная птица", "Night bird"), "bluebird" => ("Синяя птица", "Bluebird"),
                    "manatee" => ("Ламантин", "Manatee"), "lighthorn" => ("Колокольщик", "Lighthorn"),
                    _ => (id, id)
                };
                var bank = call == "skykid" ? "SFX_Common_Initial.assets.bank" : "SFX_Shout.assets.bank";
                if (!banks.TryGetValue(bank, out var index))
                {
                    try { index = VoiceSample.Index(Path.Combine(bankDir, bank)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    { index = []; }
                    banks.Add(bank, index);
                }
                var prefix = call == "skykid" ? "ShoutDefault" : "Shout" + call + "Collectible";
                var samples = index.Where(x => x.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
                voices.Add(new GameVoice(id, ru, en, source is null ? null : GameIconLoader.Load(source, icon), samples, bank));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return []; }
        return voices;
    }

    private void LoadVoices(List<GameVoice> voices)
    {
        StopVoice();
        _voices = voices;
        if (!voices.Any(v => v.Id == _selectedVoiceId && v.Available))
            _selectedVoiceId = voices.FirstOrDefault(v => v.Available)?.Id;
        RefreshVoices();
    }

    private void RefreshVoices()
    {
        OnPropertyChanged(nameof(Voices));
        OnPropertyChanged(nameof(SelectedVoiceId));
        OnPropertyChanged(nameof(EffectiveVoiceId));
        OnPropertyChanged(nameof(EffectiveVoiceName));
        OnPropertyChanged(nameof(VoiceOverridden));
        OnPropertyChanged(nameof(CanPlayVoice));
    }

    public void SelectVoice(string id)
    {
        if (!_voices.Any(v => v.Id == id && v.Available)) return;
        _selectedVoiceId = id;
        RefreshVoices();
    }

    public void StopVoice()
    {
        var output = _output;
        _output = null;
        output?.Stop();
        output?.Dispose();
        _input?.Dispose();
        _input = null;
        PlaybackText = "";
        OnPropertyChanged(nameof(PlayingVoice));
    }

    public void Listen(string? id)
    {
        if (_voices.FirstOrDefault(v => v.Id == id && v.Available) is not { } voice) return;
        StopVoice();
        int index = voice.NextSample;
        try
        {
            var bytes = voice.Samples[index].Decode();
            _input = new RawSourceWaveStream(new MemoryStream(bytes, writable: false), new WaveFormat(VoiceSample.Rate, 16, 2));
            var output = _output = new WaveOutEvent();
            output.PlaybackStopped += (_, e) =>
            {
                // A previous output can report completion after the next preview starts.
                if (!ReferenceEquals(_output, output)) return;
                StopVoice();
                if (e.Exception is not null) PlaybackText = e.Exception.Message;
            };
            output.Init(_input);
            output.Play();
            voice.NextSample = (index + 1) % voice.Samples.Count;
            PlaybackText = $"{VoiceName(voice)} · {index + 1}/{voice.Samples.Count}";
            OnPropertyChanged(nameof(PlayingVoice));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StopVoice();
            foreach (var missing in _voices.Where(v => v.Bank == voice.Bank)) missing.Unreadable = true;
            _spells.RemoveAll(s => s.Voice is not null && !_voices.Any(v => v.Id == s.Voice && v.Available));
            _activeSpells.RemoveAll(s => s.Slot == SpellSlot.Voice && !_spells.Contains(s));
            RefreshSpells();
            RefreshVoices();
            PlaybackText = (Russian ? "Банк недоступен. " : "Bank unavailable. ") + voice.Bank;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NAudio.MmException)
        {
            StopVoice();
            PlaybackText = (Russian ? "Не удалось воспроизвести. " : "Playback failed. ") + ex.Message;
        }
    }
}
