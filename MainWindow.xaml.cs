using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SkyModel.Core.Indexing;
using SkyModel.Core.Models;
using SkyModel.Core.Parsing;
using SkyModel.Core.Resources;
using System.Numerics;

namespace SkyCharacterStudio;

internal sealed record AnimationPackOption(string Name, string Path)
{
    public string DisplayName
    {
        get
        {
            const string emotePrefix = "CharKidAnimEmote_";
            if (Name.StartsWith(emotePrefix, StringComparison.OrdinalIgnoreCase))
                return $"Emotes · {Name[emotePrefix.Length..]}";
            const string animationPrefix = "CharKidAnim";
            return Name.StartsWith(animationPrefix, StringComparison.OrdinalIgnoreCase)
                ? $"Animations · {Name[animationPrefix.Length..]}"
                : Name;
        }
    }
}
internal sealed record AnimationSegmentOption(string Name, bool HasCollectible, BitmapSource? Icon, SkyAnimationClip Clip);
internal sealed record BackgroundPresetOption(string Key, string Russian, string English)
{
    public string Label => English;
}
internal sealed record TextureRendererOption(string Key, string Russian, string English);

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private Point _lastMouse;
    private bool _orbiting;
    private ChibiPreview? _chibi;
    private static readonly string SceneBackgroundPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCharacterStudio", "scene-background.txt");
    private static readonly string PhotoFolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCharacterStudio", "photo-folder.txt");
    private string _photoFolder = string.Empty;
    private string _customSceneBackgroundHex = "#00FF00";
    private Color _sceneBackgroundColor = (Color)ColorConverter.ConvertFromString("#191C27");
    private double _yaw = -0.7;
    private double _pitch = 0.15;
    private double _distance = 5;
    private Point3D _target;
    private double _normalCenterY;
    private readonly Dictionary<TranslateTransform, double> _scrollingTextures = [];
    private readonly Stopwatch _animationClock = Stopwatch.StartNew();
    private readonly System.Windows.Threading.DispatcherTimer _animationTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private int _shaderLoadRevision;
    private GameAvatarEffectsManager? _gameEffectsManager;
    private readonly HashSet<WardrobeEntry> _dyeObservedItems = [];
    private readonly List<(OutfitPreviewPart Part, GameAvatarMaterialCore Material)> _avatarMaterials = [];
    private readonly List<(OutfitPreviewPart Part, GeometryModel3D Model)> _texturedParts = [];
    private readonly List<AnimatedMeshBinding> _animatedMeshes = [];
    private readonly List<AnimatedPropBinding> _animatedProps = [];
    private readonly List<AnimatedAvatarBinding> _animatedAvatars = [];
    private List<AnimationSegmentOption> _animationSegments = [];
    private bool _updatingAnimationSegmentFilter;
    private SkyAnimationClip? _activeAnimation;
    private bool _isPosePlaying;
    private bool _advancingPose;
    private double _playbackStartTime;
    private int _playbackStartFrame;
    private bool _loadingAnimationPacks;
    private int _animationLoadRevision;

    public MainWindow()
    {
        InitializeComponent();
        var avatarScale = GameAvatarGeometryAdapter.MeshToWorldScale;
        GameShaderMeshVisual.Transform = new ScaleTransform3D(avatarScale, avatarScale, avatarScale);
        GameShaderCamera.NearPlaneDistance *= avatarScale;
        GameShaderCamera.FarPlaneDistance *= avatarScale;
        SceneLayer.SizeChanged += (_, _) => UpdateGameShaderCamera();
        DataContext = _viewModel;
        ApplyTheme(_viewModel.SelectedTheme);
        LoadSceneBackground();
        LoadPhotoFolder();
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        GameShaderViewport.RenderExceptionOccurred += (_, args) =>
            Dispatcher.BeginInvoke(() =>
            {
                GameShaderViewport.Visibility = Visibility.Collapsed;
                Viewport.Visibility = Visibility.Visible;
                _viewModel.ShaderStatus = $"Direct3D Avatar render failed; showing the textured preview instead: {args.Exception.Message}";
            });
        CameraChanged();
        _animationTimer.Tick += (_, _) =>
        {
            var elapsed = _animationClock.Elapsed.TotalSeconds;
            var delta = (float)_animationTimer.Interval.TotalSeconds;
            foreach (var (transform, speed) in _scrollingTextures)
                transform.X = (elapsed * speed) % 1.0;
            if (GameShaderViewport.Visibility == Visibility.Visible && _avatarMaterials.Count > 0)
            {
                var windScroll = GameAvatarMaterialCore.GetWindScrollWithoutSources(elapsed);
                foreach (var (_, material) in _avatarMaterials)
                    material.UpdateAnimatedValues((float)elapsed, delta, windScroll);
                GameShaderViewport.InvalidateRender();
            }
            if (_isPosePlaying && _activeAnimation is { FrameCount: > 1 } clip)
            {
                if (ChangeExpressionPhase(clip, elapsed - _playbackStartTime)) return;
                var next = clip.PlaybackFrame(_playbackStartFrame, elapsed - _playbackStartTime);
                if (next == (int)Math.Round(AnimationFrameSlider.Value)) return;
                _advancingPose = true;
                try { AnimationFrameSlider.Value = next; }
                finally { _advancingPose = false; }
            }
        };
        _animationTimer.Start();
        Closed += (_, _) => _animationTimer.Stop();
        Closed += (_, _) => _viewModel.StopVoice();
        Closed += (_, _) => _gameEffectsManager?.Dispose();
        Loaded += async (_, _) =>
        {
            var path = _viewModel.InstallPath;
            if (!SkyInstallScanner.IsValidInstallLocation(path)
                && await Task.Run(SkyInstallScanner.FindDefaultInstallLocation) is { } discovered
                && _viewModel.InstallPath == path)
                _viewModel.InstallPath = discovered;
            await ScanAsync(_viewModel.InstallPath, quiet: true);
        };
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select Sky: Children of the Light install folder", InitialDirectory = Directory.Exists(_viewModel.InstallPath) ? _viewModel.InstallPath : MainViewModel.DefaultInstall };
        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.InstallPath = dialog.FolderName;
            _viewModel.SaveInstallPath();
            await ScanAsync(dialog.FolderName);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        Window? settingsWindow = null;
        StackPanel? settingsContent = null;
        var language = new ComboBox { ItemsSource = _viewModel.Languages, SelectedItem = _viewModel.SelectedLanguage, MinWidth = 220, Margin = new Thickness(0, 6, 0, 14) };
        var theme = new ComboBox { ItemsSource = _viewModel.ThemeOptions, SelectedItem = _viewModel.SelectedTheme, MinWidth = 220, Margin = new Thickness(0, 6, 0, 14) };
        theme.SelectionChanged += (_, _) => { if (theme.SelectedItem is string value) _viewModel.SelectedTheme = value; };
        var textureRenderer = new ComboBox
        {
            ItemsSource = new[]
            {
                new TextureRendererOption("legacy", "Старый preview (стабильный)", "Legacy preview (stable)"),
                new TextureRendererOption("game-shaders", "Игровые шейдеры (экспериментально)", "Game shaders (experimental)"),
            },
            DisplayMemberPath = _viewModel.SelectedLanguage == "English" ? nameof(TextureRendererOption.English) : nameof(TextureRendererOption.Russian),
            SelectedValuePath = nameof(TextureRendererOption.Key), SelectedValue = _viewModel.TextureRenderMode,
            Tag = "textureRenderer", MinWidth = 320, Margin = new Thickness(0, 6, 0, 4),
        };
        textureRenderer.SelectionChanged += (_, _) =>
        {
            if (textureRenderer.SelectedValue is string value) _viewModel.TextureRenderMode = value;
        };
        var itemIcons = new CheckBox { IsChecked = _viewModel.UseGameItemIcons, Tag = "itemIcons", Margin = new Thickness(0, 2, 0, 12), Foreground = (Brush)Application.Current.Resources["TextPrimary"] };
        itemIcons.Checked += (_, _) => _viewModel.UseGameItemIcons = true;
        itemIcons.Unchecked += (_, _) => _viewModel.UseGameItemIcons = false;
        var background = new ComboBox
        {
            ItemsSource = new[]
            {
                new BackgroundPresetOption("Theme panel", "\u0426\u0432\u0435\u0442 \u0442\u0435\u043c\u044b", "Theme panel"),
                new BackgroundPresetOption("Chroma key green", "\u0425\u0440\u043e\u043c\u0430\u043a\u0435\u0439: \u0437\u0435\u043b\u0451\u043d\u044b\u0439", "Chroma key green"),
                new BackgroundPresetOption("Chroma key blue", "\u0425\u0440\u043e\u043c\u0430\u043a\u0435\u0439: \u0441\u0438\u043d\u0438\u0439", "Chroma key blue"),
                new BackgroundPresetOption("Black", "\u0427\u0451\u0440\u043d\u044b\u0439", "Black"),
                new BackgroundPresetOption("White", "\u0411\u0435\u043b\u044b\u0439", "White"),
                new BackgroundPresetOption("Custom color", "\u0421\u0432\u043e\u0439 \u0446\u0432\u0435\u0442", "Custom color"),
            }, DisplayMemberPath = _viewModel.SelectedLanguage == "English" ? nameof(BackgroundPresetOption.English) : nameof(BackgroundPresetOption.Russian),
            MinWidth = 220, Margin = new Thickness(0, 6, 0, 5)
        };
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is string value) _viewModel.SelectedLanguage = value;
            if (settingsWindow is not null && settingsContent is not null) ApplySettingsLanguage(settingsWindow, settingsContent, background);
        };
        background.SelectedItem = background.Items.Cast<BackgroundPresetOption>().First(option => option.Key == GetSceneBackgroundPreset());
        var backgroundHex = new TextBox { Text = _customSceneBackgroundHex, Margin = new Thickness(0, 3, 0, 12), MinWidth = 130, MaxWidth = 150, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Hex color, for example #00FF00" };
        background.SelectionChanged += (_, _) => ApplySceneBackgroundPreset((background.SelectedItem as BackgroundPresetOption)?.Key, backgroundHex.Text);
        backgroundHex.TextChanged += (_, _) =>
        {
            if ((background.SelectedItem as BackgroundPresetOption)?.Key == "Custom color") ApplySceneBackgroundPreset("Custom color", backgroundHex.Text);
        };
        backgroundHex.Text = _customSceneBackgroundHex;
        var path = new TextBox { Text = _viewModel.InstallPath, Margin = new Thickness(0, 6, 0, 7), MinWidth = 360 };
        var chooseFolder = new Button { Content = "Choose game folder…", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        chooseFolder.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "Select Sky: Children of the Light install folder", InitialDirectory = Directory.Exists(path.Text) ? path.Text : MainViewModel.DefaultInstall };
            if (picker.ShowDialog(this) == true) path.Text = picker.FolderName;
        };
        var scan = new Button { Content = "Save path and scan", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var photoFolder = new TextBlock { Tag = "photoFolderValue", Text = string.IsNullOrWhiteSpace(_photoFolder) ? "Choose on first photo" : _photoFolder, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 7) };
        var changePhotoFolder = new Button { Content = "Change photo folder…", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        changePhotoFolder.Click += (_, _) => { ChangePhotoFolder_Click(this, new RoutedEventArgs()); photoFolder.Text = string.IsNullOrWhiteSpace(_photoFolder) ? "Choose on first photo" : _photoFolder; if (settingsWindow is not null && settingsContent is not null) ApplySettingsLanguage(settingsWindow, settingsContent, background); };
        var exportProfile = new Button { Content = "Export settings and all looks…", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        exportProfile.Click += (_, _) => ExportProfile_Click();
        var importProfile = new Button { Content = "Import settings and all looks…", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        importProfile.Click += async (_, _) => await ImportProfile_ClickAsync();
        var importLook = new Button { Content = "Import one look…", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        importLook.Click += (_, _) => ImportLook_Click();
        settingsWindow = new Window
        {
            Title = "Settings", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, Height = 690, MinWidth = 560, MinHeight = 590, ResizeMode = ResizeMode.CanResize,
            Background = (Brush)Application.Current.Resources["Canvas"], Foreground = (Brush)Application.Current.Resources["TextPrimary"],
            Content = new Border
            {
                Padding = new Thickness(22), Margin = new Thickness(10), CornerRadius = new CornerRadius(17),
                Background = (Brush)Application.Current.Resources["Panel"], BorderBrush = (Brush)Application.Current.Resources["PanelRaised"], BorderThickness = new Thickness(1),
                Child = null
            }
        };
        settingsContent = CreateSettingsContent(language, theme, background, backgroundHex, itemIcons, textureRenderer, path, chooseFolder, scan, photoFolder, changePhotoFolder, exportProfile, importProfile, importLook);
        ((Border)settingsWindow.Content).Child = settingsContent;
        ApplySettingsLanguage(settingsWindow, settingsContent, background);
        scan.Click += async (_, _) =>
        {
            _viewModel.InstallPath = path.Text.Trim();
            try { _viewModel.SaveInstallPath(); await ScanAsync(_viewModel.InstallPath); settingsWindow.Close(); }
            catch (Exception ex) { MessageBox.Show(settingsWindow, ex.Message, "Unable to scan game files", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        settingsWindow.ShowDialog();
    }

    private static StackPanel CreateSettingsContent(ComboBox language, ComboBox theme, ComboBox background, TextBox backgroundHex, CheckBox itemIcons, ComboBox textureRenderer, TextBox path, Button chooseFolder, Button scan, TextBlock photoFolder, Button changePhotoFolder, Button exportProfile, Button importProfile, Button importLook)
    {
        var root = new StackPanel();
        root.Children.Add(new TextBlock { Tag = "title", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = (Brush)Application.Current.Resources["TextPrimary"] });
        root.Children.Add(new TextBlock { Tag = "subtitle", FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextMuted"], Margin = new Thickness(0, 3, 0, 16) });
        var tabs = new TabControl { Style = (Style)Application.Current.Resources["SettingsTabs"], ItemContainerStyle = (Style)Application.Current.Resources["SettingsTabItem"] };
        StackPanel Page() => new() { Margin = new Thickness(7), MinWidth = 460 };
        void Label(StackPanel page, string value) => page.Children.Add(new TextBlock { Tag = value, Foreground = (Brush)Application.Current.Resources["TextMuted"], FontSize = 11, Margin = new Thickness(0, 8, 0, 0) });
        var appearance = Page();
        Label(appearance, "language"); appearance.Children.Add(language);
        Label(appearance, "theme"); appearance.Children.Add(theme);
        Label(appearance, "itemDisplay"); appearance.Children.Add(itemIcons);
        Label(appearance, "textureRendererLabel"); appearance.Children.Add(textureRenderer);
        appearance.Children.Add(new TextBlock { Tag = "textureRendererHint", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["TextMuted"], FontSize = 10, Margin = new Thickness(0, 0, 0, 10) });
        Label(appearance, "background"); appearance.Children.Add(background); appearance.Children.Add(backgroundHex);
        Label(appearance, "photoFolderLabel"); appearance.Children.Add(photoFolder); changePhotoFolder.Tag = "changePhoto"; appearance.Children.Add(changePhotoFolder);
        tabs.Items.Add(new TabItem { Header = "◐  Appearance", Content = appearance });

        var game = Page();
        Label(game, "gamePath"); chooseFolder.Tag = "chooseGame"; scan.Tag = "scanGame"; game.Children.Add(path); game.Children.Add(chooseFolder); game.Children.Add(scan);
        tabs.Items.Add(new TabItem { Header = "◈  Game files", Content = game });

        var profile = Page();
        profile.Children.Add(new TextBlock { Tag = "profileHeading", FontWeight = FontWeights.Bold, Foreground = (Brush)Application.Current.Resources["Accent"] });
        profile.Children.Add(new TextBlock { Tag = "profileDescription", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 10), Foreground = (Brush)Application.Current.Resources["TextMuted"] });
        profile.Children.Add(exportProfile); profile.Children.Add(importProfile); profile.Children.Add(importLook);
        profile.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["PanelRaised"], Margin = new Thickness(0, 18, 0, 12) });
        profile.Children.Add(new TextBlock { Tag = "aboutHeading", FontWeight = FontWeights.Bold, Foreground = (Brush)Application.Current.Resources["Accent"] });
        profile.Children.Add(new TextBlock { Tag = "aboutText", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 3), Foreground = (Brush)Application.Current.Resources["TextMuted"] });
        var github = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("◉  GitHub"))
        {
            NavigateUri = new Uri("https://github.com/Nlko973"),
        };
        github.RequestNavigate += (_, args) => Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
        var githubLine = new TextBlock();
        githubLine.Inlines.Add(github);
        profile.Children.Add(githubLine);
        tabs.Items.Add(new TabItem { Header = "⇄  Profile & About", Content = profile });
        root.Children.Add(tabs);
        return root;
    }

    private void ApplySettingsLanguage(Window window, StackPanel content, ComboBox background)
    {
        var en = _viewModel.SelectedLanguage == "English";
        window.Title = en ? "Settings" : "\u041d\u0430\u0441\u0442\u0440\u0443\u043a\u0438";
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var ru = new Dictionary<string, string>
        {
            ["title"]="\u041d\u0410\u0421\u0422\u0420\u041e\u0419\u041a\u0418", ["subtitle"]="\u041d\u0430\u0441\u0442\u0440\u043e\u0439\u0442\u0435 \u0440\u0435\u0434\u0430\u043a\u0442\u043e\u0440 \u0438 \u0443\u043f\u0440\u0430\u0432\u043b\u044f\u0439\u0442\u0435 \u043f\u0440\u043e\u0444\u0438\u043b\u0435\u043c Sky",
            ["language"]="\u042f\u0437\u044b\u043a", ["theme"]="\u0422\u0435\u043c\u0430", ["background"]="\u0424\u043e\u043d \u0441\u0446\u0435\u043d\u044b", ["photoFolderLabel"]="\u041f\u0430\u043f\u043a\u0430 \u0441\u043d\u0438\u043c\u043a\u043e\u0432 \u0441\u0446\u0435\u043d\u044b", ["photoFolderValue"]=string.IsNullOrWhiteSpace(_photoFolder) ? "\u0412\u044b\u0431\u0435\u0440\u0438\u0442\u0435 \u043f\u0430\u043f\u043a\u0443 \u043f\u0440\u0438 \u043f\u0435\u0440\u0432\u043e\u043c \u0441\u043d\u0438\u043c\u043a\u0435" : _photoFolder,
            ["gamePath"]="\u041f\u0430\u043f\u043a\u0430 Sky: Children of the Light", ["profileHeading"]="\u041f\u0420\u041e\u0424\u0418\u041b\u042c \u0418 \u041e\u0411\u0420\u0410\u0417\u042b",
            ["profileDescription"]="\u042d\u043a\u0441\u043f\u043e\u0440\u0442 \u0438 \u0438\u043c\u043f\u043e\u0440\u0442 \u043d\u0430\u0441\u0442\u0440\u043e\u0435\u043a, \u043a\u043e\u043b\u043b\u0435\u043a\u0446\u0438\u0439 \u0438 \u0441\u043e\u0445\u0440\u0430\u043d\u0451\u043d\u043d\u044b\u0445 \u043e\u0431\u0440\u0430\u0437\u043e\u0432. \u041e\u0431\u0440\u0430\u0437 \u043c\u043e\u0436\u043d\u043e \u043f\u0435\u0440\u0435\u043d\u043e\u0441\u0438\u0442\u044c \u043e\u0442\u0434\u0435\u043b\u044c\u043d\u043e.",
            ["aboutHeading"]="\u041e \u041f\u0420\u041e\u0413\u0420\u0410\u041c\u041c\u0415", ["aboutText"]=$"Sky Character Studio\n\u0420\u0435\u0434\u0430\u043a\u0442\u043e\u0440 \u043f\u0435\u0440\u0441\u043e\u043d\u0430\u0436\u0430 \u0438 \u043e\u0434\u0435\u0436\u0434\u044b \u0434\u043b\u044f Sky: Children of the Light.\n\u0412\u0435\u0440\u0441\u0438\u044f {version}\n\u0420\u0430\u0437\u0440\u0430\u0431\u043e\u0442\u0447\u0438\u043a: Niko",
            ["changePhoto"]="\u0418\u0437\u043c\u0435\u043d\u0438\u0442\u044c \u043f\u0430\u043f\u043a\u0443 \u0441\u043d\u0438\u043c\u043a\u043e\u0432...", ["chooseGame"]="\u0412\u044b\u0431\u0440\u0430\u0442\u044c \u043f\u0430\u043f\u043a\u0443 \u0438\u0433\u0440\u044b...", ["scanGame"]="\u0421\u043e\u0445\u0440\u0430\u043d\u0438\u0442\u044c \u043f\u0443\u0442\u044c \u0438 \u0441\u043a\u0430\u043d\u0438\u0440\u043e\u0432\u0430\u0442\u044c",
            ["exportProfile"]="\u042d\u043a\u0441\u043f\u043e\u0440\u0442 \u043d\u0430\u0441\u0442\u0440\u043e\u0435\u043a \u0438 \u0432\u0441\u0435\u0445 \u043e\u0431\u0440\u0430\u0437\u043e\u0432...", ["importProfile"]="\u0418\u043c\u043f\u043e\u0440\u0442 \u043d\u0430\u0441\u0442\u0440\u043e\u0435\u043a \u0438 \u0432\u0441\u0435\u0445 \u043e\u0431\u0440\u0430\u0437\u043e\u0432...", ["importLook"]="\u0418\u043c\u043f\u043e\u0440\u0442 \u043e\u0434\u043d\u043e\u0433\u043e \u043e\u0431\u0440\u0430\u0437\u0430..."
        };
        var enText = new Dictionary<string, string>
        {
            ["title"]="SETTINGS", ["subtitle"]="Personalize the editor and manage your Sky profile", ["language"]="Language", ["theme"]="Theme", ["background"]="Scene background", ["photoFolderLabel"]="\u041f\u0430\u043f\u043a\u0430 \u0441\u043d\u0438\u043c\u043a\u043e\u0432 \u0441\u0446\u0435\u043d\u044b", ["photoFolderValue"]=string.IsNullOrWhiteSpace(_photoFolder) ? "\u0412\u044b\u0431\u0435\u0440\u0438\u0442\u0435 \u043f\u0430\u043f\u043a\u0443 \u043f\u0440\u0438 \u043f\u0435\u0440\u0432\u043e\u043c \u0441\u043d\u0438\u043c\u043a\u0435" : _photoFolder, ["gamePath"]="Sky: Children of the Light location", ["profileHeading"]="PROFILE & LOOKS", ["profileDescription"]="Export or import application settings, collections, and saved looks. A single look can also be transferred on its own.", ["aboutHeading"]="ABOUT", ["aboutText"]=$"Sky Character Studio\nCharacter and outfit editor for Sky: Children of the Light.\nVersion {version}\nDeveloper: Niko", ["changePhoto"]="Change photo folder...", ["chooseGame"]="Choose game folder...", ["scanGame"]="Save path and scan", ["exportProfile"]="Export settings and all looks...", ["importProfile"]="Import settings and all looks...", ["importLook"]="Import one look..."
        };
        var labels = en ? enText : ru;
        labels["textureRendererLabel"] = en ? "Texture rendering" : "Отображение текстур";
        labels["textureRendererHint"] = en
            ? "Legacy preview is selected by default. Game shaders are experimental; animations keep the legacy renderer to preserve geometry and cape."
            : "По умолчанию выбран старый preview. Игровые шейдеры экспериментальны; в анимациях остаётся старый renderer, чтобы сохранить геометрию и накидку.";
        foreach (var element in Descendants(content))
        {
            if (element.Tag is "itemDisplay")
            {
                if (element is TextBlock displayLabel) displayLabel.Text = en ? "Item display" : "Отображение предметов";
                continue;
            }
            if (element.Tag is "itemIcons" && element is CheckBox gameIcons)
            {
                gameIcons.Content = en ? "Use game icons instead of 3D previews" : "Игровые иконки вместо 3D-моделей";
                continue;
            }
            if (element.Tag is "textureRenderer" && element is ComboBox rendererMode)
            {
                rendererMode.DisplayMemberPath = en ? nameof(TextureRendererOption.English) : nameof(TextureRendererOption.Russian);
                rendererMode.Items.Refresh();
                continue;
            }
            if (element.Tag is not string key || !labels.TryGetValue(key, out var label)) continue;
            if (element is TextBlock textBlock) textBlock.Text = label;
            else if (element is Button button) button.Content = label;
        }
        var tabItems = Descendants(content).OfType<TabItem>().ToArray();
        if (tabItems.Length >= 3)
        {
            tabItems[0].Header = en ? "◌  Appearance" : "\u25cc  \u0412\u043d\u0435\u0448\u043d\u0438\u0439 \u0432\u0438\u0434";
            tabItems[1].Header = en ? "◈  Game files" : "\u25c8  \u0424\u0430\u0439\u043b\u044b \u0438\u0433\u0440\u044b";
            tabItems[2].Header = en ? "↔  Profile & About" : "\u2194  \u041f\u0440\u043e\u0444\u0438\u043b\u044c \u0438 \u043e \u043f\u0440\u043e\u0433\u0440\u0430\u043c\u043c\u0435";
        }
        background.DisplayMemberPath = en ? nameof(BackgroundPresetOption.English) : nameof(BackgroundPresetOption.Russian);
        background.Items.Refresh();
    }
    private static IEnumerable<FrameworkElement> Descendants(DependencyObject parent)
    {
        IEnumerable<DependencyObject> children = parent switch
        {
            Panel panel => panel.Children.Cast<DependencyObject>(),
            ItemsControl items => items.Items.OfType<DependencyObject>(),
            ContentControl control when control.Content is DependencyObject content => [content],
            Decorator decorator when decorator.Child is not null => [decorator.Child],
            _ => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(parent)).Select(index => VisualTreeHelper.GetChild(parent, index)),
        };
        foreach (var child in children)
        {
            if (child is FrameworkElement element) yield return element;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private void LoadSceneBackground()
    {
        try
        {
            if (File.Exists(SceneBackgroundPath))
            {
                var saved = File.ReadAllText(SceneBackgroundPath).Trim();
                if (ColorConverter.ConvertFromString(saved) is Color color)
                {
                    ApplySceneBackground(color);
                    _customSceneBackgroundHex = saved;
                    return;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        ApplySceneBackground((Color)ColorConverter.ConvertFromString("#191C27"));
    }

    private void ApplySceneBackgroundPreset(string? preset, string customHex)
    {
        var hex = preset switch
        {
            "Theme panel" => GetThemePanelColor().ToString(),
            "Chroma key green" => "#00FF00",
            "Chroma key blue" => "#0000FF",
            "Black" => "#000000",
            "White" => "#FFFFFF",
            "Custom color" => customHex,
            _ => null,
        };
        if (hex is null || ColorConverter.ConvertFromString(hex) is not Color color) return;
        if (preset == "Custom color") _customSceneBackgroundHex = hex;
        ApplySceneBackground(color);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SceneBackgroundPath)!);
            File.WriteAllText(SceneBackgroundPath, color.ToString());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ApplySceneBackground(Color color)
    {
        _sceneBackgroundColor = color;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        SceneBorder.Background = brush;
        SceneLayer.Background = brush;
        GameShaderViewport.BackgroundColor = color;
    }

    private string GetSceneBackgroundPreset()
    {
        if (_sceneBackgroundColor == GetThemePanelColor()) return "Theme panel";
        if (_sceneBackgroundColor == Color.FromRgb(0, 255, 0)) return "Chroma key green";
        if (_sceneBackgroundColor == Color.FromRgb(0, 0, 255)) return "Chroma key blue";
        if (_sceneBackgroundColor == Colors.Black) return "Black";
        if (_sceneBackgroundColor == Colors.White) return "White";
        return "Custom color";
    }

    private static Color GetThemePanelColor() => Application.Current.Resources["Panel"] is SolidColorBrush brush
        ? brush.Color
        : Color.FromRgb(25, 28, 39);

    private async void SaveScenePhoto_Click(object sender, RoutedEventArgs e)
    {
        var savePath = string.Empty;
        if (string.IsNullOrWhiteSpace(_photoFolder) || !Directory.Exists(_photoFolder))
        {
            var firstPhotoDialog = new SaveFileDialog { Title = "Choose a folder for scene photos", Filter = "PNG image (*.png)|*.png", DefaultExt = ".png", AddExtension = true, FileName = "SkyCharacterStudio.png" };
            if (firstPhotoDialog.ShowDialog(this) != true) return;
            _photoFolder = Path.GetDirectoryName(firstPhotoDialog.FileName)!;
            savePath = firstPhotoDialog.FileName;
            PersistPhotoFolder();
        }
        else
        {
            savePath = Path.Combine(_photoFolder, $"SkyCharacterStudio_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        }
        try
        {
            await Dispatcher.InvokeAsync(() => { UpdateLayout(); });
            var usingGameRenderer = GameShaderViewport.Visibility == Visibility.Visible;
            FrameworkElement source = usingGameRenderer ? GameShaderViewport : SceneLayer;
            if (source.ActualWidth < 1 || source.ActualHeight < 1) throw new InvalidOperationException("The scene is not ready to capture yet.");
            if (_viewModel.SceneParts.Count == 0) throw new InvalidOperationException("Load a character or item into the scene before saving a photo.");
            BitmapSource bitmap;
            if (usingGameRenderer)
            {
                var host = GameShaderViewport.RenderHost;
                if (host is null || !host.IsRendering)
                    throw new InvalidOperationException("The game renderer is not ready to capture the scene.");
                bitmap = CaptureShaderPhoto(host, (int)Math.Ceiling(source.ActualWidth * 3),
                    (int)Math.Ceiling(source.ActualHeight * 3),
                    () => HelixToolkit.Wpf.SharpDX.ViewportExtensions.RenderBitmap(GameShaderViewport));
            }
            else
            {
                var rendered = new RenderTargetBitmap((int)Math.Ceiling(source.ActualWidth * 3), (int)Math.Ceiling(source.ActualHeight * 3), 288, 288, PixelFormats.Pbgra32);
                var overlays = new FrameworkElement[] { SceneModeBadge, SceneActions, SceneFooterHint, EmptyState };
                var visibility = overlays.Select(element => element.Visibility).ToArray();
                try
                {
                    foreach (var overlay in overlays) overlay.Visibility = Visibility.Collapsed;
                    rendered.Render(SceneLayer);
                }
                finally
                {
                    for (var i = 0; i < overlays.Length; i++) overlays[i].Visibility = visibility[i];
                }
                bitmap = rendered;
            }
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using var output = File.Create(savePath);
            encoder.Save(output);
            _viewModel.ShaderStatus = $"High-resolution scene photo saved: {savePath}";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not save scene photo", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static BitmapSource CaptureShaderPhoto(HelixToolkit.SharpDX.IRenderHost host, int width, int height,
        Func<BitmapSource?> capture)
    {
        // Resize takes logical dimensions, while ActualWidth and ActualHeight are device pixels.
        var originalWidth = (int)Math.Round(host.ActualWidth / host.DpiScale);
        var originalHeight = (int)Math.Round(host.ActualHeight / host.DpiScale);
        try
        {
            host.Resize(width, height);
            return capture() ?? throw new InvalidOperationException("The game renderer could not capture the scene.");
        }
        finally
        {
            host.Resize(originalWidth, originalHeight);
        }
    }

    private void LoadPhotoFolder()
    {
        try { if (File.Exists(PhotoFolderPath)) _photoFolder = File.ReadAllText(PhotoFolderPath).Trim(); }
        catch (IOException) { }
    }

    private void PersistPhotoFolder()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PhotoFolderPath)!);
            File.WriteAllText(PhotoFolderPath, _photoFolder);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ChangePhotoFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose scene photo folder", InitialDirectory = Directory.Exists(_photoFolder) ? _photoFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) };
        if (picker.ShowDialog(this) != true) return;
        _photoFolder = picker.FolderName;
        PersistPhotoFolder();
    }

    private void ExportProfile_Click()
    {
        var dialog = new SaveFileDialog { Title = "Export Sky Character Studio profile", Filter = "Sky Studio profile (*.skyprofile.json)|*.skyprofile.json|JSON file (*.json)|*.json", DefaultExt = ".skyprofile.json", AddExtension = true, FileName = "SkyCharacterStudio.skyprofile.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _viewModel.ExportProfile(dialog.FileName, _sceneBackgroundColor.ToString(), _photoFolder,
                [AmbientIntensitySlider.Value, KeyIntensitySlider.Value, FillIntensitySlider.Value, LightAzimuthSlider.Value, LightElevationSlider.Value]);
            _viewModel.ShaderStatus = "Profile and saved looks exported.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not export profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task ImportProfile_ClickAsync()
    {
        var dialog = new OpenFileDialog { Title = "Import Sky Character Studio profile", Filter = "Sky Studio profile (*.skyprofile.json;*.json)|*.skyprofile.json;*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await _viewModel.ImportProfileAsync(dialog.FileName);
            _photoFolder = _viewModel.ImportedPhotoFolder;
            PersistPhotoFolder();
            if (_viewModel.ImportedLightingValues.Length >= 5)
            {
                AmbientIntensitySlider.Value = _viewModel.ImportedLightingValues[0];
                KeyIntensitySlider.Value = _viewModel.ImportedLightingValues[1];
                FillIntensitySlider.Value = _viewModel.ImportedLightingValues[2];
                LightAzimuthSlider.Value = _viewModel.ImportedLightingValues[3];
                LightElevationSlider.Value = _viewModel.ImportedLightingValues[4];
            }
            if (ColorConverter.ConvertFromString(_viewModel.ImportedSceneBackground) is Color color)
            {
                ApplySceneBackground(color);
                Directory.CreateDirectory(Path.GetDirectoryName(SceneBackgroundPath)!);
                File.WriteAllText(SceneBackgroundPath, color.ToString());
            }
            if (Directory.Exists(_viewModel.InstallPath)) await ScanAsync(_viewModel.InstallPath);
            _viewModel.ShaderStatus = "Profile settings, collections, and saved looks imported.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not import profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ImportLook_Click()
    {
        var dialog = new OpenFileDialog { Title = "Import one saved look", Filter = "Sky look (*.skylook.json)|*.skylook.json|JSON file (*.json)|*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try { _viewModel.ImportLook(dialog.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not import look", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ExportLook_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SavedOutfitEntry look }) return;
        var dialog = new SaveFileDialog { Title = "Export saved look", Filter = "Sky look (*.skylook.json)|*.skylook.json|JSON file (*.json)|*.json", DefaultExt = ".skylook.json", AddExtension = true, FileName = string.Concat(look.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)) + ".skylook.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { _viewModel.ExportLook(dialog.FileName, look); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not export look", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task ScanAsync(string path, bool quiet = false)
    {
        try
        {
            await _viewModel.ScanAsync(path, quiet);
            EmptyState.Visibility = _viewModel.SceneParts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LoadAnimationPacks(path);
        }
        catch (Exception ex)
        {
            if (!quiet)
                MessageBox.Show(this, ex.Message, "Unable to scan game files", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Equip_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.EquipSelectedAsync();
    }

    private async void UnequipItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WardrobeEntry item })
            await _viewModel.UnequipAsync(item);
    }

    private void SelectVoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VoiceTile voice }) _viewModel.SelectVoice(voice.Id);
    }

    private void Listen_Click(object sender, RoutedEventArgs e) =>
        _viewModel.Listen((sender as Button)?.DataContext is VoiceTile voice ? voice.Id : _viewModel.EffectiveVoiceId);

    private void PreviousVoiceSample_Click(object sender, RoutedEventArgs e) => _viewModel.StepVoiceSample(-1);
    private void NextVoiceSample_Click(object sender, RoutedEventArgs e) => _viewModel.StepVoiceSample(1);

    private void StopVoice_Click(object sender, RoutedEventArgs e) => _viewModel.StopVoice();

    private void CopyId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string { Length: > 0 } id }) return;
        try
        {
            Clipboard.SetText(id);
            _viewModel.ReportIdCopy(id);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            _viewModel.ReportIdCopy(null);
        }
    }

    private async void Spell_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SpellTile tile }) await _viewModel.ToggleSpellAsync(tile.Id);
        else if (sender is Button { DataContext: SpellRow { Preview: { } id } }) await _viewModel.ToggleSpellAsync(id);
    }

    private async void ClearSpells_Click(object sender, RoutedEventArgs e) => await _viewModel.ClearSpellsAsync();

    private async void ChibiMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox toggle) return;
        // SceneParts already refreshes both the assembled rig and the shader materials.
        if (_viewModel.SceneParts.Count == 0 || !await _viewModel.SetChibiMaskAsync(toggle.IsChecked == true))
            toggle.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
    }

    private async void ViewSelected_Click(object sender, RoutedEventArgs e) => await _viewModel.ViewSelectedOnlyAsync();

    private void ToggleOwned_Click(object sender, RoutedEventArgs e) => _viewModel.ToggleSelectedOwned();

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e) => _viewModel.ToggleSelectedFavorite();

    private void TagBuiltInShoes_Click(object sender, RoutedEventArgs e) => _viewModel.ToggleSelectedBuiltInShoesTag();

    private async void RandomOwnedOutfit_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.GenerateRandomOutfitAsync(ownedOnly: true);

    private async void RandomCatalogOutfit_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.GenerateRandomOutfitAsync(ownedOnly: false);

    private async void SaveOutfit_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveCurrentOutfitAsync();

    private async void LoadSavedLook_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedOutfitEntry saved })
            await _viewModel.WearSavedOutfitAsync(saved);
    }

    private void DeleteSavedLook_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SavedOutfitEntry saved })
            _viewModel.DeleteSavedOutfit(saved);
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e) => _viewModel.ChangePage(-1);

    private void NextPage_Click(object sender, RoutedEventArgs e) => _viewModel.ChangePage(1);

    private void WardrobeList_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // A click can focus a clipped card. Keep it under the pointer,
        // but allow keyboard navigation to reveal the new focused row.
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice || e.TargetObject is not ListBoxItem card) return;
        var top = card.TranslatePoint(new Point(), CatalogScroll).Y;
        if (top < CatalogScroll.ViewportHeight && top + card.ActualHeight > 0) e.Handled = true;
    }

    private void Panel_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Route the wheel once, even over text fields, dye chips and closed
        // selectors. A dropdown popup keeps its own scroll surface.
        if (e.OriginalSource is Visual source && PresentationSource.FromVisual(source) != PresentationSource.FromVisual(this))
            return;
        var scroll = sender as ScrollViewer ?? CatalogScroll;
        if (scroll.ScrollableHeight <= 0) return;
        var lines = SystemParameters.WheelScrollLines;
        var step = lines < 0 ? scroll.ViewportHeight : 16.0 * lines;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta * step / 120.0);
        e.Handled = true;
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTheme)) ApplyTheme(_viewModel.SelectedTheme);
        if (e.PropertyName == nameof(MainViewModel.SelectedLanguage))
        {
            UpdateAnimationControlText();
            RefreshExpressionLabels();
        }
        if (e.PropertyName == nameof(MainViewModel.TextureRenderMode)) ApplyTextureRenderMode();
        if (e.PropertyName == nameof(MainViewModel.SelectedItem))
        {
            ObserveDyeItems(_viewModel.SceneParts.Select(part => part.DyeSource).Append(_viewModel.SelectedItem));
            _ = PrepareSelectedGameShaderAsync();
        }
        if (e.PropertyName == nameof(MainViewModel.SceneParts))
        {
            if (_viewModel.SceneParts.Count > 0)
            {
                ShowMeshes(_viewModel.SceneParts);
                EmptyState.Visibility = Visibility.Collapsed;
                ObserveDyeItems(_viewModel.SceneParts.Select(part => part.DyeSource));
                _ = PrepareSelectedGameShaderAsync();
            }
            else
            {
                MeshVisual.Content = null;
                _chibi = null;
                _texturedParts.Clear();
                EmptyState.Visibility = Visibility.Visible;
                ObserveDyeItems(_viewModel.SelectedItem is null ? [] : [_viewModel.SelectedItem]);
                _ = PrepareSelectedGameShaderAsync();
            }
        }
    }

    private void ApplyTextureRenderMode()
    {
        Interlocked.Increment(ref _shaderLoadRevision);
        if (!_viewModel.UseExperimentalShaderRenderer)
        {
            GameShaderViewport.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Visible;
            if (_activeAnimation is not null && _viewModel.SceneParts.Count > 0)
                RenderAnimationFrame((int)Math.Round(AnimationFrameSlider.Value));
            _viewModel.ShaderStatus = "Legacy texture preview selected.";
            return;
        }

        _ = PrepareSelectedGameShaderAsync();
    }

    private void ResetDyes_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WardrobeEntry item })
            item.RestoreDyeChoices();
    }

    private void SelectedItemDyeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not WardrobeEntry item ||
            e.PropertyName != nameof(WardrobeEntry.SelectedDyePair)) return;

        foreach (var (part, material) in _avatarMaterials)
        {
            if (!ReferenceEquals(item, part.DyeSource)) continue;
            var values = BuildAvatarDyeValues(item);
            ApplyAvatarShaderOverrides(part.Item, values, existingOnly: true);
            material.UpdateValues(values);
        }

        foreach (var (part, model) in _texturedParts)
        {
            if (!ReferenceEquals(item, part.DyeSource)) continue;
            if (model.Material is MaterialGroup { Children: [DiffuseMaterial { Brush: ImageBrush { RelativeTransform: TranslateTransform scroll } }] })
                _scrollingTextures.Remove(scroll);
            var material = BuildItemMaterial(part);
            model.Material = model.BackMaterial = material;
        }
        if (GameShaderViewport.Visibility == Visibility.Visible)
            GameShaderViewport.InvalidateRender();
    }

    private void LoadAnimationPacks(string installPath)
    {
        Interlocked.Increment(ref _animationLoadRevision);
        _loadingAnimationPacks = true;
        _activeAnimation = null;
        _isPosePlaying = false;
        UpdateAnimationControlText();
        AnimationPlayButton.IsEnabled = false;
        AnimationFrameSlider.IsEnabled = false;
        UpdateAnimationControlText();
        AnimationSegmentBox.ItemsSource = null;
        AnimationSegmentBox.IsEnabled = false;
        _animationSegments = [];
        AnimationSearchBox.Clear();
        try
        {
            var assets = Path.Combine(installPath, "data", "assets");
            var options = Directory.Exists(assets)
                ? Directory.EnumerateFiles(assets, "*.animpack", SearchOption.AllDirectories)
                    .Where(file => Path.GetFileNameWithoutExtension(file).StartsWith("CharKidAnim", StringComparison.OrdinalIgnoreCase))
                    .Select(file => new AnimationPackOption(Path.GetFileNameWithoutExtension(file), file))
                    .OrderByDescending(option => option.Name.Equals("CharKidAnimPlayerAct", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(option => option.Name, StringComparer.OrdinalIgnoreCase).ToList()
                : [];
            AnimationPackBox.ItemsSource = options;
            AnimationPackBox.SelectedItem = options.FirstOrDefault(option => option.Name.Equals("CharKidAnimPlayerAct", StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault();
            AnimationPackBox.IsEnabled = options.Count > 0;
            if (options.Count == 0) _viewModel.ShaderStatus = "No CharKidAnim .animpack files found under the selected game folder.";
        }
        catch (Exception ex)
        {
            _viewModel.ShaderStatus = $"Could not list Sky animation packs: {ex.Message}";
        }
        finally { _loadingAnimationPacks = false; }
        ResetExpressions();
        if (AnimationPackBox.SelectedItem is AnimationPackOption selected) _ = LoadAnimationPackAsync(selected);
    }

    private async void AnimationPack_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAnimationPacks || AnimationPackBox.SelectedItem is not AnimationPackOption selected) return;
        await LoadAnimationPackAsync(selected);
    }

    private async Task LoadAnimationPackAsync(AnimationPackOption selected)
    {
        ClearExpressionPlayback();
        var revision = Interlocked.Increment(ref _animationLoadRevision);
        _activeAnimation = null;
        _isPosePlaying = false;
        _animationSegments = [];
        AnimationPlayButton.IsEnabled = false;
        AnimationFrameSlider.IsEnabled = false;
        AnimationSegmentBox.ItemsSource = null;
        AnimationSegmentBox.IsEnabled = false;
        UpdateAnimationControlText();
        _viewModel.ShaderStatus = $"Loading Sky animation pack {selected.Name}…";
        try
        {
            var animationList = Path.Combine(Path.GetDirectoryName(selected.Path)!, "AnimationList.dat");
            var segments = await Task.Run(() =>
            {
                var clips = SkyAnimationReader.Read(selected.Path, animationList);
                var icons = GameIconLoader.LoadForClips(selected.Path, clips.Select(clip => clip.Name));
                return clips.Select(clip =>
                {
                    var hasCollectible = icons.TryGetValue(clip.Name, out var icon);
                    return new AnimationSegmentOption(clip.Name, hasCollectible, icon, clip);
                }).ToList();
            });
            if (revision != Volatile.Read(ref _animationLoadRevision)) return;
            _animationSegments = segments;
            AnimationSearchBox.Clear();
            ApplyAnimationSegmentFilter(selectFirst: true);
            if (_animationSegments.Count == 0) _viewModel.ShaderStatus = $"{selected.Name} contains no readable animation clips.";
        }
        catch (Exception ex)
        {
            if (revision == Volatile.Read(ref _animationLoadRevision))
                _viewModel.ShaderStatus = $"Could not decode {selected.Name}: {ex.Message}";
        }
    }

    private void AnimationSegment_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingAnimationSegmentFilter) UpdateSelectedAnimationSegment();
    }

    private void UpdateSelectedAnimationSegment()
    {
        if (!_changingPhase) ClearExpressionPlayback();
        if (AnimationSegmentBox.SelectedItem is not AnimationSegmentOption selected)
        {
            _activeAnimation = null;
            _isPosePlaying = false;
            RefreshAnimationAvailability();
            return;
        }
        _activeAnimation = selected.Clip;
        _isPosePlaying = false;
        RefreshAnimationAvailability();
        AnimationFrameSlider.Maximum = Math.Max(0, selected.Clip.FrameCount - 1);
        AnimationFrameSlider.Value = 0;
        RenderAnimationFrame(0);
        var speed = selected.Clip.SpeedMultiplier;
        var rate = speed == 1 ? $"{SkyAnimationClip.FramesPerSecond} FPS" : $"{SkyAnimationClip.FramesPerSecond} FPS × {speed:g}";
        _viewModel.ShaderStatus = $"{selected.Name}: {selected.Clip.Bones.Count} bones · {selected.Clip.FrameCount} frames · {rate}";
    }

    private void AnimationSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyAnimationSegmentFilter();
    private void AnimationCategory_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyAnimationSegmentFilter(selectFirst: true);

    private void ApplyAnimationSegmentFilter(bool selectFirst = false)
    {
        if (AnimationSegmentBox is null) return;
        var selected = AnimationSegmentBox.SelectedItem as AnimationSegmentOption;
        var query = AnimationSearchBox?.Text.Trim() ?? string.Empty;
        var category = AnimationCategoryBox?.SelectedIndex;
        var filtered = _animationSegments.Where(option =>
            (category != 1 || option.HasCollectible) &&
            (category != 2 || !option.HasCollectible) &&
            option.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var next = filtered.FirstOrDefault(option => ReferenceEquals(option, selected));
        if (next is null && selectFirst) next = filtered.FirstOrDefault();
        _updatingAnimationSegmentFilter = true;
        try
        {
            AnimationSegmentBox.ItemsSource = filtered;
            AnimationSegmentBox.SelectedItem = next;
        }
        finally { _updatingAnimationSegmentFilter = false; }
        AnimationSegmentBox.IsEnabled = filtered.Count > 0;
        if (!ReferenceEquals(next, selected)) UpdateSelectedAnimationSegment();
    }

    private async void StaticPose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string poseNames }) return;
        var option = AnimationPackBox.ItemsSource is IEnumerable<AnimationPackOption> packs
            ? packs.FirstOrDefault(pack => pack.Name.Equals("CharKidAnimGroundState", StringComparison.OrdinalIgnoreCase))
            : null;
        if (option is null)
        {
            _viewModel.ShaderStatus = "The Sky ground-state pose pack is not available in the selected game folder.";
            return;
        }

        _loadingAnimationPacks = true;
        AnimationPackBox.SelectedItem = option;
        _loadingAnimationPacks = false;
        var load = LoadAnimationPackAsync(option);
        var revision = Volatile.Read(ref _animationLoadRevision);
        await load;
        if (revision != Volatile.Read(ref _animationLoadRevision)) return;

        var candidates = poseNames.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var clip = candidates.Select(candidate => _animationSegments.FirstOrDefault(segment =>
                segment.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(match => match is not null)
            ?? candidates.Select(candidate => _animationSegments.FirstOrDefault(segment =>
                segment.Name.Contains(candidate, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(match => match is not null);
        if (clip is null)
        {
            _viewModel.ShaderStatus = $"No static ground pose matched: {string.Join(", ", candidates)}.";
            return;
        }

        AnimationSearchBox.Clear();
        if (!AnimationSegmentBox.Items.Contains(clip)) AnimationCategoryBox.SelectedIndex = 0;
        AnimationSegmentBox.SelectedItem = clip;
        _isPosePlaying = false;
        if (_activeAnimation is not null)
        {
            AnimationFrameSlider.Value = 0;
            RenderAnimationFrame(0);
            UpdateAnimationControlText();
            _viewModel.ShaderStatus = $"Static pose: {clip.Name}";
        }
    }

    private void AnimationPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_activeAnimation is not { FrameCount: > 1 }) return;
        _isPosePlaying = !_isPosePlaying;
        if (_isPosePlaying) SetPlaybackStart((int)Math.Round(AnimationFrameSlider.Value));
        UpdateAnimationControlText();
    }

    private void SetPlaybackStart(int frame)
    {
        _playbackStartFrame = frame;
        _playbackStartTime = _animationClock.Elapsed.TotalSeconds;
    }

    private void AnimationFrame_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var frame = (int)Math.Round(e.NewValue);
        if (_isPosePlaying && !_advancingPose) SetPlaybackStart(frame);
        AnimationFrameText.Text = $"{_viewModel.UiText["frame"]} {frame}";
        if (_activeAnimation is not null && (_animatedMeshes.Count > 0 || _animatedProps.Count > 0))
            RenderAnimationFrame(frame);
    }

    private void UpdateAnimationControlText()
    {
        AnimationPlayButton.Content = _viewModel.UiText[_isPosePlaying ? "pause" : "play"];
        AnimationFrameText.Text = $"{_viewModel.UiText["frame"]} {(int)Math.Round(AnimationFrameSlider.Value)}";
    }

    private bool CanAnimate(SkyAnimationClip? clip)
    {
        if (clip is null) return false;
        var names = clip.Bones.Select(bone => bone.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skinnedOutfitPart = _animatedMeshes.Any(binding => binding.Data.EmbeddedSkeleton is { Count: > 0 } skeleton
            && binding.Data.BoneWeights.Any(row => row.Count > 0)
            && skeleton.Any(bone => names.Contains(bone.Name)));
        return skinnedOutfitPart || _animatedProps.Any(prop => IsItemAnimationClip(clip.Name, prop.Definition)
            && (names.Contains("R_hand") || names.Contains("RightHand")));
    }

    private void RefreshAnimationAvailability()
    {
        var enabled = CanAnimate(_activeAnimation);
        AnimationPlayButton.IsEnabled = enabled && _activeAnimation!.FrameCount > 1;
        AnimationFrameSlider.IsEnabled = enabled && _activeAnimation!.FrameCount > 0;
        if (!enabled) _isPosePlaying = false;
        UpdateAnimationControlText();
    }

    private void ObserveDyeItems(IEnumerable<WardrobeEntry?> items)
    {
        var next = items.OfType<WardrobeEntry>().ToHashSet();
        foreach (var item in _dyeObservedItems.Except(next).ToArray()) item.PropertyChanged -= SelectedItemDyeChanged;
        foreach (var item in next.Except(_dyeObservedItems)) item.PropertyChanged += SelectedItemDyeChanged;
        _dyeObservedItems.Clear();
        _dyeObservedItems.UnionWith(next);
    }

    private async Task PrepareSelectedGameShaderAsync()
    {
        if (!ExperimentalShaderRendererApproved())
        {
            GameShaderViewport.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Visible;
            _viewModel.ShaderStatus = "Откат: SPIR-V shader renderer не прошёл визуальную проверку; используется прежний текстурный preview.";
            return;
        }

        var revision = Interlocked.Increment(ref _shaderLoadRevision);
        var item = _viewModel.SelectedItem;
        var parts = _viewModel.SceneParts.Where(part => part.Item.MeshPath is not null).ToList();
        try
        {
            if (parts.Count == 0 && item?.MeshPath is not null)
            {
                var meshData = await Task.Run(() => TgcMeshReader.ReadMesh(item.MeshPath));
                if (revision != Volatile.Read(ref _shaderLoadRevision) || !ReferenceEquals(_viewModel.SelectedItem, item)) return;
                parts.Add(new OutfitPreviewPart(item, meshData));
            }
            if (parts.Count == 0)
            {
                GameShaderViewport.Visibility = Visibility.Collapsed;
                Viewport.Visibility = Visibility.Visible;
                _viewModel.ShaderStatus = "Game Avatar shader sources are not loaded";
                return;
            }
            _viewModel.ShaderStatus = $"Preparing Sky Avatar shaders for {parts.Count} outfit meshes";
            var programs = await Task.Run(() => parts.Select(part => part.Item).Distinct()
                .Select(partItem => (Item: partItem, Program: GameAvatarShaderCompiler.LoadForMesh(
                    partItem.MeshPath!, string.IsNullOrWhiteSpace(partItem.Definition.Shader) ? "Avatar" : partItem.Definition.Shader)))
                .ToDictionary(pair => pair.Item, pair => pair.Program));
            if (revision != Volatile.Read(ref _shaderLoadRevision)) return;
            var materials = new List<(OutfitPreviewPart Part, GameAvatarMaterialCore Material)>(parts.Count);
            var models = new List<HelixToolkit.Wpf.SharpDX.MeshGeometryModel3D>(parts.Count);
            var animatedAvatars = new List<AnimatedAvatarBinding>();
            var bufferSummaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var textureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missingTextureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dyeUniformNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dyeColorTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bodyBounds = ComputeBodyBounds(parts);
            foreach (var part in parts)
            {
                var partItem = part.Item;
                var shader = programs[partItem];
                var values = BuildAvatarShaderValues(part);
                var matrices = BuildAvatarShaderMatrices();
                var textures = GameAvatarTextureLoader.LoadForItem(partItem);
                var buffers = GameAvatarUniformBuffers.Create(shader, values, matrices);
                var animatedMesh = _animatedMeshes.FirstOrDefault(binding => ReferenceEquals(binding.Data, part.MeshData));
                var animatedProp = _animatedProps.FirstOrDefault(binding => ReferenceEquals(binding.Data, part.MeshData));
                foreach (var field in shader.UniformBlocks.SelectMany(block => block.Fields))
                {
                    if (field.Name.Contains("Dye", StringComparison.OrdinalIgnoreCase)) dyeUniformNames.Add(field.Name);
                    if (field.Name is "u_primaryDyeColor" or "u_secondaryDyeColor") dyeColorTargets.Add(field.Name);
                }
                foreach (var buffer in buffers) bufferSummaries.Add($"{buffer.Stage} b{buffer.Register} {buffer.Data.Length}B");
                foreach (var name in textures.Keys)
                    textureNames.Add(name is "u_lightPRTex" or "u_lightCSTex" ? $"{name} (neutral editor fallback)" : name);
                if (shader.Bindings.Any(binding => binding.Name.Equals("u_probeCube", StringComparison.OrdinalIgnoreCase)))
                    textureNames.Add("u_probeCube (neutral editor fallback)");
                foreach (var binding in shader.Bindings.Where(binding => binding.ResourceType.Contains("texture", StringComparison.OrdinalIgnoreCase)))
                    if (!textures.ContainsKey(binding.Name) && binding.Name != "u_probeCube") missingTextureNames.Add($"{shader.ShaderName}:{binding.Name}");
                var materialCore = new GameAvatarMaterialCore(shader, values, matrices, textures, partItem.Definition)
                {
                    UseWingEffectSamplers = partItem.Definition.Type == "wing",
                };
                materials.Add((part, materialCore));
                var transform = _texturedParts.FirstOrDefault(entry => ReferenceEquals(entry.Part, part)).Model?.Transform
                    ?? BuildPartTransform(part, parts, bodyBounds);
                var geometry = GameAvatarGeometryAdapter.Create(part.MeshData, transform, animatedMesh?.Geometry.Positions);
                geometry.IsDynamic = animatedMesh is not null || animatedProp is not null;
                if (geometry.IsDynamic)
                    animatedAvatars.Add(new AnimatedAvatarBinding(part.MeshData, geometry, animatedMesh, animatedProp, transform));
                var avatarModel = new HelixToolkit.Wpf.SharpDX.MeshGeometryModel3D
                {
                    // Keep attachment transforms in authored units. The Avatar
                    // model matrix converts the assembled rig to world units.
                    Geometry = geometry,
                    Material = new GameAvatarMaterial(materialCore),
                    IsTransparent = GameAvatarEffectsManager.IsBlendedAvatarShader(shader),
                    IsThrowingShadow = false,
                    EnableViewFrustumCheck = false,
                };
                models.Add(avatarModel);
            }
            var missingEnvironmentMaps = missingTextureNames.Where(name =>
                name.Contains("u_probeCube", StringComparison.OrdinalIgnoreCase)
                || name.Contains("u_lightPRTex", StringComparison.OrdinalIgnoreCase)
                || name.Contains("u_lightCSTex", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (missingEnvironmentMaps.Length > 0)
                throw new InvalidOperationException($"Required game lighting maps are missing ({string.Join(", ", missingEnvironmentMaps)}); using the opaque textured preview.");

            var nextManager = new GameAvatarEffectsManager(programs.Values.DistinctBy(program => program.ShaderName).ToArray());
            var oldManager = _gameEffectsManager;
            _gameEffectsManager = nextManager;
            try
            {
                ClearHandProps();
                GameShaderMeshVisual.Children.Clear();
                GameShaderViewport.EffectsManager = nextManager;
                Interlocked.Exchange(ref GameAvatarMaterialVariable.ResourceBindCount, 0);
                Interlocked.Exchange(ref GameAvatarMaterialVariable.DrawCallCount, 0);
                Interlocked.Exchange(ref GameAvatarMaterialVariable.MaterialVariableCount, 0);
                foreach (var model in models)
                    GameShaderMeshVisual.Children.Add(model);
                _avatarMaterials.Clear();
                _avatarMaterials.AddRange(materials);
                _animatedAvatars.Clear();
                _animatedAvatars.AddRange(animatedAvatars);
                _handShader = programs.Values.FirstOrDefault(program => program.ShaderName == "Avatar");
                if (_phase is not null)
                {
                    SetHandProps();
                    if (_handBindings.Count > 0) RenderAnimationFrame((int)AnimationFrameSlider.Value);
                }
            }
            finally
            {
                oldManager?.Dispose();
            }
            UpdateGameShaderCamera();
            Viewport.Visibility = Visibility.Collapsed;
            GameShaderViewport.Visibility = Visibility.Visible;
            VerifyShaderFrameAfterRender(revision);
            var dyeStatus = dyeColorTargets.Contains("u_primaryDyeColor") && dyeColorTargets.Contains("u_secondaryDyeColor")
                ? $"Dynamic primary/secondary dye colors are reflected; dye masks use {string.Join(", ", dyeUniformNames)}."
                : $"Sky runtime uses dynamic u_primaryDyeColor/u_secondaryDyeColor parameters; this preview applies dye only through decoded AvatarCham mask channels when diffuse and mask UVs match.";
            _viewModel.ShaderStatus = $"Sky Avatar SPIR-V stages converted to DXBC for {parts.Count} outfit meshes. Reflected buffers: {string.Join(", ", bufferSummaries)}. Bound shader textures: {string.Join(", ", textureNames)}. Unresolved shader textures: {string.Join(", ", missingTextureNames)}. {dyeStatus}";
        }
        catch (Exception ex)
        {
            if (revision != Volatile.Read(ref _shaderLoadRevision)) return;
            GameShaderViewport.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Visible;
            _viewModel.ShaderStatus = $"Game shader unavailable: {ex.Message}";
        }
    }

    // Render using the game's Avatar SPIR-V-derived shaders. The fallback
    // textured mesh path cannot reproduce dye, transparency, or material effects.
    private bool ExperimentalShaderRendererApproved() => _viewModel.UseExperimentalShaderRenderer;

    private void VerifyShaderFrameAfterRender(int revision)
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(800),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (revision != Volatile.Read(ref _shaderLoadRevision) || GameShaderViewport.Visibility != Visibility.Visible) return;
            try
            {
                // Check that the active Direct3D viewport drew Avatar fragments.
                // Capture the live backbuffer at its arranged size. Resizing the
                // swap chain immediately before inspection can return an empty
                // capture on some DXGI drivers even though the visible viewport
                // is rendering; it also perturbs the user's live scene.
                var frame = HelixToolkit.Wpf.SharpDX.ViewportExtensions.RenderBitmap(GameShaderViewport)
                    ?? throw new InvalidOperationException("The Direct3D viewport returned no frame.");
                var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                var changedPixels = CountShaderForegroundPixels(bgra, GameShaderViewport.BackgroundColor);
                var drawCalls = Volatile.Read(ref GameAvatarMaterialVariable.DrawCallCount);
                if (drawCalls > 0 && changedPixels > 0) return;
                var diagnosticDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCharacterStudio");
                Directory.CreateDirectory(diagnosticDirectory);
                var diagnosticPath = Path.Combine(diagnosticDirectory, "shader-frame-diagnostic.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bgra));
                using (var stream = File.Create(diagnosticPath)) encoder.Save(stream);
                var renderHost = GameShaderViewport.RenderHost;
                var hostState = renderHost is null ? "no render host" : $"rendering={renderHost.IsRendering}, size={renderHost.ActualWidth:0}x{renderHost.ActualHeight:0}";
                var rendererCounts = $"parts {GameShaderMeshVisual.Children.Count}, materials {Volatile.Read(ref GameAvatarMaterialVariable.MaterialVariableCount)}, resource binds {Volatile.Read(ref GameAvatarMaterialVariable.ResourceBindCount)}, draw calls {drawCalls}; {hostState}";
                GameShaderViewport.Visibility = Visibility.Collapsed;
                Viewport.Visibility = Visibility.Visible;
                _viewModel.ShaderStatus = $"Game shader frame had only {changedPixels} non-background pixels ({rendererCounts}); showing the textured 3D preview. GPU capture: {diagnosticPath}";
            }
            catch (Exception ex)
            {
                GameShaderViewport.Visibility = Visibility.Collapsed;
                Viewport.Visibility = Visibility.Visible;
                _viewModel.ShaderStatus = $"Game shader frame check failed; showing the textured 3D preview: {ex.Message}";
            }
        };
        timer.Start();
    }

    private static int CountShaderForegroundPixels(BitmapSource bgra, Color background)
    {
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        var changedPixels = 0;
        for (var offset = 0; offset < pixels.Length; offset += 4)
            if (Math.Abs(pixels[offset] - background.B) > 1
                || Math.Abs(pixels[offset + 1] - background.G) > 1
                || Math.Abs(pixels[offset + 2] - background.R) > 1)
                changedPixels++;
        return changedPixels;
    }

    private static void ApplyTheme(string theme)
    {
        var palette = theme switch
        {
            "Ocean" => new[] { "#081824", "#102B3A", "#193B4A", "#69D8CF", "#EDF9F7", "#A5C3C3" },
            "Rose Nebula" => new[] { "#1B111C", "#2A1C2D", "#3A263A", "#F29BB5", "#FFF0F4", "#C7AAB9" },
            "AMOLED" or "Black" => new[] { "#000000", "#080808", "#151515", "#B4A2FF", "#F7F7F7", "#969696" },
            "Neon Black" => new[] { "#07070B", "#101018", "#1B1B27", "#39F5D0", "#F4FFF9", "#9AA9A8" },
            "Neon Purple" => new[] { "#10091A", "#1D1030", "#2B1744", "#DA6BFF", "#FFF5FF", "#C5A9CC" },
            "Purple Black" => new[] { "#0D0A12", "#17121F", "#241C30", "#A58BEF", "#F4F0FA", "#A9A2B5" },
            "Neon Purple Black" => new[] { "#05030A", "#10091A", "#1D1230", "#C84DFF", "#FFF7FF", "#BDA8C8" },
            "White" => new[] { "#F1F3F7", "#FFFFFF", "#E5E9F0", "#6751C8", "#202330", "#686D7B" },
            "Sunset" => new[] { "#1D1116", "#2D1B22", "#422632", "#FF9B6B", "#FFF4EC", "#C9A99F" },
            "Forest" => new[] { "#0C1713", "#14231B", "#20342A", "#7DD6A1", "#F0FFF4", "#A6BCAE" },
            "Sky Blue" => new[] { "#0D1724", "#15263A", "#20354D", "#62B9FF", "#F3FAFF", "#A8BCCD" },
            _ => new[] { "#10121A", "#191C27", "#222635", "#9B87F5", "#F1F0F8", "#999DB0" },
        };
        var keys = new[] { "Canvas", "Panel", "PanelRaised", "Accent", "TextPrimary", "TextMuted" };
        for (var i = 0; i < keys.Length; i++)
            Application.Current.Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(palette[i]));
    }

    private void ShowMeshes(IReadOnlyList<OutfitPreviewPart> parts)
    {
        var size = _viewModel.PreviewSize(parts.Any(part => MainViewModel.IsChibiMask(part.Item)));
        var keepCamera = size != (_chibi?.Profile ?? AvatarSize.Normal) && _texturedParts.Count > 0 &&
            _texturedParts.Select(entry => entry.Part.Item).Where(item => item.Definition.Type != "mask")
                .ToHashSet().SetEquals(parts.Select(part => part.Item).Where(item => item.Definition.Type != "mask"));
        _scrollingTextures.Clear();
        _texturedParts.Clear();
        _animatedMeshes.Clear();
        _animatedProps.Clear();
        _animatedAvatars.Clear();
        var bodyBounds = ComputeBodyBounds(parts);
        var body = parts.FirstOrDefault(part => part.Item.Definition.Type.Equals("body", StringComparison.OrdinalIgnoreCase));
        _chibi = size != AvatarSize.Normal ? new ChibiPreview(body?.MeshData, size) : null;
        var backBone = GameAvatarPropAttachment.GetBindBackBone(body?.MeshData);
        var backLocal = backBone is not null
            ? GameAvatarPropAttachment.CreateBackLocal(parts.Select(part => part.DyeSource).Distinct())
            : Matrix4x4.Identity;
        var group = new Model3DGroup();
        var allPositions = new Point3DCollection();
        foreach (var part in parts)
        {
            var data = part.MeshData;
            var isProp = part.Item.Definition.Type.Equals("prop", StringComparison.OrdinalIgnoreCase)
                || part.Item.Definition.Type.Equals("instrument", StringComparison.OrdinalIgnoreCase);
            var useBackBone = isProp && backBone is not null && data.EmbeddedSkeleton is not { Count: > 0 };
            Transform3D transform = useBackBone
                ? new MatrixTransform3D(ToWpfMatrix(GameAvatarPropAttachment.ToPreview(backLocal, backBone!.Value)))
                : BuildPartTransform(part, parts, bodyBounds);
            // Hair vertices are already in model space. Scaling them about the
            // origin would also scale the distance from the feet to the head.
            ScaleTransform3D? hairScale = null;
            if (part.Item.Definition is { Type: "hair", HairScale: not null }
                && transform is Transform3DGroup hairTransform
                && hairTransform.Children.OfType<ScaleTransform3D>().FirstOrDefault() is { } scale
                && SkyMeshPose.GetBindBone(data, "M_hairCenter") is { } hairBind)
            {
                hairScale = scale;
                CenterHairScale(scale, hairBind.Translation);
            }
            var mesh = new MeshGeometry3D();
            foreach (var (x, y, z) in data.Vertices)
            {
                var position = new Point3D(-x, y, -z);
                mesh.Positions.Add(position);
                if (!keepCamera) allPositions.Add(transform.Transform(position));
                var uvIndex = mesh.Positions.Count - 1;
                mesh.TextureCoordinates.Add(data.Uv0.Count > uvIndex
                    ? new Point(data.Uv0[uvIndex].U, data.Uv0[uvIndex].V)
                    : new Point(0, 0));
            }
            foreach (var (a, b, c) in data.Indices)
            {
                if (a < 0 || b < 0 || c < 0 || a >= mesh.Positions.Count || b >= mesh.Positions.Count || c >= mesh.Positions.Count) continue;
                mesh.TriangleIndices.Add(a); mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(c);
            }

            var normals = Enumerable.Range(0, mesh.Positions.Count).Select(_ => new Vector3D()).ToArray();
            for (var i = 0; i + 2 < mesh.TriangleIndices.Count; i += 3)
            {
                var a = mesh.TriangleIndices[i]; var b = mesh.TriangleIndices[i + 1]; var c = mesh.TriangleIndices[i + 2];
                var normal = Vector3D.CrossProduct(mesh.Positions[b] - mesh.Positions[a], mesh.Positions[c] - mesh.Positions[a]);
                normals[a] += normal; normals[b] += normal; normals[c] += normal;
            }
            var normalCollection = new Vector3DCollection(normals.Length);
            foreach (var normal in normals)
            {
                if (normal.LengthSquared > 1e-12) normal.Normalize();
                normalCollection.Add(normal);
            }
            mesh.Normals = normalCollection;

            var material = BuildItemMaterial(part);
            // Frame the original rig so changing size does not auto-zoom it back to full height.
            transform = _chibi?.Apply(transform, part.Item.Definition.Type) ?? transform;
            var model = new GeometryModel3D(mesh, material) { BackMaterial = material, Transform = transform };
            group.Children.Add(model);
            _texturedParts.Add((part, model));
            if (isProp && (useBackBone || HasItemAnimation(part.Item.Definition)))
                _animatedProps.Add(new AnimatedPropBinding(data, part.Item.Definition, model, transform, useBackBone ? backLocal : null));
            if (data.EmbeddedSkeleton is { Count: > 0 } && data.BoneWeights.Count == mesh.Positions.Count)
                _animatedMeshes.Add(new AnimatedMeshBinding(data, mesh, hairScale));
        }
        MeshVisual.Content = group;
        if (!keepCamera)
        {
            Frame(allPositions);
            _normalCenterY = _target.Y;
        }
        // Keep the original zoom and center taller spells over the same ground.
        // Always start from the unscaled center so removing one spell cannot drift.
        _target.Y = size.Scale > 1 ? (_normalCenterY + size.Height / 2) * size.Scale : _normalCenterY;
        CameraChanged();
        RefreshAnimationAvailability();
        if (_activeAnimation is not null) RenderAnimationFrame((int)AnimationFrameSlider.Value);
    }

    private Rect3D? ComputeBodyBounds(IReadOnlyList<OutfitPreviewPart> parts)
    {
        var bodyParts = parts.Where(part => part.Item.Definition.Type.Equals("body", StringComparison.OrdinalIgnoreCase)).ToList();
        if (bodyParts.Count == 0) return null;
        var bounds = Rect3D.Empty;
        foreach (var part in bodyParts)
        {
            var transform = BuildItemTransform(part.Item.Definition);
            foreach (var (x, y, z) in part.MeshData.Vertices)
                bounds.Union(transform.Transform(new Point3D(-x, y, -z)));
        }
        return bounds.IsEmpty ? null : bounds;
    }

    private static Rect3D ComputeTransformedBounds(MeshData data, Transform3D transform)
    {
        var bounds = Rect3D.Empty;
        foreach (var (x, y, z) in data.Vertices)
            bounds.Union(transform.Transform(new Point3D(-x, y, -z)));
        return bounds;
    }

    private Rect3D ComputeMaskEyeBounds(OutfitPreviewPart maskPart, Rect3D? bodyBounds, Transform3D? suppliedTransform = null)
    {
        var transform = suppliedTransform ?? BuildItemTransform(maskPart.Item.Definition, addFaceNudge: false);
        var wholeMaskBounds = ComputeTransformedBounds(maskPart.MeshData, transform);
        if (bodyBounds is not Rect3D body || body.SizeY <= 0) return wholeMaskBounds;
        var eyeBottom = body.Y + body.SizeY * 0.76;
        var eyeTop = body.Y + body.SizeY * 0.94;
        var eyeBounds = Rect3D.Empty;
        foreach (var (x, y, z) in maskPart.MeshData.Vertices)
        {
            var point = transform.Transform(new Point3D(-x, y, -z));
            if (point.Y >= eyeBottom && point.Y <= eyeTop)
                eyeBounds.Union(point);
        }
        return eyeBounds.IsEmpty ? wholeMaskBounds : eyeBounds;
    }

    private Transform3D BuildPartTransform(OutfitPreviewPart part, IReadOnlyList<OutfitPreviewPart> parts, Rect3D? bodyBounds)
    {
        var definition = part.Item.Definition;
        // A rigid scalp mesh is already positioned by M_hairCenter. Applying a
        // lateral hairOffset in world space after skinning slides the fringe
        // across the eyes while the hat and horns stay on the bone.
        if (definition.Type == "hair" && definition.HairOffset is [not 0, 0, 0]
            && IsBoundToHairCenter(part.MeshData))
            definition = definition with { HairOffset = null };
        var bodyDefinition = parts.FirstOrDefault(candidate => candidate.Item.Definition.Type.Equals("body", StringComparison.OrdinalIgnoreCase))?.Item.Definition;
        var type = definition.Type;
        var isProp = type.Equals("prop", StringComparison.OrdinalIgnoreCase)
            || type.Equals("instrument", StringComparison.OrdinalIgnoreCase);
        var isFaceAccessory = type.Equals("face", StringComparison.OrdinalIgnoreCase)
            || type.Equals("glasses", StringComparison.OrdinalIgnoreCase);
        var transform = BuildItemTransform(definition, isProp ? part.MeshData : null, bodyBounds, addFaceNudge: !isFaceAccessory, bodyDefinition: bodyDefinition);
        if (!isFaceAccessory) return transform;

        var maskPart = parts.FirstOrDefault(candidate => candidate.Item.Definition.Type.Equals("mask", StringComparison.OrdinalIgnoreCase));
        var maskTransform = maskPart is null ? null : BuildItemTransform(maskPart.Item.Definition, addFaceNudge: false, bodyDefinition: bodyDefinition);
        var maskEyeBounds = maskPart is null || maskTransform is null
            ? Rect3D.Empty
            : ComputeMaskEyeBounds(maskPart, bodyBounds, maskTransform);
        var accessoryBounds = ComputeTransformedBounds(part.MeshData, transform);
        var dx = maskEyeBounds.IsEmpty ? 0 : maskEyeBounds.X + maskEyeBounds.SizeX * 0.5 - (accessoryBounds.X + accessoryBounds.SizeX * 0.5);
        var dy = maskEyeBounds.IsEmpty ? 0 : maskEyeBounds.Y + maskEyeBounds.SizeY * 0.5 - (accessoryBounds.Y + accessoryBounds.SizeY * 0.5);
        var dz = 0.12;
        if (maskPart is not null && maskTransform is not null && !maskEyeBounds.IsEmpty)
        {
            var maskVertices = maskPart.MeshData.Vertices
                .Select(vertex => maskTransform.Transform(new Point3D(-vertex.X, vertex.Y, -vertex.Z)))
                .ToArray();
            var nearestSurfaceOffset = double.PositiveInfinity;
            foreach (var (x, y, z) in part.MeshData.Vertices)
            {
                var point = transform.Transform(new Point3D(-x, y, -z));
                point = new Point3D(point.X + dx, point.Y + dy, point.Z);
                if (TryGetMaskFrontAt(maskVertices, maskPart.MeshData.Indices, point.X, point.Y, out var surfaceZ))
                    nearestSurfaceOffset = Math.Max(nearestSurfaceOffset, surfaceZ + 0.05 - point.Z);
            }
            if (double.IsFinite(nearestSurfaceOffset)) dz = Math.Max(dz, nearestSurfaceOffset);
            else dz = Math.Max(dz, maskEyeBounds.Z + maskEyeBounds.SizeZ + 0.05 - (accessoryBounds.Z + accessoryBounds.SizeZ));
        }
        var aligned = new Transform3DGroup();
        aligned.Children.Add(transform);
        aligned.Children.Add(new TranslateTransform3D(dx, dy, dz));
        return aligned;
    }

    private static bool IsBoundToHairCenter(MeshData mesh)
    {
        var index = mesh.EmbeddedSkeleton?.FindIndex(bone => bone.Name == "M_hairCenter") ?? -1;
        return index >= 0 && mesh.Vertices.Count > 0 && mesh.BoneWeights.Count == mesh.Vertices.Count
            && mesh.BoneWeights.All(row => row.Count == 1 && row[0].BoneIndex == index);
    }

    private static bool TryGetMaskFrontAt(IReadOnlyList<Point3D> vertices, IReadOnlyList<(int A, int B, int C)> triangles, double x, double y, out double frontZ)
    {
        frontZ = double.PositiveInfinity;
        var found = false;
        foreach (var (a, b, c) in triangles)
        {
            if (a < 0 || b < 0 || c < 0 || a >= vertices.Count || b >= vertices.Count || c >= vertices.Count) continue;
            var p0 = vertices[a]; var p1 = vertices[b]; var p2 = vertices[c];
            var denominator = (p1.Y - p2.Y) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Y - p2.Y);
            if (Math.Abs(denominator) < 1e-10) continue;
            var w0 = ((p1.Y - p2.Y) * (x - p2.X) + (p2.X - p1.X) * (y - p2.Y)) / denominator;
            var w1 = ((p2.Y - p0.Y) * (x - p2.X) + (p0.X - p2.X) * (y - p2.Y)) / denominator;
            var w2 = 1 - w0 - w1;
            if (w0 < -1e-5 || w1 < -1e-5 || w2 < -1e-5) continue;
            frontZ = Math.Max(frontZ, w0 * p0.Z + w1 * p1.Z + w2 * p2.Z);
            found = true;
        }
        return found;
    }

    private Vector3D? GetPropStowTranslation(MeshData propMesh, OutfitDefinition definition, Rect3D? bodyBounds, OutfitDefinition? bodyDefinition)
    {
        if (bodyBounds is not Rect3D body || body.IsEmpty || body.SizeY <= 0) return new Vector3D(0, 9.35, 3.0);
        var baseTransform = BuildItemTransform(definition, addPropStow: false, bodyDefinition: bodyDefinition);
        var meshBounds = Rect3D.Empty;
        foreach (var (x, y, z) in propMesh.Vertices)
            meshBounds.Union(baseTransform.Transform(new Point3D(-x, y, -z)));
        if (meshBounds.IsEmpty) return new Vector3D(0, 9.35, 3.0);

        // Mesh vertices are converted to the preview's handedness first. The face
        // points toward -Z, so the back is +Z. Put the nearest prop surface behind
        // the body's rear surface instead of placing every prop at one fixed Z.
        var bodyCenterX = body.X + body.SizeX * 0.5;
        var targetY = body.Y + body.SizeY * 0.68;
        // The preview camera looks from +Z: the front of the avatar is the
        // largest Z value, so a back-stowed item must sit behind the body's
        // minimum Z boundary. Previously this used the front boundary and
        // sent props toward the camera.
        var requiredBackZ = body.Z - 0.25;
        return new Vector3D(bodyCenterX - (meshBounds.X + meshBounds.SizeX * 0.5),
            targetY - (meshBounds.Y + meshBounds.SizeY * 0.5), requiredBackZ - (meshBounds.Z + meshBounds.SizeZ));
    }

    private void RenderAnimationFrame(int frameIndex)
    {
        var clip = _activeAnimation;
        if (clip is null || clip.Frames.Count == 0) return;
        frameIndex = Math.Clamp(frameIndex, 0, clip.Frames.Count - 1);
        var pose = clip.Frames[frameIndex];
        var nameToIndex = clip.Bones.Select((bone, index) => (bone.Name, index))
            .ToDictionary(pair => pair.Name, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        var world = SkyMeshPose.BuildWorld(clip.Bones, pose);
        _chibi?.UpdatePose(nameToIndex, world);
        PoseHandProps(frameIndex, nameToIndex, world);

        foreach (var binding in _animatedMeshes)
        {
            if (binding.HairScale is { } scale && nameToIndex.TryGetValue("M_hairCenter", out var center))
                CenterHairScale(scale, world[center].Translation);
            var positions = SkyMeshPose.SkinPositions(binding.Data, nameToIndex, world);
            binding.Geometry.Positions = positions;
            var normals = new Vector3DCollection(positions.Count);
            for (var i = 0; i < positions.Count; i++) normals.Add(new Vector3D());
            var triangles = binding.Geometry.TriangleIndices;
            for (var i = 0; i + 2 < triangles.Count; i += 3)
            {
                var a = triangles[i]; var b = triangles[i + 1]; var c = triangles[i + 2];
                var normal = Vector3D.CrossProduct(positions[b] - positions[a], positions[c] - positions[a]);
                normals[a] += normal; normals[b] += normal; normals[c] += normal;
            }
            for (var i = 0; i < normals.Count; i++) if (normals[i].LengthSquared > 1e-12) normals[i].Normalize();
            binding.Geometry.Normals = normals;

        }

        var handIndex = clip.Bones.Select((bone, index) => (bone.Name, index))
            .Where(pair => pair.Name.Equals("R_hand", StringComparison.OrdinalIgnoreCase)
                || pair.Name.Equals("RightHand", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.index).DefaultIfEmpty(-1).First();
        var handedness = Matrix4x4.CreateScale(-1, 1, -1);
        var backBoneIndex = nameToIndex.GetValueOrDefault(GameAvatarPropAttachment.BackBone, -1);
        foreach (var prop in _animatedProps)
        {
            if (!IsItemAnimationClip(clip.Name, prop.Definition) || handIndex < 0)
            {
                prop.Model.Transform = prop.BackLocal is { } localBack && backBoneIndex >= 0
                    ? PropTransform(GameAvatarPropAttachment.ToPreview(localBack, world[backBoneIndex]))
                    : prop.StowedTransform;
                continue;
            }

            var definition = prop.Definition;
            var scale = definition.PropScale is { Length: >= 3 } scaleValues
                ? new Vector3(scaleValues[0], scaleValues[1], scaleValues[2])
                : Vector3.One;
            var offset = definition.PropOffset is { Length: >= 3 } offsetValues
                ? new Vector3(-offsetValues[0] * 0.1f, offsetValues[1] * 0.1f, -offsetValues[2] * 0.1f)
                : Vector3.Zero;
            var local = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(offset);
            var worldTransform = handedness * local * world[handIndex] * handedness;
            prop.Model.Transform = PropTransform(worldTransform);
        }

        Transform3D PropTransform(Matrix4x4 worldTransform)
        {
            var attachment = new MatrixTransform3D(ToWpfMatrix(worldTransform));
            return _chibi?.Apply(attachment, "prop") ?? attachment;
        }

        if (GameShaderViewport.Visibility == Visibility.Visible)
            foreach (var avatar in _animatedAvatars)
                GameAvatarGeometryAdapter.UpdatePose(avatar.Geometry, avatar.Data,
                    avatar.Prop?.Model.Transform ?? avatar.InitialTransform, avatar.Mesh?.Geometry.Positions);
    }

    private static Matrix3D ToWpfMatrix(Matrix4x4 matrix) => new(
        matrix.M11, matrix.M12, matrix.M13, matrix.M14,
        matrix.M21, matrix.M22, matrix.M23, matrix.M24,
        matrix.M31, matrix.M32, matrix.M33, matrix.M34,
        matrix.M41, matrix.M42, matrix.M43, matrix.M44);

    private static void CenterHairScale(ScaleTransform3D scale, Vector3 center)
    {
        scale.CenterX = -center.X;
        scale.CenterY = center.Y;
        scale.CenterZ = -center.Z;
    }

    private sealed record AnimatedMeshBinding(MeshData Data, MeshGeometry3D Geometry, ScaleTransform3D? HairScale);
    private sealed record AnimatedPropBinding(MeshData Data, OutfitDefinition Definition, GeometryModel3D Model,
        Transform3D StowedTransform, Matrix4x4? BackLocal);
    private sealed record AnimatedAvatarBinding(MeshData Data, HelixToolkit.SharpDX.MeshGeometry3D Geometry,
        AnimatedMeshBinding? Mesh, AnimatedPropBinding? Prop, Transform3D InitialTransform);

    private static bool HasItemAnimation(OutfitDefinition definition) =>
        !string.IsNullOrWhiteSpace(definition.IdleAnim)
        || !string.IsNullOrWhiteSpace(definition.TakeOutAnimSequence)
        || !string.IsNullOrWhiteSpace(definition.PutBackAnimSequence)
        || !string.IsNullOrWhiteSpace(definition.FastPlayAnimSequence);

    private static bool IsItemAnimationClip(string clipName, OutfitDefinition definition) =>
        new[] { definition.IdleAnim, definition.TakeOutAnimSequence, definition.PutBackAnimSequence, definition.FastPlayAnimSequence }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Any(name => clipName.Contains(name!, StringComparison.OrdinalIgnoreCase));

    private Material BuildItemMaterial(OutfitPreviewPart part)
    {
        var item = part.Item;
        var definition = item.Definition;
        var diffuseName = definition.DiffuseTexture;
        var resolvedMaterial = item.MeshPath is null ? null : SkyResourceResolver.ResolveMaterial(item.MeshPath);
        var texturePath = item.MeshPath is null || string.IsNullOrWhiteSpace(diffuseName)
            ? null : SkyResourceResolver.FindTextureFile(item.MeshPath, diffuseName);
        if (texturePath is null && item.MeshPath is not null && !string.IsNullOrWhiteSpace(resolvedMaterial?.DiffuseTex))
        {
            diffuseName = resolvedMaterial.DiffuseTex;
            texturePath = SkyResourceResolver.FindTextureFile(item.MeshPath, diffuseName);
        }
        var texture = texturePath is null ? null : GameTextureLoader.Load(texturePath);
        var diffuseIsRamp = diffuseName?.Contains("Ramp", StringComparison.OrdinalIgnoreCase) == true;
        if (texture is BitmapSource diffuseBitmap && item.MeshPath is not null)
        {
            var maskName = definition.MaskTexture;
            var maskPath = SkyResourceResolver.FindTextureFile(item.MeshPath, maskName ?? string.Empty)
                ?? SkyResourceResolver.FindTextureFile(item.MeshPath, resolvedMaterial?.MaskTex ?? string.Empty)
                ?? SkyResourceResolver.FindTextureFile(item.MeshPath, resolvedMaterial?.Diffuse2Tex ?? string.Empty);
            if (maskPath is not null && GameTextureLoader.Load(maskPath) is BitmapSource maskBitmap)
                texture = GameDyeTextureBaker.TryBake(part, diffuseBitmap, maskBitmap, diffuseIsRamp) ?? texture;
        }
        Brush baseBrush;
        // Keep only the known fallback cases neutral; ordinary outfit ramps are
        // handled by the active game Avatar shader when its resources are available.
        var unsupportedAvatarRamp = diffuseIsRamp
            && (definition.Type.Equals("hair", StringComparison.OrdinalIgnoreCase)
                || definition.Name.Equals("CharSkyKid_Mask_BasicQ", StringComparison.OrdinalIgnoreCase));
        if (texture is null || unsupportedAvatarRamp)
        {
            var previewColor = GetItemRenderColor(item);
            baseBrush = new SolidColorBrush(Color.FromRgb(previewColor.R, previewColor.G, previewColor.B));
        }
        else
        {
            // Keep the game's authored diffuse/ramp texture intact. The previous
            // flat-color substitute erased the cape patterns and original outfit
            // palette. Do not fake dyeing by tinting the entire diffuse image;
            // dyeing must target the item's actual masked regions.
            ImageSource image = texture;
            var imageBrush = new ImageBrush(image) { Stretch = Stretch.Fill, Opacity = 1 };
            var scrollSpeed = definition.ShaderParams?.Floats
                .FirstOrDefault(parameter => parameter.Name.Equals("u_scrollSpeed", StringComparison.OrdinalIgnoreCase))?.Value ?? 0;
            if (scrollSpeed != 0)
            {
                imageBrush.TileMode = TileMode.Tile;
                imageBrush.Viewport = new Rect(0, 0, 1, 1);
                imageBrush.ViewportUnits = BrushMappingMode.RelativeToBoundingBox;
                var transform = new TranslateTransform();
                imageBrush.RelativeTransform = transform;
                _scrollingTextures[transform] = scrollSpeed;
            }
            baseBrush = imageBrush;
        }

        var material = new MaterialGroup();
        material.Children.Add(new DiffuseMaterial(baseBrush));
        return material;
    }

    private static Color GetItemRenderColor(WardrobeEntry item)
    {
        var definition = item.Definition;
        if (definition.BaseHsv is { Length: >= 3 }) return GameColorMath.FromHsvData(definition.BaseHsv);
        if (definition.PrimaryDyeHsv is { Length: >= 3 }) return GameColorMath.FromHsvData(definition.PrimaryDyeHsv);

        // These are the neutral, undyed defaults when OutfitDefs has no per-item HSV.
        // The Avatar ramp shader normally supplies these colors; keep the WPF fallback
        // visibly colored instead of painting every ramp-backed mesh gray.
        return definition.Type.ToLowerInvariant() switch
        {
            "hair" => Color.FromRgb(218, 214, 202),
            "hat" or "horn" => Color.FromRgb(72, 48, 36),
            "mask" or "face" => Color.FromRgb(231, 208, 175),
            "body" or "feet" => Color.FromRgb(242, 235, 218),
            "neck" => Color.FromRgb(198, 183, 156),
            "wing" => Color.FromRgb(239, 231, 207),
            "prop" or "instrument" => Color.FromRgb(166, 119, 76),
            _ => Colors.White,
        };
    }

    private Transform3D BuildItemTransform(OutfitDefinition definition, MeshData? propMesh = null, Rect3D? bodyBounds = null, bool addPropStow = true, bool addFaceNudge = true, OutfitDefinition? bodyDefinition = null)
    {
        var type = definition.Type.ToLowerInvariant();
        var offset = type switch
        {
            "hair" or "hat" => definition.HairOffset,
            "mask" or "face" or "glasses" => definition.MaskOffset,
            "prop" or "instrument" => definition.PropOffset,
            "neck" or "cape" => definition.NeckOffset,
            "wing" => definition.WingOffset,
            _ => null,
        };
        var scale = type switch
        {
            "hair" or "hat" => definition.HairScale,
            "mask" or "face" or "glasses" => definition.MaskScale,
            "prop" or "instrument" => definition.PropScale,
            "neck" or "cape" => definition.NeckScale,
            "wing" => definition.WingScale,
            _ => null,
        };
        // OutfitDefs also stores slot attachment adjustments on some body records.
        // Compose those with the item-local values so changing body variants updates
        // the attached items in the same way as the game's per-outfit data model.
        var bodyOffset = bodyDefinition is null ? null : type switch
        {
            "hair" or "hat" => bodyDefinition.HairOffset,
            "mask" or "face" or "glasses" => bodyDefinition.MaskOffset,
            "prop" or "instrument" => bodyDefinition.PropOffset,
            "neck" or "cape" => bodyDefinition.NeckOffset,
            "wing" => bodyDefinition.WingOffset,
            _ => null,
        };
        var bodyScale = bodyDefinition is null ? null : type switch
        {
            "hair" or "hat" => bodyDefinition.HairScale,
            "mask" or "face" or "glasses" => bodyDefinition.MaskScale,
            "prop" or "instrument" => bodyDefinition.PropScale,
            "neck" or "cape" => bodyDefinition.NeckScale,
            "wing" => bodyDefinition.WingScale,
            _ => null,
        };
        var isUnsetOffset = IsUnsetAttachmentOffset(offset);
        var hasBodyOffset = bodyOffset is { Length: >= 3 } && !IsUnsetAttachmentOffset(bodyOffset);
        if (isUnsetOffset) offset = null;
        if (hasBodyOffset)
        {
            offset = offset is { Length: >= 3 }
                ? [offset[0] + bodyOffset![0], offset[1] + bodyOffset[1], offset[2] + bodyOffset[2]]
                : bodyOffset;
        }
        var group = new Transform3DGroup();
        var combinedScale = scale is { Length: >= 3 } && bodyScale is { Length: >= 3 }
            ? new[] { scale[0] * bodyScale[0], scale[1] * bodyScale[1], scale[2] * bodyScale[2] }
            : scale is { Length: >= 3 } ? scale : bodyScale;
        if (combinedScale is { Length: >= 3 } && combinedScale.Take(3).All(value => value is > 0 and < 10))
            group.Children.Add(new ScaleTransform3D(combinedScale[0], combinedScale[1], combinedScale[2]));
        // Prop meshes are authored around their own origin (usually near (0,0,0)),
        // while the SkyKid body occupies Y≈0..15. OutfitDefs.propOffset is a small
        // per-item adjustment around the attachment point, not a world-space origin.
        // Put closet props on the character's upper back before applying that adjustment.
        // OutfitDefs vectors are authored in the game's handedness; the mesh adapter
        // flips X and Z to match the WPF camera coordinates.
        // OutfitDefs uses [1, 0, 0] / [1, 1, 0] as an unset attachment offset.
        // Treating that sentinel as a real vector shifted most seasonal pendants
        // one whole preview unit to the left.
        if (offset is { Length: >= 3 } && !isUnsetOffset)
        {
            var adjustmentScale = type is "prop" or "instrument" ? 0.1 : 1.0;
            group.Children.Add(new TranslateTransform3D(-offset[0] * adjustmentScale, offset[1] * adjustmentScale, -offset[2] * adjustmentScale));
        }
        if (type == "feet" && definition.FootYOffset is float footYOffset && float.IsFinite(footYOffset))
            group.Children.Add(new TranslateTransform3D(0, footYOffset, 0));
        // The viewer camera faces the avatar from +Z, so face accessories move
        // toward +Z to sit in front of the mask.
        if (addFaceNudge && type is ("face" or "glasses"))
            group.Children.Add(new TranslateTransform3D(0, 0, 0.12));
        if (addPropStow && (type is "prop" or "instrument"))
        {
            var stow = propMesh is null
                ? new Vector3D(0, 9.35, -3.0)
                : GetPropStowTranslation(propMesh, definition, bodyBounds, bodyDefinition) ?? new Vector3D(0, 9.35, -3.0);
            group.Children.Add(new TranslateTransform3D(stow));
        }
        return group;
    }

    private static bool IsUnsetAttachmentOffset(float[]? offset) => offset is { Length: >= 3 }
        && Math.Abs(offset[0] - 1) < .0001
        && Math.Abs(offset[2]) < .0001;

    private static Dictionary<string, Vector4> BuildAvatarDyeValues(WardrobeEntry item)
    {
        // DyeColorDefs records encode each game's main/blend pair as one HSV
        // result. Sky.exe supplies the resolved RGB colors through dynamic
        // u_primaryDyeColor/u_secondaryDyeColor shader parameters.
        var primary = ResolveAvatarDyeChannel(item, item.Definition.DyeablePrimary, item.PrimaryDyeColorDefinition, item.Definition.PrimaryDyeHsv);
        var secondary = ResolveAvatarDyeChannel(item, item.Definition.DyeableSecondary, item.SecondaryDyeColorDefinition, item.Definition.SecondaryDyeHsv);
        return new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
        {
            // These reflected color members are what the compiled Avatar shader
            // actually samples for its primary and secondary mask channels.
            ["u_outfitColor0"] = primary.Color,
            ["u_patternColor"] = secondary.Color,
            ["u_primaryDyeColor"] = primary.Apply > 0 ? primary.Color : GetDyeColor(item.PrimaryDyeColorDefinition),
            ["u_secondaryDyeColor"] = secondary.Apply > 0 ? secondary.Color : GetDyeColor(item.SecondaryDyeColorDefinition),
            ["u_primaryDyeApply"] = new Vector4(primary.Apply),
            ["u_secondaryDyeApply"] = new Vector4(secondary.Apply),
            ["u_primaryDyeHighlight"] = Vector4.Zero,
            ["u_secondaryDyeHighlight"] = Vector4.Zero,
            ["u_primaryDyeIsDefault"] = new Vector4(primary.IsDefault),
            ["u_secondaryDyeIsDefault"] = new Vector4(secondary.IsDefault),
        };
    }

    private IReadOnlyDictionary<string, Vector4> BuildAvatarShaderValues(OutfitPreviewPart part)
    {
        var item = part.Item;
        var elapsed = _animationClock.Elapsed.TotalSeconds;
        var shader = item.Definition.Shader;
        var ordinaryAvatar = string.IsNullOrWhiteSpace(shader)
            || (shader.StartsWith("Avatar", StringComparison.OrdinalIgnoreCase)
                && !shader.Contains("Fur", StringComparison.OrdinalIgnoreCase));
        var values = new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
        {
            ["u_diffuseColor"] = GetAvatarBaseColor(item.Definition),
            ["u_subsurfaceColor"] = GameAvatarMaterialCore.DefaultSubsurfaceColor,
            ["u_probeExposure"] = new Vector4(1),
            ["u_normScale"] = new Vector4(item.Definition.NormalScale ?? 1),
            ["u_normIntensity"] = new Vector4(item.Definition.NormalIntensity ?? 1),
            ["u_emissionScale"] = new Vector4(1),
            ["u_glitterIntensity"] = new Vector4(item.Definition.GlitterIntensity ?? 0),
            ["u_glitterScale"] = new Vector4(item.Definition.GlitterScale ?? 1),
            ["u_glitterSize"] = new Vector4(item.Definition.GlitterSize ?? 1),
            ["u_debugRenderMode"] = Vector4.Zero,
            // A neutral Cham transition preserves the authored material color.
            ["u_chamAmount"] = Vector4.One,
            ["u_chamScale"] = new Vector4(1),
            // The native Avatar writer treats an absent energy-cap override as a full cap.
            ["u_energyCap"] = Vector4.One,
            ["u_capeIntegrity"] = new Vector4(1),
            ["u_opacity"] = new Vector4(1),
            ["u_time"] = new Vector4((float)elapsed),
            // The editor's ordinary Avatar uses the native reference rig scale.
            ["u_windIntensity"] = new Vector4(ordinaryAvatar ? GameAvatarMaterialCore.OrdinaryAvatarWindIntensity : 0),
            ["u_windScroll1"] = GameAvatarMaterialCore.GetWindScrollWithoutSources(elapsed),
        };
        foreach (var (name, value) in BuildAvatarDyeValues(part.DyeSource))
            values[name] = value;
        foreach (var (name, value) in GetAvatarLightingValues())
            values[name] = value;
        ApplyAvatarShaderOverrides(item, values);
        if (item.Definition.Type == "wing")
            values["u_energy"] = BuildAvatarWingEnergy(item, WingEnergySlider.Value)["u_energy"];
        return values;
    }

    private static Dictionary<string, Vector4> BuildAvatarWingEnergy(WardrobeEntry item, double charge)
    {
        var values = new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
        {
            ["u_energyCap"] = Vector4.One,
            ["u_energy"] = new Vector4((float)charge),
        };
        ApplyAvatarShaderOverrides(item, values, existingOnly: true);
        values["u_energy"] = Vector4.Clamp(values["u_energy"], Vector4.Zero,
            Vector4.Clamp(values["u_energyCap"], Vector4.Zero, Vector4.One));
        return values;
    }

    private static void ApplyAvatarShaderOverrides(WardrobeEntry item, Dictionary<string, Vector4> values, bool existingOnly = false)
    {
        if (item.Definition.ShaderParams is { Floats.Count: > 0 } shaderParameters)
            foreach (var parameter in shaderParameters.Floats)
                if (!string.IsNullOrWhiteSpace(parameter.Name) && float.IsFinite(parameter.Value)
                    && (!existingOnly || values.ContainsKey(parameter.Name)))
                    values[parameter.Name] = new Vector4(parameter.Value);
    }

    private static Vector4 GetAvatarBaseColor(OutfitDefinition definition) =>
        definition.Type is "body" or "wing" ? ToNativeOutfitColor(definition.BaseHsv) : Vector4.One;

    private static Vector4 ToNativeOutfitColor(float[]? hsv)
    {
        if (hsv is not { Length: 3 }) return Vector4.One;
        // OutfitDefs colors use the game's full-precision HSV conversion and RGB gamma 2.2.
        var rgb = GameColorMath.ToRgb(hsv[0], hsv[1] / 100d, hsv[2] / 100d);
        return new Vector4(MathF.Pow(rgb.X, 2.2f), MathF.Pow(rgb.Y, 2.2f), MathF.Pow(rgb.Z, 2.2f), 1);
    }

    private IReadOnlyDictionary<string, Vector4> GetAvatarLightingValues()
    {
        var azimuth = LightAzimuthSlider.Value * Math.PI / 180;
        var elevation = LightElevationSlider.Value * Math.PI / 180;
        var horizontal = Math.Cos(elevation);
        var direction = Vector3.Normalize(new Vector3(
            (float)(Math.Sin(azimuth) * horizontal),
            (float)Math.Sin(elevation),
            (float)(Math.Cos(azimuth) * horizontal)));
        var key = (float)KeyIntensitySlider.Value;
        var ambient = (float)AmbientIntensitySlider.Value;
        var fill = (float)FillIntensitySlider.Value;
        // Keep the editor's approximate probes below the clipping range; the
        // reference renderer applies a final HDR shoulder that this viewport
        // cannot reproduce scene-wide.
        var keyColor = new Vector3(1.0f, 0.95f, 0.88f) * (key * 0.7f);
        var skyColor = new Vector3(0.32f, 0.36f, 0.46f) * (ambient + fill) * 0.35f;
        var values = new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
        {
            // Sky defines this as the direction the light rays travel, opposite
            // to the vector from the scene toward the sun. Avatar shaders use
            // dot(N, -u_sunDir) for direct lighting.
            ["u_sunDir"] = new Vector4(-direction, 0),
            ["u_sunColor"] = new Vector4(keyColor, 0),
            ["u_averageSkyColor"] = new Vector4(skyColor, 0),
            ["u_averageSkyboxColor"] = new Vector4(skyColor, 0),
            ["u_averageProbeColor"] = GameAvatarProbeTexture.CreateAverageColor(skyColor),
        };
        // The Avatar vertex shader reads diffuse irradiance from the probe SH.
        // A uniform preview environment has only the Y00 coefficient.
        Span<Vector3> coefficients = stackalloc Vector3[9];
        coefficients.Clear();
        coefficients[0] = skyColor * (1f / 0.2820948f);
        GameAvatarProbeTexture.WriteSphericalHarmonics(values, coefficients);
        return values;
    }

    private static (Vector4 Color, float Apply, float IsDefault) ResolveAvatarDyeChannel(
        WardrobeEntry item, bool dyeable, DyeColorDefinition? dye, float[]? defaultHsv)
    {
        if (dyeable && dye is { Name: not "none", Hsv.Length: >= 3 }) return (GetDyeColor(dye), 1, 0);
        if (item.Definition.ColorOverride)
            return (ToNativeOutfitColor(defaultHsv), 1, 1);
        if (defaultHsv is { Length: >= 3 })
            return (ToLinearShaderColor(GameColorMath.FromHsvData(defaultHsv)), 0, 0);
        return (ToLinearShaderColor(GetItemRenderColor(item)), 0, 0);
    }

    private static Vector4 GetDyeColor(DyeColorDefinition? dye)
    {
        if (dye?.Hsv is not { Length: >= 3 } hsv) return Vector4.Zero;
        var rgb = GameColorMath.SrgbToLinear(GameColorMath.ToRgb(hsv[0], hsv[1] / 100d, hsv[2] / 100d));
        return new Vector4(rgb, 1);
    }

    private static Vector4 ToLinearShaderColor(Color color) => new(
        GameColorMath.SrgbToLinear(color.R / 255f),
        GameColorMath.SrgbToLinear(color.G / 255f),
        GameColorMath.SrgbToLinear(color.B / 255f),
        1);


    private IReadOnlyDictionary<string, Matrix4x4> BuildAvatarShaderMatrices()
    {
        var position = GameShaderCamera.Position;
        var look = GameShaderCamera.LookDirection;
        var eye = new Vector3((float)position.X, (float)position.Y, (float)position.Z);
        var target = eye + new Vector3((float)look.X, (float)look.Y, (float)look.Z);
        var upDirection = GameShaderCamera.UpDirection;
        var up = new Vector3((float)upDirection.X, (float)upDirection.Y, (float)upDirection.Z);
        var view = Matrix4x4.CreateLookAt(eye, target, up);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView((float)(GameShaderCamera.FieldOfView * Math.PI / 180),
            (float)SceneAspectRatio, (float)GameShaderCamera.NearPlaneDistance, (float)GameShaderCamera.FarPlaneDistance);
        var viewProjection = view * projection;
        Matrix4x4.Invert(viewProjection, out var inverseViewProjection);
        Matrix4x4.Invert(view, out var camera);
        return new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase)
        {
            // SPIRV-Cross emits row_major matrices and the game vertex shader
            // multiplies row vectors (mul(position, matrix)). System.Numerics
            // builds the same row-vector matrices, so transposing here moved
            // every vertex outside the clip volume and produced a blank frame.
            ["u_model"] = GameAvatarGeometryAdapter.NativeModelMatrix,
            ["u_view"] = view,
            ["u_proj"] = projection,
            ["u_viewProj"] = viewProjection,
            ["u_viewProjInv"] = inverseViewProjection,
            ["u_camMat"] = camera,
        };
    }

    private void Frame(Point3DCollection points)
    {
        if (points.Count == 0) return;
        var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X);
        var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
        var minZ = points.Min(p => p.Z); var maxZ = points.Max(p => p.Z);
        _target = new Point3D((minX + maxX) / 2, (minY + maxY) / 2, (minZ + maxZ) / 2);
        _distance = Math.Max(Math.Max(maxX - minX, maxY - minY), maxZ - minZ) * 2.5;
        if (_distance < 0.05) _distance = 2;
        CameraChanged();
    }

    private void Viewport_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not UIElement viewport || !viewport.CaptureMouse()) return;
        _orbiting = true;
        _lastMouse = e.GetPosition(SceneLayer);
    }
    private void Viewport_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not UIElement viewport) return;
        _orbiting = false;
        viewport.ReleaseMouseCapture();
    }
    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_orbiting || !ReferenceEquals(Mouse.Captured, sender)) return;
        var p = e.GetPosition(SceneLayer); var delta = p - _lastMouse; _lastMouse = p;
        _yaw += delta.X * 0.009; _pitch = Math.Clamp(_pitch - delta.Y * 0.009, -1.45, 1.45); CameraChanged();
    }
    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e) { _distance = Math.Clamp(_distance * Math.Exp(-e.Delta * 0.001), 0.05, 100000); CameraChanged(); }

    private void Lighting_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AmbientSceneLight is null || KeySceneLight is null || FillSceneLight is null
            || AmbientIntensitySlider is null || KeyIntensitySlider is null || FillIntensitySlider is null
            || LightAzimuthSlider is null || LightElevationSlider is null) return;

        AmbientSceneLight.Color = ScaleLight(Color.FromRgb(119, 125, 145), AmbientIntensitySlider.Value);
        KeySceneLight.Color = ScaleLight(Color.FromRgb(255, 244, 232), KeyIntensitySlider.Value);
        FillSceneLight.Color = ScaleLight(Color.FromRgb(119, 119, 187), FillIntensitySlider.Value);

        var azimuth = LightAzimuthSlider.Value * Math.PI / 180;
        var elevation = LightElevationSlider.Value * Math.PI / 180;
        var horizontal = Math.Cos(elevation);
        KeySceneLight.Direction = new Vector3D(-Math.Sin(azimuth) * horizontal, -Math.Sin(elevation), -Math.Cos(azimuth) * horizontal);
        FillSceneLight.Direction = new Vector3D(Math.Sin(azimuth + Math.PI / 2) * horizontal, Math.Sin(elevation * 0.45), Math.Cos(azimuth + Math.PI / 2) * horizontal);
        var avatarLighting = GetAvatarLightingValues();
        foreach (var (_, material) in _avatarMaterials) material.UpdateValues(avatarLighting);
    }

    private void WingEnergy_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        foreach (var (part, material) in _avatarMaterials)
            if (part.Item.Definition.Type == "wing") material.UpdateValues(BuildAvatarWingEnergy(part.Item, e.NewValue));
    }

    private static Color ScaleLight(Color source, double intensity) => Color.FromRgb(
        (byte)Math.Clamp(source.R * intensity, 0, 255),
        (byte)Math.Clamp(source.G * intensity, 0, 255),
        (byte)Math.Clamp(source.B * intensity, 0, 255));

    private void CameraChanged()
    {
        var cp = Math.Cos(_pitch);
        var direction = new Vector3D(cp * Math.Cos(_yaw), Math.Sin(_pitch), cp * Math.Sin(_yaw));
        Camera.Position = _target - direction * _distance;
        Camera.LookDirection = _target - Camera.Position;
        Camera.UpDirection = new Vector3D(0, 1, 0);
        if (GameShaderCamera is not null) UpdateGameShaderCamera();
    }

    private void UpdateGameShaderCamera()
    {
        var scale = GameAvatarGeometryAdapter.MeshToWorldScale;
        var position = Camera.Position;
        GameShaderCamera.Position = new Point3D(position.X * scale, position.Y * scale, position.Z * scale);
        GameShaderCamera.LookDirection = Camera.LookDirection * scale;
        GameShaderCamera.UpDirection = Camera.UpDirection;
        // WPF expresses this angle horizontally; Helix uses the vertical angle.
        GameShaderCamera.FieldOfView = GameAvatarFrameCamera.VerticalFieldOfViewDegrees(Camera.FieldOfView, SceneAspectRatio);
    }

    private double SceneAspectRatio => Math.Max(1, SceneLayer.ActualWidth) / Math.Max(1, SceneLayer.ActualHeight);
}
