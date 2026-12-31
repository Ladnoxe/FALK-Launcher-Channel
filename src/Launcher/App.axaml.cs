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
        Opened += async (_, _) => await model.StartAsync();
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
