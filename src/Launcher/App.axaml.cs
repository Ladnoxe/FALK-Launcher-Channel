using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Falk.Launcher;

public partial class App : Application
{
    internal static Session? Session;
    internal static Page StartPage;
    internal static string? UpdateToken, UpdateParent;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d && Session is { } s)
        {
            Motion.Choose(s.Settings.Animations);
            var window = new MainWindow(new MainModel(s) { Current = MainModel.Nav[(int)StartPage] });
            // Reported only after the first frame: a launcher that cannot draw its window must be rolled back.
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() => s.ConfirmLauncherUpdate(UpdateToken, UpdateParent), DispatcherPriority.ApplicationIdle);
            d.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}

public partial class MainWindow : Window
{
    static readonly Geometry MaxIcon = Geometry.Parse("M0,0H12V12H0Z"), RestoreIcon = Geometry.Parse("M0,3H9V12H0ZM3,3V0H12V9H9");

    public MainWindow() => InitializeComponent();

    public MainWindow(MainModel model) : this()
    {
        DataContext = model;
        // Subpixel smoothing draws coloured fringes around the pixel font; pictures are always shown smaller than their files.
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        FitToScreen();
        model.PickChannel = async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = L.T("Канал обновлений FALK"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(L.T("Файл канала FALK")) { Patterns = ["*.json"] }]
            });
            return files.Count == 1 ? files[0].TryGetLocalPath() : null;
        };
        model.CopyText = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        model.PickFolder = async () =>
        {
            var r = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("Выберите папку") });
            return r.Count > 0 ? r[0].TryGetLocalPath() : null;
        };
        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.Source is Button || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2) Toggle(); else BeginMoveDrag(e);
        };
        MinButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxButton.Click += (_, _) => Toggle();
        CloseButton.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape && model.CloseDialog()) e.Handled = true; };
        // Windows places a maximized borderless window a few pixels beyond the screen edges.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == OffScreenMarginProperty) Root.Margin = OffScreenMargin;
            else if (e.Property == WindowStateProperty) MaxGlyph.Data = WindowState == WindowState.Maximized ? RestoreIcon : MaxIcon;
        };
        model.PropertyChanged += (_, e) => { if (e.PropertyName is "" or nameof(MainModel.LoginVisible)) FocusLogin(model); };
        bool closing = false;
        Closing += async (_, e) =>
        {
            if (!model.Busy) return;
            e.Cancel = true; // stop the work safely first, then close
            if (closing) return;
            closing = true;
            await model.StopAsync();
            Close();
        };
        model.GameStarted = () => WindowState = WindowState.Minimized;
        // The player must see why the game has gone.
        model.GameCrashed = () => { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); };
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(Width);
        page = model.Current.Page;
        model.PropertyChanged += (_, _) => Follow(model);
        AddHandler(KeyDownEvent, (_, _) => EndIntro(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Intro.PointerPressed += (_, e) => { EndIntro(); e.Handled = true; };
        if (Motion.On) Intro.IsVisible = true; // before the first frame, so the window does not blink
        Opened += async (_, _) => { PlayIntro(); await model.StartAsync(); };
    }

    /// <summary>In a usual window the status has a line of its own, otherwise the speed and the time left would be cut off.</summary>
    void Arrange(double width)
    {
        bool stacked = width < 1500;
        Grid.SetRow(StatusPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(StatusPanel, stacked ? 5 : 1);
        StatusPanel.Margin = stacked ? new(0, 0, 0, 14) : default;
        StatusPanel.MinHeight = stacked ? 64 : 0;
        Grid.SetColumn(CheckButton, stacked ? 0 : 1);
        CheckButton.HorizontalAlignment = stacked ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Left;
    }

    Page page;
    bool asked, signing;
    /// <summary>A page or a dialog that has just appeared moves into its place.</summary>
    void Follow(MainModel m)
    {
        if (m.Current.Page != page)
        {
            page = m.Current.Page;
            Motion.Enter(page switch { Page.Pack => PackPage, Page.Mods => ModsPage, Page.Settings => SettingsPage, _ => GamePage }, 0, 18);
        }
        if (m.LoginVisible != signing && (signing = m.LoginVisible)) { Motion.Run(LoginShade, 160, t => LoginShade.Opacity = t); Motion.Enter(LoginCard, 0, 26, 260); }
        if (m.HasQuestion != asked && (asked = m.HasQuestion)) { Motion.Run(QuestionShade, 160, t => QuestionShade.Opacity = t); Motion.Enter(QuestionCard, 0, 26, 260); }
    }

    void PlayIntro()
    {
        if (!Intro.IsVisible) return;
        Motion.Run(IntroLogo, 520, t => { IntroLogo.Opacity = t; IntroLogo.RenderTransform = t < 1 ? new ScaleTransform(0.7 + 0.3 * t, 0.7 + 0.3 * t) : null; });
        Motion.Enter(IntroName, 34, 0, 480, 220);
        Motion.Run(IntroLine, 900, t => IntroLine.Width = Math.Round(330 * t / 6) * 6, 260);
        Motion.Run(Intro, 380, t => Intro.Opacity = 1 - t, 1250, () => Intro.IsVisible = false);
        Settle(1250);
        DispatcherTimer.RunOnce(EndIntro, TimeSpan.FromSeconds(4)); // also when no frame is ever drawn
    }

    void EndIntro()
    {
        if (!Intro.IsVisible) return;
        Motion.Stop(Intro);
        Intro.IsVisible = false;
        Settle(0);
    }

    /// <summary>The parts of the first page come together from their own sides.</summary>
    void Settle(double delay)
    {
        Motion.Enter(SideBar, -60, 0, 420, delay);
        if (page != Page.Game) return;
        Motion.Enter(Banner, 0, 24, 420, delay + 60);
        Motion.Enter(ServerPanel, 50, 0, 420, delay + 140);
        Motion.Enter(BottomBar, 0, 46, 420, delay + 200);
    }

    bool loginShown;
    void FocusLogin(MainModel model)
    {
        if (model.LoginVisible == loginShown) return;
        loginShown = model.LoginVisible;
        if (loginShown) Dispatcher.UIThread.Post(() => NickBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>At 125–150 % scaling the usual window size is larger than a laptop screen.</summary>
    void FitToScreen()
    {
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } s) return;
        double w = s.WorkingArea.Width / s.Scaling, h = s.WorkingArea.Height / s.Scaling;
        MinWidth = Math.Min(MinWidth, w);
        MinHeight = Math.Min(MinHeight, h);
        Width = Math.Clamp(Width, MinWidth, w);
        Height = Math.Clamp(Height, MinHeight, h);
    }

    void Toggle() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
