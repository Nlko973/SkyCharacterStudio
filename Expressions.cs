using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkyCharacterStudio;

internal sealed record ExpressionCard(ExpressionItem Item, string Title, string Tip, bool Selected, bool Favorite);

public partial class MainWindow
{
    private static readonly string[] ExpressionGroups = ["", "favorites", "gesture", "cheerful", "somber", "performance", "dance", "group"];
    private readonly string _expressionFavoritesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCharacterStudio", "expression-favorites.json");
    private Dictionary<string, int> _expressionFavorites = new();
    private List<ExpressionItem>? _expressions;
    private ExpressionItem? _expression;
    private ExpressionMotion? _motion;
    private SkyClipEntry? _phase;
    private int _catalogRequest;
    private bool _changingPhase;
    private bool ExpressionRussian => _viewModel.SelectedLanguage != "English";
    private string Local(string ru, string en) => ExpressionRussian ? ru : en;

    private void CatalogTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == CatalogTabs && ExpressionsTab?.IsSelected == true && _expressions is null)
            _ = LoadExpressionsAsync();
    }

    private async Task LoadExpressionsAsync()
    {
        if (AnimationPackBox.ItemsSource is not IReadOnlyList<AnimationPackOption> packs) return;
        int request = ++_catalogRequest;
        var root = _viewModel.InstallPath;
        ExpressionInfo.Text = Local("Читаю каталог…", "Loading emotes…");
        try
        {
            var entries = await Task.Run(() => ExpressionCatalog.Read(root, packs));
            if (request != _catalogRequest) return;
            _expressions = entries;
            try
            {
                if (File.Exists(_expressionFavoritesPath))
                    _expressionFavorites = JsonSerializer.Deserialize<Dictionary<string, int>>(
                        File.ReadAllText(_expressionFavoritesPath)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _expressionFavorites = new();
            }
            RefreshExpressionLabels();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OverflowException)
        {
            if (request == _catalogRequest) ExpressionInfo.Text = ex.Message;
        }
    }

    private void ResetExpressions()
    {
        _catalogRequest++;
        ClearExpressionPlayback();
        _handAssets.Clear();
        _expressions = null;
        _expression = null;
        _motion = null;
        ExpressionGrid.ItemsSource = null;
        ExpressionLevels.Children.Clear();
        ExpressionFavorite.IsEnabled = false;
        ExpressionFavorite.Content = "☆";
        ExpressionTitle.Text = _viewModel.UiText["expression_pick"];
        ExpressionInfo.Text = _viewModel.UiText["expression_help"];
        if (ExpressionsTab.IsSelected) _ = LoadExpressionsAsync();
    }

    private void RefreshExpressionLabels()
    {
        if (_expressions is null) return;
        int old = Math.Max(0, ExpressionCategory.SelectedIndex);
        ExpressionCategory.ItemsSource = ExpressionRussian
            ? new[] { "Все эмоции", "Избранное", "Жесты", "Радость", "Грусть", "Выступления", "Танцы", "Вместе" }
            : new[] { "All emotes", "Favorites", "Gestures", "Cheerful", "Somber", "Performance", "Dance", "Group" };
        ExpressionCategory.SelectedIndex = old;
        ExpressionTitle.Text = _expression?.Label(ExpressionRussian) ?? _viewModel.UiText["expression_pick"];
        ExpressionInfo.Text = _viewModel.UiText["expression_help"];
        UpdateExpressionHeader();
        FilterExpressions();
    }

    private void ExpressionFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_expressions is null || ExpressionCategory.SelectedIndex < 0) return;
        FilterExpressions();
        ExpressionScroll.ScrollToTop();
    }

    private void FilterExpressions()
    {
        if (_expressions is null) return;
        string group = ExpressionGroups[Math.Max(0, ExpressionCategory.SelectedIndex)];
        string query = ExpressionSearch.Text.Trim();
        var cards = new List<ExpressionCard>();
        foreach (var item in _expressions)
        {
            bool favorite = _expressionFavorites.ContainsKey(item.Id);
            if (group == "favorites" ? !favorite : group.Length > 0 && item.Category != group) continue;
            if (query.Length > 0 && !new[] { item.Id, item.Russian, item.English }.Any(x =>
                x.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
            string title = item.Label(ExpressionRussian);
            string tip = title + " · " + item.Id;
            if (!item.Available) tip += Local("\nСамостоятельный клип не найден.", "\nNo standalone clip found.");
            cards.Add(new(item, title, tip, item == _expression, favorite));
        }
        ExpressionGrid.ItemsSource = cards;
        ExpressionCount.Text = $"{cards.Count} / {_expressions.Count}";
        ExpressionEmpty.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExpressionEmpty.Text = _expressions.Count == 0 ? Local("Проверьте папку игры и AnimationList.dat.", "Check the game folder and AnimationList.dat.")
            : group == "favorites" && query.Length == 0 ? Local("Выберите эмоцию и нажмите ☆.", "Select an emote and press ☆.")
            : Local("Эмоции не найдены.", "No emotes found.");
    }

    private void ExpressionFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_expression is not { } item || _motion is null) return;
        if (_expressionFavorites.GetValueOrDefault(item.Id) == _motion.Number) _expressionFavorites.Remove(item.Id);
        else
        {
            if (_expressionFavorites.Count >= 8 && !_expressionFavorites.ContainsKey(item.Id))
            {
                ExpressionInfo.Text = Local("В избранном уже 8 эмоций. Сначала снимите одну звезду.", "Eight favorites saved. Remove a star first.");
                return;
            }
            _expressionFavorites[item.Id] = _motion.Number;
        }
        UpdateExpressionHeader();
        FilterExpressions();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_expressionFavoritesPath)!);
            File.WriteAllText(_expressionFavoritesPath, JsonSerializer.Serialize(_expressionFavorites));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExpressionInfo.Text = Local("Избранное сохранено только до закрытия.", "Favorites saved for this session only.");
        }
    }

    private void UpdateExpressionHeader()
    {
        if (_expression is not { } item || _motion is not { } motion) return;
        ExpressionTitle.Text = item.Label(ExpressionRussian);
        ExpressionTitle.ToolTip = ExpressionTitle.Text;
        ExpressionFavorite.IsEnabled = true;
        bool saved = _expressionFavorites.GetValueOrDefault(item.Id) == motion.Number;
        ExpressionFavorite.Content = saved ? "★" : "☆";
        ExpressionFavorite.SetResourceReference(ForegroundProperty, saved ? "Accent" : "TextPrimary");
        ExpressionLevels.Children.Clear();
        ExpressionLevels.Visibility = Visibility.Visible;
        ExpressionLevels.Children.Add(new TextBlock
        {
            Text = _viewModel.UiText["expression_level"], VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0), FontSize = 11
        });
        // Most pairs of game levels share one authored motion. Do not list
        // their FX-only difference as two different skeleton animations.
        for (int i = 1; i <= (item.MaxLevel + 1) / 2; i++)
        {
            var variant = item.Motions.FirstOrDefault(m => m.Number == i);
            var button = new Button
            {
                Tag = variant, Content = i * 2 <= item.MaxLevel ? $"{i * 2 - 1}–{i * 2}" : (i * 2 - 1).ToString(),
                Width = 45, Padding = new Thickness(1, 4, 1, 4), Margin = new Thickness(0, 0, 4, 0),
                IsEnabled = variant != null, ToolTip = variant?.Main.Name ?? Local("Клип отсутствует", "Clip unavailable")
            };
            ToolTipService.SetShowOnDisabled(button, true);
            button.SetResourceReference(BackgroundProperty, variant == motion ? "Accent" : "Canvas");
            button.Click += ExpressionLevel_Click;
            ExpressionLevels.Children.Add(button);
        }
        var effects = motion.Parts.SelectMany(c => c.Effects).Select(e => e.Name).Distinct().ToArray();
        ExpressionInfo.ToolTip = string.Join("\n", motion.Parts.Select(c => c.Name).Concat(effects));
        ExpressionInfo.Text = effects.Length == 0 ? motion.Main.Name
            : Local("Движение без частиц", "Motion only, particles unavailable");
    }

    private async void Expression_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ExpressionCard card } || !card.Item.Available) return;
        var item = card.Item;
        var preferred = item == _expression ? _motion?.Number : _expressionFavorites.GetValueOrDefault(item.Id);
        await PlayExpressionAsync(item, item.Motions.FirstOrDefault(m => m.Number == preferred) ?? item.Motions[0]);
    }

    private async void ExpressionLevel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ExpressionMotion motion } && _expression is { } item)
            await PlayExpressionAsync(item, motion);
    }

    private async Task PlayExpressionAsync(ExpressionItem item, ExpressionMotion motion)
    {
        if (AnimationPackBox.ItemsSource is not IEnumerable<AnimationPackOption> packs ||
            packs.FirstOrDefault(p => p.Name == motion.Main.Pack) is not { } pack) return;
        ClearExpressionPlayback();
        _isPosePlaying = false;
        _expression = item;
        _motion = motion;
        UpdateExpressionHeader();
        FilterExpressions();
        if (!ReferenceEquals(AnimationPackBox.SelectedItem, pack) || _animationSegments.Count == 0)
        {
            _loadingAnimationPacks = true;
            try { AnimationPackBox.SelectedItem = pack; }
            finally { _loadingAnimationPacks = false; }
            var loading = LoadAnimationPackAsync(pack);
            int revision = _animationLoadRevision;
            ExpressionInfo.Text = Local("Загрузка движения…", "Loading motion…");
            await loading;
            if (revision != _animationLoadRevision || _motion != motion) return;
            UpdateExpressionHeader();
        }
        AnimationSearchBox.Clear();
        AnimationCategoryBox.SelectedIndex = 0;
        var first = motion.Intro is { } intro && intro.Pack == pack.Name ? intro : motion.Main;
        if (!StartExpressionPhase(first))
            ExpressionInfo.Text = Local("Клип недоступен. Проверьте образ и файлы игры.", "Clip unavailable. Check your outfit and game files.");
    }

    private bool StartExpressionPhase(SkyClipEntry entry)
    {
        var option = _animationSegments.FirstOrDefault(x => x.Clip.StartFrame == entry.Start - 1 && x.Clip.EndFrame == entry.End - 1);
        if (option is null || !CanAnimate(option.Clip)) return false;
        _phase = entry;
        SetHandProps();
        _changingPhase = true;
        try
        {
            if (ReferenceEquals(AnimationSegmentBox.SelectedItem, option)) UpdateSelectedAnimationSegment();
            else AnimationSegmentBox.SelectedItem = option;
        }
        finally { _changingPhase = false; }
        _isPosePlaying = option.Clip.FrameCount > 1;
        SetPlaybackStart(0);
        ExpressionTransport.Visibility = Visibility.Visible;
        ExpressionPlay.IsEnabled = _isPosePlaying;
        UpdateAnimationControlText();
        return true;
    }

    private bool ChangeExpressionPhase(SkyAnimationClip clip, double elapsed)
    {
        if (_phase is null || _motion is null || _phase == _motion.Main) return false;
        if (_playbackStartFrame + elapsed * SkyAnimationClip.FramesPerSecond * clip.SpeedMultiplier < clip.FrameCount) return false;
        if (_phase == _motion.Intro && StartExpressionPhase(_motion.Main)) return true;
        EndExpression();
        return true;
    }

    private void ClearExpressionPlayback()
    {
        ClearHandProps();
        _phase = null;
        if (ExpressionTransport is not null) ExpressionTransport.Visibility = Visibility.Collapsed;
    }

    private void ExpressionPlay_Click(object sender, RoutedEventArgs e) => AnimationPlay_Click(sender, e);

    private void ExpressionEnd_Click(object sender, RoutedEventArgs e)
    {
        if (_motion?.Exit is { } exit && _phase != exit && StartExpressionPhase(exit)) return;
        EndExpression();
    }

    private void EndExpression()
    {
        ClearExpressionPlayback();
        StaticPose_Click(new Button { Tag = "idleStandNeutral|idleStand|idleStandWeak" }, new RoutedEventArgs());
    }
}
