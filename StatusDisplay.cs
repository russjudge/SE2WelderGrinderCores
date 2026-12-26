using System.Text;

namespace SE2WelderGrinderCores;

/// <summary>A block's place on its grid: the first cell it fills. The same on both sides of the game and after a load,
/// so it names a block in commands and saves.</summary>
internal readonly record struct Cell(int X, int Y, int Z)
{
    public override string ToString() => $"{X},{Y},{Z}";
}

/// <summary>How a Welder and Grinding Status Core's display looks. Immutable.</summary>
internal sealed record StatusLook
{
    public const float MinFontSize = 12, MaxFontSize = 64, DefaultFontSize = 24;
    public const double MinScrollSeconds = 1, MaxScrollSeconds = 15;
    public const string DefaultText = "#FFFFFF", DefaultBackground = "#0A0E14";

    public string TextColor { get; init; } = DefaultText;
    public string BackgroundColor { get; init; } = DefaultBackground;
    /// <summary>In the LCD's own unit: pixels of the screen's picture.</summary>
    public float FontSize { get; init; } = DefaultFontSize;
    /// <summary>How long each page (or line) stays before the next, when there is more than fits.</summary>
    public double ScrollSeconds { get; init; } = 4;
    /// <summary>A page at a time; otherwise a line at a time.</summary>
    public bool ScrollByPage { get; init; } = true;

    /// <summary>The same with every value in range: what the player typed may not be.</summary>
    public StatusLook Clamped() => this with
    {
        TextColor = Colors.TryParse(TextColor, out _, out _, out _) ? TextColor : DefaultText,
        BackgroundColor = Colors.TryParse(BackgroundColor, out _, out _, out _) ? BackgroundColor : DefaultBackground,
        FontSize = float.IsFinite(FontSize) ? Math.Clamp(FontSize, MinFontSize, MaxFontSize) : DefaultFontSize,
        ScrollSeconds = double.IsFinite(ScrollSeconds) ? Math.Clamp(ScrollSeconds, MinScrollSeconds, MaxScrollSeconds) : 4,
    };
}

/// <summary>What one status core shows its status on: a screen of a block on its own grid, and how.</summary>
/// <param name="Display">The display block's cell.</param>
/// <param name="Surface">Which of that block's screens (a cockpit has several).</param>
internal sealed record StatusSetup(Cell Display, int Surface, StatusLook Look);

/// <summary>One drone as a status core knows it: the last word it had from it, if any.</summary>
/// <param name="Name">The ship's name.</param>
/// <param name="Label">Its number on the status screen.</param>
/// <param name="Status">The last status heard; null = never heard.</param>
/// <param name="Live">Heard just now: its antenna reaches this grid.</param>
/// <param name="HeardAt">When the last word came.</param>
internal sealed record DroneWord(string Name, int Label, DroneStatus? Status, bool Live, DateTime HeardAt);

/// <summary>A status core's text before it is fitted to a screen: a few lines that always stay at the top, and the rest,
/// which scrolls when the screen is too small.</summary>
internal sealed record StatusPage(IReadOnlyList<string> Header, IReadOnlyList<string> Body);

/// <summary>Writes what the welder and grinder drones are doing, as a status core has heard it.</summary>
internal static class StatusText
{
    public const string Title = "WELDER AND GRINDER STATUS";

    /// <param name="hearing">Null when the grid can hear; else why not ("No working antenna on this ship").</param>
    public static StatusPage Compose(DateTime nowLocal, string? hearing, IReadOnlyList<DroneWord> welders, IReadOnlyList<DroneWord> grinders)
    {
        int all = welders.Count + grinders.Count, live = welders.Count(d => d.Live) + grinders.Count(d => d.Live);
        var header = new List<string> { $"{Title}   {nowLocal:HH:mm}" };
        if (hearing != null)
            header.Add(hearing);
        else if (all > 0)
            header.Add(live == all ? $"In contact with {(all == 1 ? "the drone" : $"all {all} drones")}" : $"In contact with {live} of {all} drone(s)");

        var body = new List<string>();
        if (all == 0)
        {
            body.Add("No welder or grinder drones.");
            body.Add("Put a Welder Core or a Grinder Core on a drone and switch it on; set it up on the terminal's Control page.");
            return new StatusPage(header, body);
        }
        if (welders.Count > 0)
        {
            var heard = welders.Where(d => d.Status != null).Select(d => d.Status!).ToList();
            body.Add($"WELDER DRONES - {heard.Count(s => s.Out)} of {welders.Count} out, {heard.Sum(s => s.Done)} block(s) done");
            foreach (var d in welders)
                Drone(body, d, nowLocal, s => $"done {s.Done}, left {s.Left}{Skipped(s)}, cargo {s.CargoPercent:0}%{Fuel(s.FuelPercent)}");
        }
        if (grinders.Count > 0)
        {
            if (body.Count > 0)
                body.Add("");
            var heard = grinders.Where(d => d.Status != null).Select(d => d.Status!).ToList();
            body.Add($"GRINDER DRONES - {heard.Count(s => s.Out)} of {grinders.Count} out, {heard.Sum(s => s.Trips)} load(s) brought home");
            foreach (var d in grinders)
                Drone(body, d, nowLocal, s => $"{(s.Target.Length > 0 ? $"target {s.Target}, " : "")}ground {s.Done}, left {s.Left}{Skipped(s)}, cargo {s.CargoPercent:0}%, loads {s.Trips}{Fuel(s.FuelPercent)}");
        }
        return new StatusPage(header, body);
    }

    private static string Skipped(DroneStatus s) => s.Unreachable.Count > 0 ? $", put off {s.Unreachable.Count}" : "";

    private static void Drone(List<string> body, DroneWord d, DateTime nowLocal, Func<DroneStatus, string> numbers)
    {
        if (d.Live && d.Status is { } s)
        {
            body.Add($"{d.Label}  {d.Name}{(s.Enabled ? "" : " (switched off)")}");
            body.Add($"  {s.Line}");
            if (s.Problem != null)
                body.Add($"  ! {s.Problem}");
            body.Add($"  {numbers(s)}");
            foreach (var why in s.Unreachable.Take(3))
                body.Add($"  put off: {why}");
            if (s.Unreachable.Count > 3)
                body.Add($"  ... and {s.Unreachable.Count - 3} more put off");
            return;
        }
        if (d.Status is { } was)
        {
            body.Add($"{d.Label}  {d.Name} - NO SIGNAL since {d.HeardAt.ToLocalTime():HH:mm} ({Ago(nowLocal - d.HeardAt.ToLocalTime())})");
            body.Add($"  last heard: {was.Line}");
            return;
        }
        body.Add($"{d.Label}  {d.Name} - NO SIGNAL, not heard from yet");
    }

    private static string Fuel(double percent) => double.IsNaN(percent) ? "" : $", fuel {percent:0}%";

    private static string Ago(TimeSpan t) => t.TotalMinutes < 1 ? "just now" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago" : $"{(int)t.TotalHours} h {t.Minutes} min ago";
}

/// <summary>
/// Fits a <see cref="StatusPage"/> to one screen: wraps its lines to the screen's width, and when they don't all fit,
/// keeps the header and scrolls the rest - a page or a line at a time, on a clock.
/// The screen wraps and cuts text itself, but can't scroll; so the lines sent are already short enough to fit.
/// </summary>
internal static class StatusPager
{
    /// <summary>The LCD font's (Noto Sans) line height per pixel of font size - ascent + descent, 1.362 - with a little
    /// to spare, and its average character width, for "about this many characters".</summary>
    public const double LineHeight = 1.40, CharWidth = 0.55;
    /// <summary>Lines are cut this much short of the screen's width: the widths below are estimates.</summary>
    private const double WidthMargin = 0.94;
    private const int HoldSteps = 2;   // line by line: how many steps it rests at the top and at the bottom

    /// <summary>What went on the screen.</summary>
    /// <param name="Total">Lines in all, after wrapping.</param>
    /// <param name="Fit">Lines the screen holds.</param>
    /// <param name="Where">"page 2 of 3", "lines 5-18 of 30"; empty when it all fits.</param>
    public readonly record struct Fitted(string Text, int Total, int Fit, int Columns, string Where);

    /// <summary>How many lines and characters a screen of this size holds at this font size.</summary>
    public static (int Rows, int Columns) Capacity(int width, int height, float fontSize, float padding)
    {
        double w = Math.Max(1, width - 2 * padding), h = Math.Max(1, height - 2 * padding);
        return (Math.Max(1, (int)(h / (fontSize * LineHeight))), Math.Max(12, (int)(w / (fontSize * CharWidth))));
    }

    /// <param name="seconds">A clock in seconds: the page shown follows it.</param>
    public static Fitted Fit(StatusPage page, int width, int height, float fontSize, float padding, StatusLook look, double seconds)
    {
        var (rows, columns) = Capacity(width, height, fontSize, padding);
        double em = Math.Max(1, width - 2 * padding) * WidthMargin / fontSize;   // the line's width in ems
        var header = page.Header.SelectMany(l => Wrap(l, em)).ToList();
        var body = page.Body.SelectMany(l => Wrap(l, em)).ToList();
        int total = header.Count + body.Count;
        if (total <= rows)
            return new Fitted(Join(header.Concat(body)), total, rows, columns, "");

        // On a small screen the header gives way: at most a third of it, so the drones still get most of each page.
        if (header.Count > rows / 3)
            header = header.Take(rows / 3).ToList();
        int room = rows - header.Count;   // at least 1: the header takes at most a third
        if (body.Count <= room)
            return new Fitted(Join(header.Concat(body)), header.Count + body.Count, rows, columns, "");   // fits once the header gave way
        long step = (long)Math.Floor(seconds / look.ScrollSeconds);
        int first, count = room;
        string where;
        if (look.ScrollByPage)
        {
            var pages = Pages(body, room);
            int index = (int)(step % pages.Count);
            (first, count) = pages[index];
            where = $"page {index + 1} of {pages.Count}";
        }
        else
        {
            int last = Math.Max(0, body.Count - room);   // the furthest it scrolls (more than 0: it didn't fit)
            int cycle = last + 1 + 2 * HoldSteps;
            int k = (int)(step % cycle);
            first = Math.Clamp(k - HoldSteps, 0, last);
            where = $"lines {first + 1}-{first + room} of {body.Count}";
        }
        var shown = body.Skip(first).Take(count).ToList();
        if (header.Count > 0)
            header[0] = Corner(header[0], where, em);
        return new Fitted(Join(header.Concat(shown)), total, rows, columns, where);
    }

    /// <summary>The body cut into pages of at most <paramref name="room"/> lines, between drones where it can be: a line
    /// that isn't indented starts something new (a drone, a heading), indented ones belong to it.</summary>
    private static List<(int First, int Count)> Pages(List<string> body, int room)
    {
        var starts = new List<int>();
        for (int i = 0; i < body.Count; i++)
            if (i == 0 || !body[i].StartsWith(' '))
                starts.Add(i);
        starts.Add(body.Count);
        var pages = new List<(int, int)>();
        int first = 0;
        while (first < body.Count)
        {
            // the furthest block end that still fits; a block bigger than a page is cut where the page ends
            int end = starts.Where(s => s > first && s - first <= room).DefaultIfEmpty(Math.Min(body.Count, first + room)).Max();
            pages.Add((first, end - first));
            first = end;
            while (first < body.Count && body[first].Length == 0)
                first++;   // a page doesn't start with an empty line
        }
        return pages.Count > 0 ? pages : new List<(int, int)> { (0, 0) };
    }

    /// <summary>The page number at the end of the first line, if there is room for it.</summary>
    private static string Corner(string line, string where, double em)
    {
        string tag = $"  [{where}]";
        return Width(line + tag) <= em ? line + tag : line;
    }

    /// <summary>One line cut into pieces no wider than <paramref name="em"/>, at spaces where it can be; the pieces after
    /// the first are indented two more than the line itself.</summary>
    public static IEnumerable<string> Wrap(string line, double em)
    {
        if (Width(line) <= em)
        {
            yield return line;
            yield break;
        }
        int indent = line.Length - line.TrimStart(' ').Length;
        string pad = new(' ', indent + 2);
        if (Width(pad) > em / 3)
            pad = "";
        string rest = line;
        bool first = true;
        while (rest.Length > 0)
        {
            string lead = first ? "" : pad;
            string text = first ? rest : rest.TrimStart(' ');
            if (Width(lead + text) <= em)
            {
                yield return lead + text;
                yield break;
            }
            // as many characters as fit, then back to the last space among them
            double w = Width(lead);
            int fits = 0;
            while (fits < text.Length && w + Glyph(text[fits]) <= em)
                w += Glyph(text[fits++]);
            int cut = fits < text.Length && text[fits] == ' ' ? fits                // it ends right at a space
                : text.LastIndexOf(' ', Math.Max(0, fits - 1));                    // the last space among those that fit
            if (cut <= (first ? indent : 0))
                cut = Math.Max(1, fits);   // one word longer than the line: break it
            yield return lead + text[..cut].TrimEnd();
            rest = text[cut..];
            first = false;
        }
    }

    /// <summary>A line's width in ems of the LCD font (Noto Sans), estimated per character.</summary>
    public static double Width(string text)
    {
        double w = 0;
        foreach (char c in text)
            w += Glyph(c);
        return w;
    }

    /// <summary>Noto Sans advance widths, in ems, near enough: narrow letters and punctuation, digits, wide capitals.</summary>
    private static double Glyph(char c) => c switch
    {
        ' ' or '\u00A0' => 0.26,
        >= '0' and <= '9' => 0.572,
        'i' or 'j' or 'l' or '\'' or '|' or '.' or ',' or ':' or ';' or '!' => 0.27,
        'f' or 't' or 'r' or 'I' or 'J' or '(' or ')' or '[' or ']' or '-' => 0.36,
        'm' or 'w' => 0.86,
        'M' or 'W' or '%' => 0.92,
        >= 'a' and <= 'z' => 0.57,
        >= 'A' and <= 'Z' => 0.68,
        _ => 0.62,
    };

    private static string Join(IEnumerable<string> lines) => LcdMarkup.Lines(lines);
}

/// <summary>
/// The LCD reads its text as Markdown (Markdig, no extensions): each newline starts a new line, but a blank line starts a
/// paragraph with half a line of space after it, leading spaces are dropped, and #, -, *, _, ` and the like do things.
/// What is sent must show exactly as written and take exactly one line per line, so: indents and empty lines are
/// no-break spaces (not blank to Markdown), and every punctuation mark Markdown could read is escaped.
/// </summary>
internal static class LcdMarkup
{
    private const char Nbsp = '\u00A0';

    /// <summary>Lines as the screen's text: one paragraph, a line each.</summary>
    public static string Lines(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (sb.Length > 0)
                sb.Append('\n');
            Line(sb, line);
        }
        return sb.ToString();
    }

    private static void Line(StringBuilder sb, string line)
    {
        string text = Plain(line).TrimEnd();   // two trailing spaces would be Markdown too
        int indent = text.Length - text.TrimStart(' ').Length;
        if (text.Length == 0)
        {
            sb.Append(Nbsp);   // an empty line that isn't blank
            return;
        }
        sb.Append(Nbsp, indent);
        // "12. " or "3) " at the start would be a numbered list
        int digits = 0;
        while (indent + digits < text.Length && char.IsAsciiDigit(text[indent + digits]))
            digits++;
        for (int i = indent; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\\' or '*' or '_' or '`' or '#' or '[' or ']' or '<' or '>' or '|' or '~' or '-' or '+' or '!' or '&' or '='
                || (digits > 0 && i == indent + digits && c is '.' or ')'))
                sb.Append('\\');
            sb.Append(c);
        }
    }

    /// <summary>Text the game would look up as a translation ("{Loc:...}") is kept as it is.</summary>
    public static string Plain(string text) => text.Replace("{Loc:", "{ Loc:", StringComparison.Ordinal);
}
