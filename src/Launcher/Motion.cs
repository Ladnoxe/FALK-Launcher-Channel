using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace Falk.Launcher;

/// <summary>Short movements of the window. When they are off, everything is simply at its place at once.</summary>
static class Motion
{
    /// <summary>Off until the real application turns it on, so tests and screenshots see the finished window.</summary>
    public static bool On { get; set; }

    /// <summary>The player's choice, unless Windows itself is told to show no animations.</summary>
    public static void Choose(bool wanted) => On = wanted && !(OperatingSystem.IsWindows() && SystemParametersInfoW(0x1042, 0, out int shown, 0) && shown == 0);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SystemParametersInfoW(uint action, uint a, out int value, uint b);

    static readonly ConditionalWeakTable<Visual, StrongBox<int>> Turns = [];

    /// <summary>Calls <paramref name="step"/> with 0…1 on every frame. A later movement of the same control replaces an unfinished one.</summary>
    public static void Run(Visual v, double ms, Action<double> step, double delay = 0, Action? done = null)
    {
        var turn = Turns.GetOrCreateValue(v);
        int mine = ++turn.Value;
        if (!On || TopLevel.GetTopLevel(v) is not { } top) { step(1); done?.Invoke(); return; }
        step(0);
        TimeSpan? start = null;
        void Frame(TimeSpan now)
        {
            if (turn.Value != mine) return;
            start ??= now;
            double t = ((now - start.Value).TotalMilliseconds - delay) / ms;
            step(Ease(Math.Clamp(t, 0, 1)));
            if (t < 1) top.RequestAnimationFrame(Frame); else done?.Invoke();
        }
        top.RequestAnimationFrame(Frame);
    }

    /// <summary>Jumps to the end of whatever is moving there.</summary>
    public static void Stop(Visual v) => Turns.GetOrCreateValue(v).Value++;

    static double Ease(double t) => 1 - Math.Pow(1 - t, 3);

    /// <summary>Comes in from the side with a fade.</summary>
    public static void Enter(Control c, double dx, double dy, double ms = 240, double delay = 0) => Run(c, ms, t =>
    {
        c.Opacity = t;
        c.RenderTransform = t < 1 ? new TranslateTransform(dx * (1 - t), dy * (1 - t)) : null;
    }, delay);
}

/// <summary>Pixel snow in front of the picture. It stands still while nobody looks: another window is in front, another page is open or the game is starting.</summary>
public sealed class SnowFall : Control
{
    public static readonly StyledProperty<bool> CalmProperty = AvaloniaProperty.Register<SnowFall, bool>(nameof(Calm));
    /// <summary>The computer is needed for something else.</summary>
    public bool Calm { get => GetValue(CalmProperty); set => SetValue(CalmProperty, value); }

    const double Px = 3;
    const int Flakes = 46;
    static readonly IBrush[] White = [.. new[] { 0.35, 0.6, 0.9 }.Select(o => new ImmutableSolidColorBrush(Color.Parse("#F2F9FF"), o))];
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly (double X, double Y, double Speed, double Sway, int Depth)[] flakes = new (double, double, double, double, int)[Flakes];
    double time;

    public SnowFall()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        var r = new Random(7);
        for (int i = 0; i < Flakes; i++)
        {
            int depth = i % 3;
            flakes[i] = (r.NextDouble(), r.NextDouble(), 0.035 + 0.03 * depth + 0.02 * r.NextDouble(), r.NextDouble() * Math.Tau, depth);
        }
        timer.Tick += (_, _) =>
        {
            if (!Motion.On || Calm || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not Window { IsActive: true }) return;
            time += timer.Interval.TotalSeconds;
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { timer.Stop(); base.OnDetachedFromVisualTree(e); }

    public override void Render(DrawingContext g)
    {
        double w = Bounds.Width, h = Bounds.Height;
        foreach (var f in flakes)
        {
            double y = (f.Y + f.Speed * time) % 1 * (h + 12) - 6, x = f.X * w + Math.Sin(time * 0.8 + f.Sway) * (6 + 5 * f.Depth);
            double size = f.Depth == 2 ? Px * 2 : Px;
            g.FillRectangle(White[f.Depth], new Rect(Math.Round(x / Px) * Px, Math.Round(y), size, size));
        }
    }
}

/// <summary>Light on the big button: now and then a gleam when the game can be started, running stripes while it starts.</summary>
public sealed class Gleam : Control
{
    public static readonly StyledProperty<bool> ReadyProperty = AvaloniaProperty.Register<Gleam, bool>(nameof(Ready));
    public static readonly StyledProperty<bool> WorkingProperty = AvaloniaProperty.Register<Gleam, bool>(nameof(Working));
    public bool Ready { get => GetValue(ReadyProperty); set => SetValue(ReadyProperty, value); }
    public bool Working { get => GetValue(WorkingProperty); set => SetValue(WorkingProperty, value); }

    const double Px = 4, Every = 4.2, Takes = 0.8;
    static readonly IBrush Light = new ImmutableSolidColorBrush(Colors.White, 0.20), Stripe = new ImmutableSolidColorBrush(Color.Parse("#9ADCFF"), 0.14);
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    double time = Every - 1.6;
    bool drawn;

    public Gleam()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        timer.Tick += (_, _) =>
        {
            if (!Motion.On || !(Ready || Working) || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not Window { IsActive: true }) { Clear(); return; }
            time += timer.Interval.TotalSeconds;
            if (Working || time % Every < Takes) { drawn = true; InvalidateVisual(); }
            else Clear();
        };
    }

    void Clear() { if (!drawn) return; drawn = false; InvalidateVisual(); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { timer.Stop(); base.OnDetachedFromVisualTree(e); }

    /// <summary>A slanted band in steps of one pixel of the picture.</summary>
    void Band(DrawingContext g, IBrush brush, double x, double width)
    {
        for (double y = 0; y < Bounds.Height; y += Px)
            g.FillRectangle(brush, new Rect(Math.Round((x + (Bounds.Height - y) * 0.6) / Px) * Px, y, width, Px));
    }

    public override void Render(DrawingContext g)
    {
        if (!drawn) return;
        double w = Bounds.Width, slant = Bounds.Height * 0.6;
        if (Working)
            for (double x = time * 46 % 48 - 48 - slant; x < w; x += 48) Band(g, Stripe, x, 24);
        else
        {
            double at = -slant - 60 + (w + slant + 120) * (time % Every / Takes);
            Band(g, Light, at, 28); Band(g, Light, at + 40, 8);
        }
    }
}
