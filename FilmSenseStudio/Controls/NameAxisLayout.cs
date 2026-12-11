#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The layout of a plot's name axis (<see cref="ScatterPlot.XNames"/>): the names under their ticks, side by side
/// when they fit, else slanted with the end of each name under its tick. A slanted name that is too long is
/// shortened to the part that tells it from the other names, and where the ticks are closer than a line of text
/// only every second (third, ...) name is written. Plain geometry in canvas pixels: the plot measures the text and
/// places what this returns.
/// </summary>
internal static class NameAxisLayout
{
    public const double SlantDegrees = 45;

    private const double MaxWidth = 150;      // a slanted name longer than this is shortened (logical pixels)
    private const double StripShare = 0.36;   // the most of the canvas height the names take under the frame
    private const double Under = 4;           // the names start this far under the frame (logical pixels)
    private const string Gap = "…";           // stands for what a shortened name leaves out

    private static readonly double Sin = Math.Sin(SlantDegrees * Math.PI / 180);
    private static readonly double Cos = Math.Cos(SlantDegrees * Math.PI / 180);

    /// <summary>A name as written: its text (shortened where it had to be) and its measured size.</summary>
    public readonly record struct Label(string Text, double Width, double Height);

    /// <summary>The names of one axis: slanted or side by side, one entry per tick (null where the name is left
    /// out), and the depth they need under the frame (0 side by side: the one line every axis has room for).</summary>
    public sealed record Result(bool Slanted, IReadOnlyList<Label?> Labels, double Depth);

    /// <summary>Lays out <paramref name="names"/> for ticks at canvas X <paramref name="tickPx"/> (ascending, one
    /// per name).</summary>
    /// <param name="frameWidth">The plot frame's width: the room a single name has.</param>
    /// <param name="canvasHeight">The canvas height, which bounds the strip the names may take.</param>
    /// <param name="scale">Canvas pixels per logical pixel (an export's supersampling; 1 on screen).</param>
    /// <param name="measure">The size of a text in the tick font.</param>
    public static Result Fit(IReadOnlyList<string> names, IReadOnlyList<double> tickPx, double frameWidth,
        double canvasHeight, double scale, Func<string, (double Width, double Height)> measure)
    {
        var labels = new Label?[names.Count];
        if (names.Count == 0) return new Result(false, labels, 0);

        var sizes = names.Select(measure).ToList();
        double line = sizes.Max(s => s.Height), widest = sizes.Max(s => s.Width);

        // The room a name has beside its neighbors: the smallest distance between two ticks.
        double gap = frameWidth;
        for (int i = 1; i < tickPx.Count; i++) gap = Math.Min(gap, tickPx[i] - tickPx[i - 1]);

        if (widest + 10 * scale <= gap)
        {
            for (int i = 0; i < names.Count; i++) labels[i] = new Label(names[i], sizes[i].Width, sizes[i].Height);
            return new Result(false, labels, 0);
        }

        // Slanted lines of text keep about their height apart, so closer ticks have every second (third, ...) name.
        int every = Math.Max(1, (int)Math.Ceiling(0.85 * line / Math.Max(1e-6, gap * Sin)));
        // A name is as long as the strip under the frame allows (a share of the canvas height, at most MaxWidth) and
        // no longer than the room to its lower left, so that it starts inside the canvas.
        double under = Under * scale;
        double longest = Math.Min(MaxWidth * scale, (StripShare * canvasHeight - under - line * Cos) / Sin);
        longest = Math.Max(longest, 24 * scale);
        var (head, tail) = Shared(names);
        double depth = 0;
        for (int i = 0; i < names.Count; i += every)
        {
            double room = Math.Min(longest, (tickPx[i] - 2 * scale - line / 2 * Sin) / Cos);
            var label = sizes[i].Width <= room
                ? new Label(names[i], sizes[i].Width, sizes[i].Height)
                : Shorten(names[i], head, tail, room, measure);
            labels[i] = label;
            depth = Math.Max(depth, under + label.Width * Sin + label.Height * Cos);
        }

        return new Result(true, labels, depth + 2 * scale);
    }

    /// <summary>How many leading and how many trailing characters all the names have in common, in whole words and
    /// numbers ("wafer 10" and "wafer 11" share "wafer ", not "wafer 1"). Nothing for a single name.</summary>
    private static (int Head, int Tail) Shared(IReadOnlyList<string> names)
    {
        if (names.Count < 2) return (0, 0);
        string first = names[0];
        int shortest = names.Min(n => n.Length);
        int head = 0;
        while (head < shortest && names.All(n => n[head] == first[head])) head++;
        while (head > 0 && char.IsLetterOrDigit(first[head - 1])) head--;
        int tail = 0;
        while (tail < shortest - head && names.All(n => n[^(tail + 1)] == first[^(tail + 1)])) tail++;
        while (tail > 0 && char.IsLetterOrDigit(first[^tail])) tail--;
        return (head, tail);
    }

    /// <summary>
    /// The name shortened to fit <paramref name="room"/>, with "…" where something is left out. What tells the name
    /// from the others (everything between the <paramref name="head"/> and the <paramref name="tail"/> all names
    /// share) is kept: "SiO2 on Si wafer 07 after the anneal" becomes "SiO2 on Si wafer 07…", and in less room
    /// "…wafer 07…". That part goes in whole, with as much of the name before it as fits (what the number is a
    /// number of), then as much after it, and no cut-off word at either end. Where that part alone is too long, its
    /// two ends are kept ("98 nm SiO…B run 1").
    /// </summary>
    private static Label Shorten(string name, int head, int tail, double room, Func<string, (double Width, double Height)> measure)
    {
        int end = name.Length - tail;
        string Window(int from, int to) => (from > 0 ? Gap : string.Empty) + name[from..to] + (to < name.Length ? Gap : string.Empty);
        bool Fits(string candidate) => measure(candidate).Width <= room;
        static bool Joint(char c) => char.IsWhiteSpace(c) || c is '_' or '-' or '.' or ',';
        bool InWord(int at) => at > 0 && at < name.Length && char.IsLetterOrDigit(name[at - 1]) && char.IsLetterOrDigit(name[at]);

        string text;
        if (Fits(Window(head, end)))
        {
            int from = Fits(Window(0, end)) ? 0 : Lowest(Math.Min(1, head), head, a => Fits(Window(a, end)));
            int to = Fits(Window(from, name.Length)) ? name.Length
                : Highest(end, Math.Max(end, name.Length - 1), b => Fits(Window(from, b)));
            while (from < head && InWord(from)) from++;
            while (from < head && Joint(name[from])) from++;
            while (to > end && InWord(to)) to--;
            while (to > end && Joint(name[to - 1])) to--;
            text = Window(from, to);
        }
        else
        {
            string part = name[head..end];
            string Ends(int characters) => (head > 0 ? Gap : string.Empty) + part[..((characters + 1) / 2)] + Gap
                + part[^(characters / 2)..] + (tail > 0 ? Gap : string.Empty);
            // The most characters that fit, by halving: `fits` do (or is the one character that has to do), `over` do not.
            int fits = 1, over = part.Length;
            while (over - fits > 1)
            {
                int middle = (fits + over) / 2;
                if (Fits(Ends(middle))) fits = middle;
                else over = middle;
            }

            text = Ends(fits);
        }

        var (width, height) = measure(text);
        return new Label(text, width, height);
    }

    /// <summary>The smallest value in [low, high] for which <paramref name="ok"/> holds; it holds at
    /// <paramref name="high"/> and from some value on.</summary>
    private static int Lowest(int low, int high, Func<int, bool> ok)
    {
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (ok(middle)) high = middle;
            else low = middle + 1;
        }

        return high;
    }

    /// <summary>The largest value in [low, high] for which <paramref name="ok"/> holds; it holds at
    /// <paramref name="low"/> and up to some value.</summary>
    private static int Highest(int low, int high, Func<int, bool> ok)
    {
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (ok(middle)) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    /// <summary>
    /// Where a label goes for a tick at canvas X <paramref name="px"/>, under a frame whose lower edge is at
    /// <paramref name="frameBottom"/>: its upper left corner before any turn and, for a slanted name, the point it
    /// turns about by -<see cref="SlantDegrees"/> (measured from that corner). Side by side, a name is centered on
    /// its tick. Slanted, it turns about the middle of its right edge, which is under the tick: the text runs up to
    /// the tick from the lower left, and its upper right corner just clears the frame.
    /// </summary>
    public static (double Left, double Top, double PivotX, double PivotY) Place(Label label, double px,
        double frameBottom, bool slanted, double scale)
    {
        double top = frameBottom + Under * scale;
        return slanted
            ? (px - label.Width, top + label.Height / 2 * Cos - label.Height / 2, label.Width, label.Height / 2)
            : (px - label.Width / 2, top, 0, 0);
    }
}
