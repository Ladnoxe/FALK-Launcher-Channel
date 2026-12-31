using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace Falk.Launcher;

/// <summary>New Year lights: a sagging wire with pixel bulbs that light up in turn. Decoration only, never takes clicks.</summary>
public sealed class Garland : Control
{
    const double Px = 3, Span = 150, Sag = 15;
    const int PerSpan = 3;
    static readonly Color[] Colors = [Color.Parse("#FFD24A"), Color.Parse("#FF5C5C"), Color.Parse("#6FE3FF"), Color.Parse("#6BE584")];
    static readonly IBrush Wire = new ImmutableSolidColorBrush(Color.Parse("#4F86B5")), Shine = new ImmutableSolidColorBrush(Avalonia.Media.Colors.White, 0.85);
    static readonly IBrush[] Lit = [.. Colors.Select(c => new ImmutableSolidColorBrush(c))];
    static readonly IBrush[] Unlit = [.. Colors.Select(c => new ImmutableSolidColorBrush(Color.FromRgb((byte)(c.R / 2), (byte)(c.G / 2), (byte)(c.B / 2))))];
    static readonly IBrush[] Glow = [.. Colors.Select(c => new ImmutableSolidColorBrush(c, 0.22))];

    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(0.9) };
    int phase;

    public Garland()
    {
        IsHitTestVisible = false;
        Height = 54;
        timer.Tick += (_, _) => { if (IsEffectivelyVisible) { phase ^= 1; InvalidateVisual(); } };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { timer.Stop(); base.OnDetachedFromVisualTree(e); }

    static double Snap(double v) => Math.Round(v / Px) * Px;

    public override void Render(DrawingContext g)
    {
        if (Bounds.Width < Span) return;
        double span = Bounds.Width / Math.Round(Bounds.Width / Span);
        double Y(double x) { double t = x % span / span; return Snap(4 * Sag * t * (1 - t)); }

        for (double x = 0; x < Bounds.Width; x += Px) g.FillRectangle(Wire, new Rect(x, Y(x), Px, Px * 1.5));
        double step = span / PerSpan;
        int i = 0;
        for (double at = step / 2; at < Bounds.Width; at += step, i++)
        {
            double x = Snap(at), y = Y(at) + Px;
            int c = i % Colors.Length;
            bool on = (i + phase) % 2 == 0;
            if (on) g.DrawEllipse(Glow[c], null, new Point(x + Px / 2, y + Px * 5), Px * 6, Px * 6);
            g.FillRectangle(Wire, new Rect(x - Px, y, Px * 3, Px * 2));
            var brush = on ? Lit[c] : Unlit[c];
            g.FillRectangle(brush, new Rect(x - Px * 2, y + Px * 3, Px * 5, Px * 3));
            g.FillRectangle(brush, new Rect(x - Px, y + Px * 2, Px * 3, Px * 6));
            if (on) g.FillRectangle(Shine, new Rect(x - Px, y + Px * 3, Px, Px * 2));
        }
    }
}

/// <summary>A strip of pixel snow lying on the upper edge of a panel or a button.</summary>
public sealed class SnowCap : Control
{
    const double Px = 3;
    static readonly int[] Depth = [2, 3, 3, 4, 3, 2, 2, 3, 2, 2, 3, 5, 4, 3, 2, 2, 3, 3, 2];
    static readonly IBrush Snow = new ImmutableSolidColorBrush(Color.Parse("#F2F9FF")), Shade = new ImmutableSolidColorBrush(Color.Parse("#A9D6F7"));

    public SnowCap() { IsHitTestVisible = false; Height = Px * 6; }

    public override void Render(DrawingContext g)
    {
        int n = (int)(Bounds.Width / Px / 2);
        double w = Bounds.Width / Math.Max(n, 1);
        for (int i = 0; i < n; i++)
        {
            double h = Depth[i % Depth.Length] * Px;
            // The ends are lower, so the snow looks heaped rather than cut off.
            double top = i == 0 || i == n - 1 ? Px : 0;
            g.FillRectangle(Snow, new Rect(i * w, top, w + 0.5, h - top));
            g.FillRectangle(Shade, new Rect(i * w, h, w + 0.5, Px));
        }
    }
}
