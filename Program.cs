using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClaudeUsageWidget;

static class Program
{
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageWidget");
    // Written by statusline.js, which Claude Code runs as its status line command.
    public static readonly string UsageFile = Path.Combine(DataDir, "usage.json");
    public static readonly string SettingsFile = Path.Combine(DataDir, "settings.json");
    public static readonly string ExePath = Environment.ProcessPath!; // stays the launch path even after the file is moved aside
    public static bool RestartAfterExit;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest.Run();
        if (args.Contains("--statusline")) return StatusLine.Run(); // Claude Code runs this on every reply: no window, no waiting
        if (Installer.IsSetupCopy) { ApplicationConfiguration.Initialize(); return Installer.Run(); }
        UseLoginEnvironment();
        using (new Mutex(true, "ClaudeUsageWidget.SingleInstance", out bool first))
        {
            if (!first) return 0;
            ApplicationConfiguration.Initialize();
            Application.Run(new WidgetForm());
        }
        // After the mutex is gone, so the new copy doesn't think one is still running.
        if (RestartAfterExit) Process.Start(ExePath);
        return 0;
    }

    // Started from inside a Claude Code session (e.g. by Claude rebuilding it), the widget inherits that session's
    // variables (NO_COLOR, CLAUDECODE, its session id...), and so would every chat it opens: no colours, nested-session
    // behaviour. Swap them for the clean environment Windows gives a program started from Explorer.
    static void UseLoginEnvironment()
    {
        if (Environment.GetEnvironmentVariable("CLAUDECODE") == null) return;
        if (!Native.CreateEnvironmentBlock(out var block, System.Security.Principal.WindowsIdentity.GetCurrent().Token, false)) return;
        try
        {
            var fresh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // The block is "NAME=value\0" entries ending in an empty one. Names starting with '=' are hidden drive paths.
            for (var p = block; Marshal.PtrToStringUni(p) is { Length: > 0 } entry; p += (entry.Length + 1) * 2)
                if (entry.IndexOf('=') is var eq and > 0) fresh[entry[..eq]] = entry[(eq + 1)..];
            foreach (string name in Environment.GetEnvironmentVariables().Keys)
                if (!fresh.ContainsKey(name) && !name.StartsWith('=')) Environment.SetEnvironmentVariable(name, null);
            foreach (var (name, value) in fresh) Environment.SetEnvironmentVariable(name, value);
        }
        finally { Native.DestroyEnvironmentBlock(block); }
    }
}

record Limit(double Used, DateTimeOffset ResetsAt)
{
    public bool HasReset => DateTimeOffset.Now >= ResetsAt;
    // Claude Code stops sending a window once it resets, so until fresh data arrives a passed reset means 0%.
    public double UsedNow => HasReset ? 0 : Used;

    // When the limit fills at this window's average pace so far; null unless that comes before the reset.
    public DateTimeOffset? FullAt(TimeSpan window)
    {
        var elapsed = DateTimeOffset.Now - (ResetsAt - window);
        if (HasReset || Used is <= 0 or >= 100 || elapsed < window / 20) return null; // too early in the window to judge the pace
        var full = DateTimeOffset.Now + elapsed * ((100 - Used) / Used);
        return full < ResetsAt ? full : null;
    }
}

record Usage(Limit? Session, Limit? Week, DateTimeOffset UpdatedAt)
{
    public static Usage? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rate_limits", out var limits)) return null;
        var updated = root.TryGetProperty("updated_at", out var u) && u.ValueKind == JsonValueKind.Number ? (long)u.GetDouble() : 0;
        return new Usage(Read(limits, "five_hour"), Read(limits, "seven_day"), DateTimeOffset.FromUnixTimeSeconds(updated));
    }

    static Limit? Read(JsonElement limits, string name) =>
        limits.ValueKind == JsonValueKind.Object && limits.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object
        && w.TryGetProperty("used_percentage", out var p) && p.ValueKind == JsonValueKind.Number
        && w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.Number
            ? new Limit(Math.Clamp(p.GetDouble(), 0, 100), DateTimeOffset.FromUnixTimeSeconds((long)r.GetDouble()))
            : null;
}

static class Fmt
{
    public static string At(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        return local.Date == DateTime.Today ? $"{local:t}" : $"{local:ddd} {local:t}";
    }

    public static string Until(DateTimeOffset t)
    {
        var d = t - DateTimeOffset.Now;
        return d.TotalDays >= 1 ? $"{(int)d.TotalDays}d {d.Hours}h"
            : d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m"
            : $"{Math.Max(1, d.Minutes)}m";
    }

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m ago"
            : d.TotalDays < 1 ? $"{(int)d.TotalHours}h ago" : $"{(int)d.TotalDays}d ago";
    }

    public static string Detail(string label, Limit? l, TimeSpan window) =>
        l == null ? $"{label} · no data" : l.HasReset ? $"{label} · reset, waiting for data"
        : l.FullAt(window) is { } full ? $"{label} · full ~{At(full)} · resets {At(l.ResetsAt)}"
        : $"{label} · resets {At(l.ResetsAt)} ({Until(l.ResetsAt)})";

    static string Short(string label, Limit? l) =>
        l == null ? $"{label}: no data" : l.HasReset ? $"{label}: reset" : $"{label} {l.Used:0}% · resets {At(l.ResetsAt)} ({Until(l.ResetsAt)})";

    public static string Percent(Limit? l, bool remaining) =>
        l == null ? "–" : remaining ? $"{100 - l.UsedNow:0}% left" : $"{l.UsedNow:0}%";

    public static string Tooltip(Usage? u, string? error)
    {
        var text = error ?? (u == null ? "Claude usage: no data yet" :
            $"Claude usage\n{Short("5h", u.Session)}\n{Short("7d", u.Week)}\nupdated {Ago(u.UpdatedAt)}");
        return text.Length > 127 ? text[..127] : text; // NotifyIcon.Text throws above 127 chars
    }
}

static class Theme
{
    // Two looks, switched from the menu: Warcraft III (dark wood, bronze trim, gold titles, parchment text) or the plain dark card.
    public static bool Warcraft = true;
    static Color Pick(Color warcraft, Color simple) => Warcraft ? warcraft : simple;
    public static Color Bg => Pick(Color.FromArgb(22, 17, 13), Color.FromArgb(31, 30, 29));
    public static Color Fg => Pick(Color.FromArgb(250, 240, 214), Color.FromArgb(243, 239, 232));
    public static Color Muted => Pick(Color.FromArgb(0xcb, 0xb2, 0x87), Color.FromArgb(163, 158, 147));
    public static Color Track => Pick(Color.FromArgb(70, 55, 36), Color.FromArgb(58, 55, 51));
    public static Color Panel => Pick(Color.FromArgb(38, 29, 21), Color.FromArgb(41, 39, 37));
    public static Color Gold => Pick(Color.FromArgb(255, 206, 50), Fg);     // titles and highlights
    public static Color Bronze => Pick(Color.FromArgb(132, 100, 52), Track); // trim

    // How full a limit is, in three steps, the same as Fantasy Terminal's: green under 60 %, orange from 60 %, red
    // from 85 %. The Warcraft look in the game's quality colors (its bars shade them, light on top and dark below, as the
    // terminal's do), the plain look in the terminal's signal colors. tests/colors.test.mjs there checks they match.
    public static readonly string[] WarcraftLevels = ["#1eb300", "#d86a00", "#c4141e"];
    public static readonly string[] PlainLevels = ["#2bd45b", "#ff6a1a", "#ff3b4e"];
    public static Color Level(double used) => ColorTranslator.FromHtml((Warcraft ? WarcraftLevels : PlainLevels)[used < 60 ? 0 : used < 85 ? 1 : 2]);

    // A level's fill: its color, a little lighter at the start. Brush rect inflated by 1px: GDI+ gradients otherwise wrap
    // a stray end-colour pixel onto the start edge.
    public static LinearGradientBrush Gradient(RectangleF fill, double used, bool vertical) => vertical
        ? new(RectangleF.Inflate(fill, 0, 1), Shade(Level(used), 1.25f), Level(used), LinearGradientMode.Vertical)
        : new(RectangleF.Inflate(fill, 1, 0), Level(used), Shade(Level(used), 1.15f), LinearGradientMode.Horizontal);

    // The Warcraft bar's fill: the level's color (it used to be WoW's loading-bar blue until 80 %).
    public static Color BarFill(double used) => Level(used);

    // Lighter (k > 1) or darker (k < 1).
    public static Color Shade(Color c, float k) => Color.FromArgb(Math.Min(255, (int)(c.R * k)), Math.Min(255, (int)(c.G * k)), Math.Min(255, (int)(c.B * k)));
}

sealed class Settings
{
    public double Opacity { get; set; } = 0.92;
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool TopMost { get; set; } = true;
    public bool Shadow { get; set; } = true; // the Warcraft look's soft shadow under the card's iron
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }
    // Celebration
    public bool SoundOn { get; set; } = true;
    public int SoundVolume { get; set; } = 100;
    public string? SoundFile { get; set; } // null = the bundled confetti.mp3
    public bool ConfettiOn { get; set; } = true;
    public bool CelebrateSession { get; set; } = true;
    public bool CelebrateWeek { get; set; } = true;
    // Alerts
    public bool NotifyOnReset { get; set; } = true;
    public bool PulseHigh { get; set; } = true;
    // Display
    public bool ShowRemaining { get; set; }
    public bool Compact { get; set; }
    public bool ShowSession { get; set; } = true;
    public bool ShowWeek { get; set; } = true;
    public bool ShowChats { get; set; } = true;
    public bool WarnHigh { get; set; } = true;
    public bool Voices { get; set; } = true; // orc peon lines for chat and widget events
    public bool Warcraft { get; set; } = true; // the Warcraft III look; off is the plain dark card
    public bool OpenInTerminal { get; set; } = true; // chats open in Fantasy Terminal when it's installed
    public double Zoom { get; set; } = 1; // the card's size, set by dragging its corner grip
    public double ExtraWidth { get; set; } // added width (unscaled px), set by dragging the card's right edge
    public bool AskedForExtras { get; set; } // the Warcraft sounds and cursor popup has been shown once
    public List<string> Folded { get; set; } = []; // chat groups folded away in the panel
    public Dictionary<string, string>? Seen { get; set; } // per chat, its job's updatedAt when you last looked; null until the first list, which counts as all seen
    public string? LastFolder { get; set; } // where the last "+" chat started

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Program.SettingsFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        try { Directory.CreateDirectory(Program.DataDir); File.WriteAllText(Program.SettingsFile, JsonSerializer.Serialize(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

// Warcraft III look: frames from warcraftcn/ui (MIT, github.com/TheOrcDev/warcraftcn-ui) and the Cinzel font (OFL), in art\.
// A missing file falls back to a plain dark card and Segoe UI.
static class Art
{
    static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "art");
    public static readonly Image? Card = Load("card.png"), Panel = Load("panel.png"), Button = Load("button.png");
    // The part of each image that never repeats, per side, in the image's own pixels. The card keeps its hinges (x 59-189 and 332-462) and its top and bottom boards fixed; between the seams at y 150 and 600
    // its whole boards repeat. The panel keeps its corners and frame.
    public static readonly Padding CardEdge = new(200, 150, 208, 88), PanelEdge = new(76);

    // A loading bar after WoW's loading screen, drawn here rather than shipped as Blizzard's texture: a thin silver-rimmed
    // frame, a dark red-brown well, and a silver spearhead cap at each end. The fill goes in BarWell(box).
    static RectangleF BarTrack(RectangleF box) => RectangleF.FromLTRB(box.Left + box.Height * 0.62f, box.Top, box.Right - box.Height * 0.62f, box.Bottom);
    public static RectangleF BarWell(RectangleF box)
    {
        var track = BarTrack(box);
        float rim = Math.Max(2, box.Height * 0.2f), cap = box.Height * 0.38f; // clear of the rim, and of the caps' inner edge
        return RectangleF.FromLTRB(track.Left + cap, track.Top + rim, track.Right - cap, track.Bottom - rim);
    }

    public static void LoadingBar(Graphics g, RectangleF box)
    {
        var track = BarTrack(box);
        float line = Math.Max(1, box.Height / 14);
        using (var frame = new SolidBrush(Color.FromArgb(12, 10, 9))) g.FillRectangle(frame, track);
        var well = BarWell(box);
        using (var wood = new LinearGradientBrush(RectangleF.Inflate(well, 0, 1), Color.Black, Color.Black, LinearGradientMode.Vertical)
        {
            InterpolationColors = new ColorBlend { Colors = [Color.FromArgb(22, 9, 6), Color.FromArgb(46, 22, 13), Color.FromArgb(26, 11, 7)], Positions = [0f, 0.4f, 1f] },
        }) g.FillRectangle(wood, well);
        using (var top = new Pen(Color.FromArgb(168, 164, 156), line)) g.DrawLine(top, track.Left, track.Top + line / 2, track.Right, track.Top + line / 2);
        using (var bottom = new Pen(Color.FromArgb(96, 93, 88), line)) g.DrawLine(bottom, track.Left, track.Bottom - line / 2, track.Right, track.Bottom - line / 2);
        foreach (bool right in new[] { false, true }) Cap(g, right ? track.Right : track.Left, box.Top + box.Height / 2, box.Height / 2, right);
    }

    // A silver spearhead pointing outward over the track's end, with a dark hollow; drawn in units of half the bar's height.
    static void Cap(Graphics g, float x, float cy, float u, bool right)
    {
        using var body = new GraphicsPath();
        body.AddBezier(0.7f, -1.2f, -0.3f, -1.25f, -0.9f, -0.5f, -1.25f, 0);
        body.AddBezier(-1.25f, 0, -0.9f, 0.5f, -0.3f, 1.25f, 0.7f, 1.2f);
        body.AddBezier(0.7f, 1.2f, 0.45f, 0.6f, 0.45f, -0.6f, 0.7f, -1.2f);
        using var hollow = new GraphicsPath();
        hollow.AddPolygon(new PointF[] { new(-0.6f, 0), new(-0.05f, -0.45f), new(0.32f, 0), new(-0.05f, 0.45f) });
        using (var place = new Matrix(right ? -u : u, 0, 0, u, x, cy)) { body.Transform(place); hollow.Transform(place); }
        using (var silver = new LinearGradientBrush(RectangleF.Inflate(body.GetBounds(), 0, 1), Color.Black, Color.Black, LinearGradientMode.Vertical)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(232, 230, 224), Color.FromArgb(122, 120, 114), Color.FromArgb(196, 193, 186), Color.FromArgb(72, 70, 66)],
                Positions = [0f, 0.45f, 0.68f, 1f],
            },
        }) g.FillPath(silver, body);
        using (var outline = new Pen(Color.FromArgb(20, 18, 16), Math.Max(1, u / 8))) g.DrawPath(outline, body);
        using (var dark = new SolidBrush(Color.FromArgb(18, 12, 10))) g.FillPath(dark, hollow);
    }
    // The orc gauntlet: Blizzard's, so it only arrives with the opt-in download; until then, the normal cursor.
    static Cursor? cursor;
    public static Cursor Cursor => cursor ??= LoadCursor() ?? Cursors.Default;
    public static void ReloadCursor() => cursor = null;

    // Through Windows' own loader: WinForms' Cursor(file) drops a colour cursor's colours and shows it black.
    static Cursor? LoadCursor()
    {
        var file = Path.Combine(Dir, "orc.cur");
        var handle = File.Exists(file) ? Native.LoadCursorFromFile(file) : 0;
        return handle != 0 ? new Cursor(handle) : null;
    }

    // Cinzel only has Latin letters; anything else (a chat named in Cyrillic, say) falls back to Segoe UI instead of boxes.
    public static bool Covers(string text) => Theme.Warcraft && text.All(c => c <= 0x17F || c is '–' or '—' or '‘' or '’' or '“' or '”' or '…' or '•' or '·');
    static readonly PrivateFontCollection fonts = new();
    public static readonly FontFamily Serif = LoadFonts();

    static Image? Load(string name)
    {
        try { return Image.FromFile(Path.Combine(Dir, name)); }
        catch (Exception e) when (e is IOException or OutOfMemoryException) { return null; } // missing, or not an image
    }

    static FontFamily LoadFonts()
    {
        foreach (var file in new[] { "Cinzel-Regular.ttf", "Cinzel-Bold.ttf" })
            if (File.Exists(Path.Combine(Dir, file))) fonts.AddFontFile(Path.Combine(Dir, file));
        return fonts.Families.FirstOrDefault() ?? new FontFamily("Segoe UI");
    }

    public static Font Font(float px, bool bold = false) => Theme.Warcraft
        ? new(Serif, px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel)
        : new(bold ? "Segoe UI Semibold" : "Segoe UI", px, GraphicsUnit.Pixel);

    // Paints a frame image into d at scale k without stretching it. The fixed parts (corners, and the card's hinges) keep their
    // shape; the parts between them repeat: mirrored side to side, so the wood and iron run on without a seam, and straight
    // down, so the card's boards stay whole. `edge` is the fixed part on each side, in the image's own pixels.
    public static void Frame(Graphics g, Image? img, Rectangle d, Padding edge, float k, Color fallback)
    {
        if (img == null) { using var b = new SolidBrush(fallback); g.FillRectangle(b, d); return; }
        // On a box smaller than the fixed parts, shrink them instead of overlapping them.
        float kx = Math.Min(k, d.Width / (float)(edge.Left + edge.Right)), ky = Math.Min(k, d.Height / (float)(edge.Top + edge.Bottom));
        int[] dx = [d.Left, d.Left + (int)(edge.Left * kx), d.Right - (int)(edge.Right * kx), d.Right];
        int[] dy = [d.Top, d.Top + (int)(edge.Top * ky), d.Bottom - (int)(edge.Bottom * ky), d.Bottom];
        int[] sx = [0, edge.Left, img.Width - edge.Right, img.Width], sy = [0, edge.Top, img.Height - edge.Bottom, img.Height];
        using var clamp = new ImageAttributes();
        clamp.SetWrapMode(WrapMode.TileFlipXY); // no smeared edges on the fixed pieces
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                var dst = Rectangle.FromLTRB(dx[i], dy[j], dx[i + 1], dy[j + 1]);
                var src = Rectangle.FromLTRB(sx[i], sy[j], sx[i + 1], sy[j + 1]);
                if (dst.Width <= 0 || dst.Height <= 0 || src.Width <= 0 || src.Height <= 0) continue;
                if (i != 1 && j != 1) { g.DrawImage(img, dst, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, clamp); continue; }
                using var tiles = new TextureBrush(img, i == 1 ? WrapMode.TileFlipX : WrapMode.Tile, src);
                tiles.Transform = new Matrix(kx, 0, 0, ky, dst.X, dst.Y); // repeat from the piece's own corner, at the frame's scale
                g.FillRectangle(tiles, dst);
            }
    }
}

// Dark wood menus with gold text.
sealed class Wc3MenuRenderer() : ToolStripProfessionalRenderer(new Colors())
{
    sealed class Colors : ProfessionalColorTable
    {
        static readonly Color Wood = Color.FromArgb(24, 18, 13), Hover = Color.FromArgb(70, 50, 26);
        public override Color ToolStripDropDownBackground => Wood;
        public override Color ImageMarginGradientBegin => Wood;
        public override Color ImageMarginGradientMiddle => Wood;
        public override Color ImageMarginGradientEnd => Wood;
        public override Color MenuBorder => Theme.Bronze;
        public override Color MenuItemBorder => Theme.Bronze;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color SeparatorDark => Theme.Track;
        public override Color SeparatorLight => Wood;
        public override Color CheckBackground => Wood;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Fg : Theme.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.Gold;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) // a gold tick instead of the black system one
    {
        using var gold = new SolidBrush(Theme.Gold);
        using var font = new Font("Segoe UI Symbol", e.ImageRectangle.Height * 0.8f, GraphicsUnit.Pixel);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        e.Graphics.DrawString("✓", font, gold, e.ImageRectangle, center);
    }
}

// MCI plays mp3 with no extra dependency (SoundPlayer is wav-only). A missing file just stays silent.
static class Sound
{
    // Game sounds for chat and widget events: WoW interface sounds where they fit, Warcraft III orc lines for the rest
    // (both © Blizzard; the orc lines from the peon-ping project's pack, the WoW ones from wago.tools).
    public enum Voice { NewChat, Open, OpenFolder, NeedsInput, Failed, Removed, Busy, Annoyed, Explode, WeeklyReset, SessionReset,
        MenuOpen, MenuClose, CardShow, CardHide, OptionTick }
    static readonly Dictionary<Voice, string[]> Lines = new()
    {
        [Voice.NewChat] = ["PeonYes1"],            // the peon's "I can do that."
        [Voice.Open] = ["QuestLogOpen"],           // the quest log opening
        [Voice.OpenFolder] = ["BackpackOpen"],     // opening your bags
        [Voice.NeedsInput] = ["TellMessage"],      // a whisper
        [Voice.Failed] = ["QuestFailed"],
        [Voice.Removed] = ["PeonDeath"],           // the peon's death cry
        [Voice.Busy] = ["RaidWarning"],            // a limit passed 95%
        [Voice.Annoyed] = ["PeonAngry3"],          // "No time for play." (clicking the card over and over)
        [Voice.Explode] = ["explode"],             // the card bursting; ours, not the game's: swap sounds\explode.wav to change it
        [Voice.WeeklyReset] = ["QuestComplete"],   // the quest-complete fanfare
        [Voice.SessionReset] = ["LevelUp"],
        [Voice.MenuOpen] = ["MenuOpen"],
        [Voice.MenuClose] = ["MenuClose"],
        [Voice.CardShow] = ["CardShow"],           // the character sheet opening
        [Voice.CardHide] = ["CardHide"],
        [Voice.OptionTick] = ["OptionTick"],       // an options checkbox
    };
    // Where a WoW sound is missing (you add those yourself), an orc line from the opt-in download speaks instead; with neither,
    // or for the plain clicks (menu, show/hide, tick), it stays quiet.
    static readonly Dictionary<Voice, string[]> Fallbacks = new()
    {
        [Voice.Open] = ["PeonWhat1", "PeonWhat3"],       // "Yes?" / "What you want?"
        [Voice.OpenFolder] = ["PeonYes4"],               // "Okie dokie."
        [Voice.NeedsInput] = ["PeonWhat4", "PeonWhat2"], // "Something need doing?" / "Hmm?"
        [Voice.Failed] = ["PeonAngry4"],                 // "Me not that kind of orc!"
        [Voice.Busy] = ["PeonAngry2"],                   // "Me busy, leave me alone!"
        [Voice.WeeklyReset] = ["GruntYesAttack1", "GruntYesAttack2", "GruntWarcry1"], // "For the Horde!" / "Lok'tar ogar!" / "WAAAAGH!"
        [Voice.SessionReset] = ["GruntYesAttack1", "GruntYesAttack2", "GruntWarcry1"],
    };
    // Clicks and fanfares play at once; spoken lines wait their turn, one at a time like the game.
    static readonly HashSet<Voice> Immediate = [Voice.Explode, Voice.WeeklyReset, Voice.SessionReset,
        Voice.MenuOpen, Voice.MenuClose, Voice.CardShow, Voice.CardHide, Voice.OptionTick];
    static readonly HashSet<string> openVoices = [];
    static long lastVoice = -10_000;

    // Returns whether anything played.
    public static bool Say(Voice voice, int volume)
    {
        bool immediate = Immediate.Contains(voice);
        if (!immediate && Environment.TickCount64 - lastVoice < 1500) return false;
        string[] Present(string[]? n) => [.. (n ?? []).Where(x => File.Exists(Path.Combine(AppContext.BaseDirectory, "sounds", x + ".wav")))];
        var names = Present(Lines[voice]) is { Length: > 0 } own ? own : Present(Fallbacks.GetValueOrDefault(voice));
        if (names.Length == 0) return false;
        var name = names[Random.Shared.Next(names.Length)];
        var file = Path.Combine(AppContext.BaseDirectory, "sounds", name + ".wav");
        if (!openVoices.Contains(name))
        {
            if (Native.mciSendString($"open \"{file}\" type mpegvideo alias {name}", null, 0, 0) != 0) return false;
            openVoices.Add(name);
        }
        if (!immediate) lastVoice = Environment.TickCount64;
        Native.mciSendString($"setaudio {name} volume to {Math.Clamp(volume, 0, 100) * 10}", null, 0, 0);
        Native.mciSendString($"play {name} from 0", null, 0, 0);
        return true;
    }

    // The orc lines and the gauntlet cursor are Blizzard's, so the widget carries neither and never fetches them by itself:
    // only when the user asks, after being told what they are (see WidgetForm.OfferWarcraftExtras). They come from community
    // projects on GitHub, not from Blizzard, and each file is kept only if it matches the hash pinned here.
    const string CursorUrl = "https://raw.githubusercontent.com/TheOrcDev/warcraftcn-ui/c4cff745817de3d135ef56716338e6b3fa5fc7c4/components/ui/warcraftcn/assets/cursors/orc.cur",
        CursorSha256 = "d2974b616a208f4d8de9edee08da0229c74e48d0d184032eb160585f36071956";
    static readonly Dictionary<string, (string Path, string Sha256)> Pack = new()
    {
        ["PeonYes1"] = ("v1.0.0/peon", "a644ec5632e566df6c057e124319884b5123eea5d5f54b04280b097c2231cc0b"),
        ["PeonYes4"] = ("v1.0.0/peon", "89b9f19fec29fde3b513cc98bcf1614a6d264850f65e6816a4483ac49dc34cc2"),
        ["PeonWhat1"] = ("v1.0.0/peon", "d4f5696d9db6875c80c8dccf95f6d8047a4564b214be90792b8a766e313106a3"),
        ["PeonWhat2"] = ("v1.0.0/peon", "51d3de60bbb1973f291b7059dc1a8c0d44ff7f524d31881c4ab790c5a2922ef2"),
        ["PeonWhat3"] = ("v1.0.0/peon", "4e8197030f01cbaef968ddb9566f19bfd68b3af622748238a3049d218bb64eed"),
        ["PeonWhat4"] = ("v1.0.0/peon", "6ee4f9d9f9d2fede1f953a196de8875dba2ffefa0c5c732adad3de45bbaf090e"),
        ["PeonAngry2"] = ("v1.0.0/peon", "bbf910617a548e55a45d2a7ebc74e45fa18e8bc6a3004f84e6e1af94434b146d"),
        ["PeonAngry3"] = ("v1.0.0/peon", "cf68875ec1600020d304c4b3c23a0116509acbf8e61d67d30c6d6ffcb9f13b69"),
        ["PeonAngry4"] = ("v1.0.0/peon", "39493727ee0dc6f134ee1c666c63240c6c9df77bceb8b529b549aa980d3849df"),
        ["PeonDeath"] = ("v1.0.0/peon", "c46dd952a4dca36cc3e71b5594d6b102ad8366380ca411190e38290090d258c8"),
        ["GruntYesAttack1"] = ("v1.4.0/wc3_grunt", "2bc29c2804d03eade2761919fac3d973c84c2e00d4a8c118dbe758b55756b4eb"),
        ["GruntYesAttack2"] = ("v1.4.0/wc3_grunt", "5f92175ece107330b4006e9e0a1c1aae10e9ddb59b5ebf3f8e889933811f3b50"),
        ["GruntWarcry1"] = ("v1.4.0/wc3_grunt", "3eadbf03a8dc0672f2c73d2f8ab422d91cecfe277a937dc1d7b0ddcc6a395162"),
    };

    // Every orc line and stand-in can be fetched, and the pack holds nothing the widget no longer plays.
    public static bool PackCoversLines
    {
        get
        {
            var orc = Lines.Values.Concat(Fallbacks.Values).SelectMany(n => n).Where(n => n.StartsWith("Peon") || n.StartsWith("Grunt")).ToHashSet();
            return orc.SetEquals(Pack.Keys);
        }
    }

    // Every Blizzard file the opt-in download brings: the orc lines and the cursor, with where each goes and comes from.
    static IEnumerable<(string File, string Url, string Sha256)> Extras =>
        Pack.Select(p => (Path.Combine("sounds", p.Key + ".wav"), $"https://raw.githubusercontent.com/PeonPing/og-packs/{p.Value.Path}/sounds/{p.Key}.wav", p.Value.Sha256))
            .Append((Path.Combine("art", "orc.cur"), CursorUrl, CursorSha256));
    public static bool HasExtras => Extras.All(x => File.Exists(Path.Combine(AppContext.BaseDirectory, x.File)));

    // Downloads what's missing; returns whether everything is there afterwards.
    public static async Task<bool> FetchExtras()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            foreach (var (file, url, sha) in Extras.Where(x => !File.Exists(Path.Combine(AppContext.BaseDirectory, x.File))))
            {
                var bytes = await http.GetByteArrayAsync(url);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha) continue; // changed or tampered with: not kept
                var target = Path.Combine(AppContext.BaseDirectory, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, bytes);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException) { } // offline or read-only
        return HasExtras;
    }

    public static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "confetti.mp3");
    static string? openFile;

    // A custom file that's gone falls back to the bundled one.
    public static void Play(string? file, int volume)
    {
        file = File.Exists(file) ? file : FilePath;
        if (file != openFile)
        {
            Close();
            if (Native.mciSendString($"open \"{file}\" type mpegvideo alias pop", null, 0, 0) == 0) openFile = file;
        }
        if (openFile == null) return;
        Native.mciSendString($"setaudio pop volume to {Math.Clamp(volume, 0, 100) * 10}", null, 0, 0); // MCI volume is 0-1000
        Native.mciSendString("play pop from 0", null, 0, 0);
    }

    public static void Close()
    {
        if (openFile != null) Native.mciSendString("close pop", null, 0, 0);
        openFile = null;
        foreach (var name in openVoices) Native.mciSendString($"close {name}", null, 0, 0);
        openVoices.Clear();
    }
}

// Claude Code's status line command for an installed copy, so it needs no Node: the same job as statusline.js.
// Saves the plan's limits and each chat's context use for the widget, and prints a short status line.
static class StatusLine
{
    public static int Run()
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var (usage, context, sessionId, line) = Parse(stdin.ReadToEnd());
        if (usage != null) Save(Program.UsageFile, usage);
        if (context != null) Save(Path.Combine(Chats.ContextDir, sessionId + ".json"), context);
        using var stdout = Console.OpenStandardOutput(); // a WinExe has no console, but piped output still works
        stdout.Write(Encoding.UTF8.GetBytes(line));
        return 0;
    }

    public static (JsonObject? Usage, JsonObject? Context, string SessionId, string Line) Parse(string input)
    {
        JsonObject? data = null;
        try { data = JsonNode.Parse(input) as JsonObject; } catch (JsonException) { }
        static JsonNode? At(JsonNode? node, string key) => node is JsonObject o ? o[key] : null;
        static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        static string Pct(double p) => $"{Math.Round(p, MidpointRounding.AwayFromZero)}%";

        var limits = At(data, "rate_limits") as JsonObject;
        var ctx = Num(At(At(data, "context_window"), "used_percentage"));
        var sessionId = Str(At(data, "session_id")) ?? "";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var usage = limits == null ? null : new JsonObject { ["rate_limits"] = limits.DeepClone(), ["updated_at"] = now };
        // One file per chat, so parallel sessions never overwrite each other. The id becomes a file name, so it must be plain.
        var context = ctx is double c && Regex.IsMatch(sessionId, @"^[\w-]+$")
            ? new JsonObject { ["used_percentage"] = c, ["updated_at"] = now } : null;
        string?[] parts =
        [
            Str(At(At(data, "model"), "display_name")),
            ctx is double x ? $"ctx {Pct(x)}" : null,
            Num(At(At(limits, "five_hour"), "used_percentage")) is double h ? $"5h {Pct(h)}" : null,
            Num(At(At(limits, "seven_day"), "used_percentage")) is double w ? $"7d {Pct(w)}" : null,
        ];
        return (usage, context, sessionId, string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p))));
    }

    // Write then rename, so the widget never reads half a file (several sessions may write at once).
    static void Save(string file, JsonObject data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = $"{file}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, data.ToJsonString());
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the line must still print if the file is busy
    }
}

// The one-file setup: an exe with no art\ beside it is the installer. After asking, it puts the widget in the user's
// programs folder (art and our own sounds come out of the exe; Blizzard's are fetched later), points Claude Code's status
// line at it, starts it with Windows and launches it.
static class Installer
{
    public static bool IsSetupCopy => !Directory.Exists(Path.Combine(AppContext.BaseDirectory, "art"));
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClaudeUsageWidget");
    static string Exe => Path.Combine(Dir, "ClaudeUsageWidget.exe");
    static string SettingsPath => Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "settings.json");
    public static string StatusCommand(string exe) => $"\"{exe.Replace('\\', '/')}\" --statusline";
    static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // Claude Code's settings with the status line pointed at the widget and every other setting kept, and the command it replaces.
    public static (string Json, string? Replaced) WithStatusLine(string? settings, string command)
    {
        var root = (settings == null ? new JsonObject() : JsonNode.Parse(settings, null, Lenient) as JsonObject)
            ?? throw new JsonException("settings.json isn't a JSON object");
        var replaced = (root["statusLine"] as JsonObject)?["command"]?.ToString();
        root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = command };
        return (root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), replaced == command ? null : replaced);
    }

    public static int Run()
    {
        try
        {
            var settings = File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath) : null;
            var (json, replaced) = WithStatusLine(settings, StatusCommand(Exe));
            var ask = "Install Fantasy Widget for Claude Code?\n\n" +
                $"• Into {Dir}\n" +
                "• Claude Code's status line will hand it your usage" +
                (replaced != null ? $", replacing your current one ({replaced}). Your settings are backed up first." : ".") + "\n" +
                "• It starts with Windows (switch that off in its menu).\n\n" +
                "Needs Claude Code on a Pro or Max plan.";
            if (MessageBox.Show(ask, "Fantasy Widget for Claude Code", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return 0;

            Directory.CreateDirectory(Dir);
            // An installed copy may be running: Windows won't overwrite it but will rename it, and it restarts into the new one.
            if (File.Exists(Exe))
            {
                try { File.Delete(Exe + ".old"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                File.Move(Exe, Exe + ".old", overwrite: true);
            }
            File.Copy(Program.ExePath, Exe);
            var assembly = typeof(Installer).Assembly;
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("payload/")))
            {
                var target = Path.Combine(Dir, name["payload/".Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var from = assembly.GetManifestResourceStream(name)!;
                using var to = File.Create(target);
                from.CopyTo(to);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            if (settings != null) File.Copy(SettingsPath, SettingsPath + ".before-claude-usage-widget", overwrite: true);
            File.WriteAllText(SettingsPath, json);
            Startup.Set(true, Exe);
            Process.Start(Exe); // exits at once if a copy already runs; that one restarts into the new exe by itself
            MessageBox.Show("Installed and running. Your numbers appear after Claude Code's next reply.", "Fantasy Widget for Claude Code");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            MessageBox.Show($"Couldn't install: {e.Message}", "Fantasy Widget for Claude Code", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

// "Launch at Windows startup" is a value under HKCU\...\Run pointing at this exe.
// Task Manager's Startup apps switch is kept separately, under StartupApproved (first byte 2 = on).
static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "ClaudeUsageWidget",
        ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    static string Command(string exe) => $"\"{exe}\"";

    // Ticked only when login starts this very exe (not an older copy elsewhere) and Task Manager hasn't switched it off.
    public static bool Enabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return string.Equals(run?.GetValue(Name) as string, Command(Program.ExePath), StringComparison.OrdinalIgnoreCase)
                && (approved?.GetValue(Name) is not byte[] { Length: > 0 } flags || flags[0] == 2);
        }
        set => Set(value, Program.ExePath);
    }

    public static void Set(bool on, string exe)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            if (on) run.SetValue(Name, Command(exe)); else run.DeleteValue(Name, throwOnMissingValue: false);
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(Name, throwOnMissingValue: false); // no entry = on
    }
}

// Background Claude Code chats, from the CLI's scripting output (`claude agents --json --all`).
static class Chats
{
    public record Chat(string Id, string Name, string State, string Cwd, string SessionId = "", double? Context = null, string Detail = "", string UpdatedAt = "");

    // statusline.js saves each chat's context use here, one file per session id.
    public static readonly string ContextDir = Path.Combine(Program.DataDir, "context");

    // Each CLI run costs ~0.2 s of CPU, so the widget re-reads only when a job's state file in here changes.
    public static readonly string JobsDir = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "jobs");

    // Runs the CLI hidden; null if it couldn't start or hung. On a hang it kills only the CLI itself,
    // never its process tree, which can include the service that runs every background chat.
    public static async Task<(int Exit, string Out, string Err)?> Run(string folder, params string[] args)
    {
        using var p = new Process { StartInfo = new("claude", args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 } };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // a hung CLI must not block later refreshes
        try
        {
            p.Start();
            Task<string> stdout = p.StandardOutput.ReadToEndAsync(timeout.Token), stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch (InvalidOperationException) { }
            return null;
        }
        catch (Win32Exception) { return null; } // no claude on PATH
    }

    // The CLI's error is its last line (a sign-in warning can come first).
    public static string LastLine(string? text) =>
        text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "claude didn't run";

    public static async Task<List<Chat>?> Load()
    {
        var r = await Run("", "agents", "--json", "--all");
        try { return r is { Exit: 0 } ? Parse(r.Value.Out) : null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; } // output format changed
    }

    public static List<Chat> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        // Only background chats can be opened with `claude attach`. The id goes on a command line, so it must be plain.
        return [.. doc.RootElement.EnumerateArray()
            .Where(s => Str(s, "kind") == "background")
            .Select(s => new Chat(Str(s, "id"), ShortName(Str(s, "name")), LiveState(Str(s, "state"), Str(s, "status")), Str(s, "cwd"), Str(s, "sessionId")))
            .Where(c => c.Id.Length > 0 && c.Id.All(char.IsAsciiLetterOrDigit))];
    }

    // What a chat is doing now. "state" is its job's last recorded one and goes stale: a chat reopened, or a turn ended by
    // a usage limit, can stay "working" while it sits idle at its prompt. A chat whose process is running also has a live
    // "status" (busy, waiting for you, idle), and that wins. The same as Fantasy Terminal reads it.
    public static string LiveState(string state, string status) => status switch
    {
        "busy" => "working",
        "waiting" => "blocked",
        "idle" when state is "working" or "running" => "done",
        _ => state,
    };

    // An unnamed chat is named after its first prompt, which can be a whole pasted log (GDI+ can't draw ~40k chars).
    // Emoji go too: GDI+ draws them as empty boxes.
    static string ShortName(string name)
    {
        var line = name.Split('\n', 2)[0];
        line = Regex.Replace(new string([.. line.Where(c => !char.IsSurrogate(c) && c is not ('️' or '‍'))]), " {2,}", " ").Trim();
        return line.Length > 120 ? line[..120] + "…" : line;
    }

    // Null until the chat has refreshed its status line with the current statusline.js.
    public static double? ReadContext(Chat c)
    {
        if (c.SessionId.Length == 0 || !c.SessionId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) return null; // it becomes a file name
        try
        {
            using var doc = JsonDocument.Parse(WidgetForm.ReadShared(Path.Combine(ContextDir, c.SessionId + ".json")));
            return doc.RootElement.TryGetProperty("used_percentage", out var p) && p.ValueKind == JsonValueKind.Number ? Math.Clamp(p.GetDouble(), 0, 100) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    // shortcut: what the chat is doing now comes from Claude Code's internal job file, not a documented interface;
    // if its format changes the line just disappears. Switch over if `claude agents --json` starts reporting it.
    // What the chat is doing now, and when its job last changed (which stays put while a finished chat sits idle).
    public static (string Detail, string UpdatedAt) ReadJob(Chat c)
    {
        try
        {
            using var doc = JsonDocument.Parse(WidgetForm.ReadShared(Path.Combine(JobsDir, c.Id, "state.json"))); // Id is checked plain in Parse
            string Text(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            return (ShortName(Text("detail")), Text("updatedAt"));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { return ("", ""); }
    }

    public static string Tooltip(Chat c, bool unread = false) =>
        $"{(c.Name.Length > 0 ? c.Name : c.Id)}\n{Status(c.State).Text}{(unread ? " (since you last looked)" : "")} · " +
        (c.Context is double ctx ? $"context {ctx:0}%{(ctx >= 80 ? " (nearly full: /compact or start a new chat)" : "")}" : "context: no data yet") +
        (c.Detail.Length > 0 && c.Detail != c.Name ? $"\n{c.Detail}" : "") +
        (c.Cwd.Length > 0 ? $"\n{ProjectName(c.Cwd)} · {c.Cwd}" : "") +
        "\nClick: open · Middle-click: folder · Right-click: more";

    // A folder's short name; the home folder reads as "Home", not as the user's name.
    public static string ProjectName(string cwd) =>
        Regex.IsMatch(cwd, @"^[A-Za-z]:[\\/]Users[\\/][^\\/]+[\\/]?$") ? "Home" : cwd.Split('\\', '/').LastOrDefault(p => p.Length > 0) ?? cwd;

    static bool IsOver(Chat c) => c.State is "done" or "stopped";

    // Finished since you last looked: a done chat whose job last changed at another time than when you last opened it
    // (or marked it read). seen: per chat, the job's updatedAt you last saw.
    public static bool Unread(Chat c, IReadOnlyDictionary<string, string>? seen) =>
        c.State == "done" && c.UpdatedAt.Length > 0 && (seen?.GetValueOrDefault(c.Id) ?? "") != c.UpdatedAt;

    // Running and waiting chats, plus finished ones you haven't looked at since. Needs-input first, then unread, then working.
    public static List<Chat> Visible(List<Chat> all, IReadOnlyDictionary<string, string>? seen) =>
        [.. all.Where(c => !IsOver(c) || Unread(c, seen)).OrderBy(c => c.State switch { "blocked" => 0, "done" => 1, "working" or "running" => 3, _ => 2 })
            .ThenByDescending(c => c.UpdatedAt, StringComparer.Ordinal)]; // latest activity first: long-forgotten chats sink

    // The states' colors, per look, as Fantasy Terminal draws them: the game's item-quality colors in the Warcraft
    // look (legendary, red, uncommon, rare), saturated signal colors in the plain one.
    public static readonly string[] WarcraftStates = ["#ff8000", "#ff3b2f", "#1eff00", "#2c95ff"];
    public static readonly string[] PlainStates = ["#ff6a1a", "#ff3b4e", "#2bd45b", "#3b82ff"];
    static Color StateColor(int i) => ColorTranslator.FromHtml((Theme.Warcraft ? WarcraftStates : PlainStates)[i]);
    public static (string Text, Color Color) Status(string state) => state switch
    {
        "blocked" => ("needs input", StateColor(0)),
        "failed" => ("failed", StateColor(1)),
        "done" => ("done", StateColor(2)),
        "working" or "running" => ("working", StateColor(3)),
        _ => (state, Theme.Muted),
    };

    // The chat's window brought forward if one is already attached to it (opened by the widget or by hand); otherwise
    // a new PowerShell window in the chat's folder, attached to the chat, which stays open after you detach.
    // In Fantasy Terminal when it's installed and chosen: a wow-claude-terminal: link, which it registers each time it
    // runs (its one window shows the chat, wherever it's installed). Otherwise as before: the chat's window brought
    // forward if one is attached to it, or a new PowerShell window.
    public static void Open(Chat c, bool inTerminal)
    {
        if (inTerminal && WowTerminal() != null) { Process.Start(new ProcessStartInfo(Link(c.Id)) { UseShellExecute = true }); return; }
        if (AttachedWindow(c.Id) is not 0 and var window) { Native.Focus(window); return; }
        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoLogo -NoExit -Command claude attach {c.Id}")
            { UseShellExecute = true, WorkingDirectory = Directory.Exists(c.Cwd) ? c.Cwd : "" });
    }

    public static string Link(string id) => $"wow-claude-terminal://chat/{id}";

    // Fantasy Terminal's exe if it's installed: its link scheme registered, pointing at an exe that's there; else null.
    public static string? WowTerminal()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\wow-claude-terminal\shell\open\command");
        return ExeOf(key?.GetValue("") as string) is { } exe && File.Exists(exe) ? exe : null;
    }

    // The program a registered command line runs: "C:\path\app.exe" "%1" is C:\path\app.exe.
    public static string? ExeOf(string? command) =>
        command is null ? null : Regex.Match(command, "^\\s*\"([^\"]+)\"|^\\s*(\\S+)") is { Success: true } m ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;

    // The window of a running `claude attach <id>`, or 0. A window whose claude has exited doesn't count: it shows a prompt, not the chat.
    // shortcut: a Windows Terminal window with several tabs comes forward on whichever tab is showing; the widget opens one window per chat.
    static nint AttachedWindow(string id)
    {
        foreach (var p in Process.GetProcessesByName("claude"))
            using (p)
                if (Native.CommandLine(p.Id) is { } cmd && IsAttach(cmd, id) && Native.ConsoleWindowOf(p.Id) is not 0 and var window) return window;
        return 0;
    }

    // The chats open in a window right now: every running `claude attach <id>`.
    public static HashSet<string> AttachedIds()
    {
        var ids = new HashSet<string>();
        foreach (var p in Process.GetProcessesByName("claude"))
            using (p)
                if (Native.CommandLine(p.Id) is { } cmd && AttachId(cmd) is { } id) ids.Add(id);
        return ids;
    }

    // The chat a `claude attach <id>` command line is attached to, or null.
    public static string? AttachId(string commandLine) => Regex.Match(commandLine, @"\sattach\s+""?([A-Za-z0-9]+)") is { Success: true } m ? m.Groups[1].Value : null;

    public static bool IsAttach(string commandLine, string id) => Regex.IsMatch(commandLine, $@"\sattach\s+""?{Regex.Escape(id)}""?(\s|$)");
}

sealed class WidgetForm : Form
{
    readonly Settings settings = Settings.Load();
    readonly NotifyIcon tray = new() { Text = "Fantasy Widget" };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly System.Windows.Forms.Timer pulseTimer = new() { Interval = 40 }; // animates the pulse and the marks; runs only while something moves
    readonly List<Action> menuRefreshers = []; // re-sync every check mark when a menu opens
    readonly ContextMenuStrip menu;
    const double PulseAt = 90;
    readonly FileSystemWatcher? jobsWatcher;
    bool animate = true; // Windows animations on: the marks move
    List<Chats.Chat> chats = []; // listed in the panel at the bottom of the card
    List<Chats.Chat> allChats = []; // every background chat, for the "+" box's folder list
    readonly Dictionary<string, double> lastUsed = []; // per limit, to warn when it crosses 80% / 95%
    readonly Dictionary<string, string> chatStates = []; // last seen state per chat, to voice changes
    string tipText = "";
    Bitmap? frameCache; // the frame images scaled to the card, redrawn only when its size or panel changes
    (Size, bool, float, bool, bool) frameKey;
    volatile bool chatsDirty = true; // set from the watcher's thread
    bool chatsLoading;
    DateTime chatsLoadedAt;
    readonly ToolTip chatTip = new();
    string? hoveredChat;
    readonly DateTime exeStamp = File.GetLastWriteTimeUtc(Program.ExePath);
    DateTime exeSeen, exeSeenAt;
    Usage? usage;
    string? error;
    DateTime fileStamp;
    nint trayIconHandle;
    int trayLevel = int.MinValue;
    DateTime opacityHintUntil;
    bool firstShow = true;
    bool? sessionWasReset, weekWasReset; // null until known, so a window that reset long ago doesn't pop on launch

    float S => DeviceDpi / 96f * (float)Math.Clamp(settings.Zoom, MinZoom, MaxZoom); // monitor DPI times the user's size
    const double MinZoom = 0.7, MaxZoom = 2.5;
    // The resize grip in the bottom-right corner, on the frame; dragging it scales the whole card, text included.
    RectangleF GripBox => new(ClientSize.Width - 18 * S, ClientSize.Height - 18 * S, 18 * S, 18 * S);
    (Point From, Size Size, double Zoom)? resizing;
    (int FromX, double Extra)? widening;
    const double MaxExtraWidth = 500;
    // The card's right edge (above the grip): dragging it changes only the width, so long chat names fit.
    bool OnRightEdge(Point p) => !settings.Locked && p.X >= ClientSize.Width - 6 * S && !GripBox.Contains(p);

    // The extra width after dragging the right edge by dx screen pixels at this scale.
    public static double Widened(double extra, int dx, float scale) => Math.Clamp(Math.Round(extra + dx / scale), 0, MaxExtraWidth);

    // The new size for a drag of (dx, dy) from a card of the given size: the average of the width and height stretch.
    public static double Resized(double zoom, Size start, int dx, int dy) =>
        Math.Round(Math.Clamp(zoom * ((start.Width + dx) / (double)start.Width + (start.Height + dy) / (double)start.Height) / 2, MinZoom, MaxZoom), 2);
    // Layout in unscaled pixels (×S on screen), set by the frame: the iron-bound card, or the thinner wood panel in compact mode.
    float CardWidth => (settings.Compact ? 246 : 316) + (float)Math.Clamp(settings.ExtraWidth, 0, MaxExtraWidth);
    float Edge => Theme.Warcraft ? (settings.Compact ? 12 : 17) : (settings.Compact ? 6 : 8); // frame thickness at the sides and bottom
    float Top0 => Theme.Warcraft ? (settings.Compact ? 13 : 24) : (settings.Compact ? 7 : 12); // first line, under the frame top and its hinges
    float Pad => Edge + 6;                     // text inset
    RectangleF TitleButton(int k) => new(ClientSize.Width - (Edge + 4 + 25 * (k + 1)) * S, (Top0 - 3) * S, 22 * S, 22 * S);
    RectangleF HideBox => TitleButton(0);
    RectangleF ConfettiBox => TitleButton(1);
    RectangleF GearBox => TitleButton(2);
    RectangleF PlusBox => TitleButton(3);
    // Click-through needs a layered window, which WinForms only makes when Opacity < 1.
    double MaxOpacity => settings.ClickThrough ? 0.99 : 1;

    List<(string Label, string Short, Limit? Limit, TimeSpan Window)> Rows()
    {
        var rows = new List<(string, string, Limit?, TimeSpan)>();
        if (settings.ShowSession) rows.Add(("5-hour", "5h", usage?.Session, TimeSpan.FromHours(5)));
        if (settings.ShowWeek) rows.Add(("Weekly", "7d", usage?.Week, TimeSpan.FromDays(7)));
        return rows;
    }

    public static bool Crossed(double before, double now) => new[] { 80, 95 }.Any(t => before < t && now >= t);

    void Warn(string text) => tray.ShowBalloonTip(5000, "Fantasy Widget", text.Length > 200 ? text[..200] + "…" : text, ToolTipIcon.Warning);

    // Height of the usage part in unscaled pixels; the chats panel goes below it.
    float BodyHeight => settings.Compact ? Top0 + 26 * Math.Max(1, Rows().Count) + 1 : Top0 + 42 + 44 * Math.Max(1, Rows().Count);
    // Limit i's loading bar, frame included, in screen pixels; the percentage sits to its right.
    RectangleF BarBox(int i) => settings.Compact
        ? new((Pad + 30) * S, (Top0 + 26 * i + 5) * S, ClientSize.Width - (2 * Pad + 30 + PercentRoom) * S, 15 * S)
        : new(Pad * S, (Top0 + 28 + 44 * i + 19) * S, ClientSize.Width - (2 * Pad + PercentRoom) * S, 16 * S);
    float PercentRoom => settings.ShowRemaining ? 100 : 56; // "100% left" needs nearly twice the room of "100%"
    RectangleF PanelBox => new((Edge - 3) * S, BodyHeight * S, ClientSize.Width - 2 * (Edge - 3) * S, (RowsHeight + 16) * S);

    // The chats panel as drawn. A long list gets a header per group (needs you, finished, working, other) with its count,
    // then that group's chats unless it's folded; a short list is just its chats. Y: unscaled, from the first row.
    record PanelRow(string Group, int Count, Chats.Chat? Chat, float Y);
    List<PanelRow> panelRows = [];
    const float RowHeight = 25, HeaderHeight = 20;
    const int GroupFrom = 6; // chats before the list is grouped
    static readonly string[] Groups = ["Needs you", "Finished", "Working", "Other"];
    float RowsHeight => panelRows.Sum(r => r.Chat == null ? HeaderHeight : RowHeight);
    string GroupOf(Chats.Chat c) => c.State == "blocked" ? "Needs you" : Chats.Unread(c, settings.Seen) ? "Finished" : c.State is "working" or "running" ? "Working" : "Other";
    // A project's colour, as Fantasy Terminal gives it, so a project matches in both: its palettes (the same order
    // in both looks: orange, blue, green, yellow, pink, teal, violet, khaki, red, cyan), the same pick from its folder, and
    // the color picked for it there (the app saves them to project-colors.json beside usage.json).
    public static readonly string[] WarcraftProjectColors = ["#ff7c0a", "#2a8cff", "#aad372", "#fff468", "#f48cba", "#00ff98", "#b04dff", "#c69b6d", "#e8364f", "#3fc7eb"];
    public static readonly string[] PlainProjectColors = ["#ff6a1a", "#3b82ff", "#2bd45b", "#e8d44d", "#ff3e8a", "#00c2b8", "#a46bff", "#c9a27a", "#ea4f3d", "#3fc7eb"];
    public static Color ProjectColor(string cwd, bool warcraft, IReadOnlyDictionary<string, string>? picked = null)
    {
        var palette = warcraft ? WarcraftProjectColors : PlainProjectColors;
        var key = cwd.ToLowerInvariant();
        if ((picked ?? PickedColors()).TryGetValue(key, out var hex) && System.Text.RegularExpressions.Regex.IsMatch(hex, "^#[0-9a-fA-F]{6}$"))
        {
            // Picked in either look there: the same place in this look's palette (a color from neither stays as it is).
            int i = Array.FindIndex(WarcraftProjectColors, c => c.Equals(hex, StringComparison.OrdinalIgnoreCase));
            if (i < 0) i = Array.FindIndex(PlainProjectColors, c => c.Equals(hex, StringComparison.OrdinalIgnoreCase));
            return ColorTranslator.FromHtml(i >= 0 ? palette[i] : hex);
        }
        uint h = 0;
        foreach (char ch in key) h = unchecked(h * 31 + ch);
        return ColorTranslator.FromHtml(palette[h % (uint)palette.Length]);
    }

    // The colors picked in Fantasy Terminal, by folder; read again when the file changes.
    static Dictionary<string, string> picks = [];
    static DateTime picksAt;
    static IReadOnlyDictionary<string, string> PickedColors()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageWidget", "project-colors.json");
            var at = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
            if (at != picksAt)
            {
                picksAt = at;
                picks = at == default ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [];
            }
        }
        catch { picks = []; } // a half-written or broken file: the folder's own color
        return picks;
    }

    static Color GroupColor(string group) => group switch
    {
        "Needs you" => Chats.Status("blocked").Color, "Finished" => Chats.Status("done").Color, "Working" => Chats.Status("working").Color, _ => Theme.Muted,
    };

    List<PanelRow> BuildPanelRows()
    {
        var rows = new List<PanelRow>();
        float y = 0;
        if (chats.Count < GroupFrom)
        {
            foreach (var c in chats) { rows.Add(new("", 0, c, y)); y += RowHeight; }
            return rows;
        }
        foreach (var group in chats.GroupBy(GroupOf).OrderBy(g => Array.IndexOf(Groups, g.Key)))
        {
            int count = group.Count();
            rows.Add(new(group.Key, count, null, y));
            y += HeaderHeight;
            if (settings.Folded.Contains(group.Key)) continue;
            foreach (var c in group) { rows.Add(new(group.Key, count, c, y)); y += RowHeight; }
        }
        return rows;
    }

    RectangleF RowBox(PanelRow r) => new(PanelBox.X + 8 * S, (BodyHeight + 8 + r.Y) * S, PanelBox.Width - 16 * S, (r.Chat == null ? HeaderHeight : RowHeight) * S);
    RectangleF ChatSlot(Chats.Chat chat) => panelRows.FirstOrDefault(r => r.Chat?.Id == chat.Id) is { } r ? RowBox(r) : RectangleF.Empty;
    string? HeaderAt(Point p) => panelRows.FirstOrDefault(r => r.Chat == null && RowBox(r).Contains(p))?.Group;

    void ToggleFold(string group)
    {
        if (!settings.Folded.Remove(group)) settings.Folded.Add(group);
        settings.Save();
        Say(Sound.Voice.OptionTick);
        ApplyLayout();
    }
    const float MarkWidth = 20; // the column at each chat row's start that holds its mark
    RectangleF MarkColumn => new(PanelBox.X, PanelBox.Y, (8 + MarkWidth) * S, PanelBox.Height);
    // The strip in whole pixels, rounded outward: what the timer repaints, and how OnPaint recognises that repaint.
    Rectangle MarkArea => Rectangle.FromLTRB((int)Math.Floor(MarkColumn.Left), (int)Math.Floor(MarkColumn.Top), (int)Math.Ceiling(MarkColumn.Right), (int)Math.Ceiling(MarkColumn.Bottom));
    bool BarsPulse => settings.PulseHigh && Rows().Any(r => r.Limit?.UsedNow >= PulseAt);
    // The Warcraft look's "!" bobs and its pickaxes swing, unless Windows animations are off.
    bool MarksMove => Theme.Warcraft && animate && panelRows.Any(r => r.Chat is { State: "blocked" or "working" or "running" }); // folded ones don't show
    void Say(Sound.Voice voice) { if (settings.Voices && Theme.Warcraft) Sound.Say(voice, settings.SoundVolume); }

    // Menus in the game's serif in the Warcraft look; drop-downs don't inherit their parent's font, so each gets it.
    static void UseSerif(ToolStrip strip)
    {
        strip.Font = Theme.Warcraft ? new Font(Art.Serif, 10f) : SystemFonts.MenuFont!;
        foreach (var item in strip.Items.OfType<ToolStripMenuItem>()) UseSerif(item.DropDown);
    }

    // The window's colour key: frame-art pixels left transparent are painted this and Windows shows the desktop there.
    static readonly Color SeeThrough = Color.FromArgb(255, 0, 255);

    // The Warcraft look's soft shadow under the iron (menu: Shadow under the frame): its own window, just under the card.
    readonly CardShadow ironShadow = new();
    void CastShadow()
    {
        if (Theme.Warcraft && settings.Shadow && Visible && WindowState != FormWindowState.Minimized && frameCache != null) ironShadow.Follow(this, frameCache, SeeThrough.ToArgb(), S);
        else if (ironShadow.Visible) ironShadow.Hide();
    }
    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); CastShadow(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); CastShadow(); }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); CastShadow(); } // brought forward: the shadow too

    // Everything that differs between the two looks outside painting: menus, cursor, corners, see-through edges.
    void ApplyStyle()
    {
        ToolStripManager.Renderer = Theme.Warcraft ? new Wc3MenuRenderer() : new ToolStripProfessionalRenderer();
        UseSerif(menu);
        Cursor = Theme.Warcraft ? Art.Cursor : Cursors.Default;
        BackColor = Theme.Warcraft ? SeeThrough : Theme.Bg;
        TransparencyKey = Theme.Warcraft ? SeeThrough : Color.Empty;
        if (IsHandleCreated) RoundCorners();
        trayLevel = int.MinValue; // repaint the tray column in this look's colours
        ApplyLayout();
        CastShadow();
    }

    // The orc lines and the gauntlet cursor are Blizzard's: offered once at first start in the Warcraft look (and from the menu),
    // downloaded only on a yes, with where they come from and whose they are said up front.
    async void OfferWarcraftExtras()
    {
        settings.AskedForExtras = true; // first: the 1 s timer keeps ticking while the box is open
        settings.Save();
        var answer = MessageBox.Show(this,
            "The fantasy look can use the orc voice lines and the orc gauntlet cursor from Warcraft III.\n\n" +
            "They are © Blizzard Entertainment. They are not part of this widget and not official Blizzard downloads: " +
            "they come from community projects on GitHub (peon-ping for the voices, warcraftcn/ui for the cursor), " +
            "and each file is checked against a known fingerprint.\n\n" +
            "By downloading them, you take responsibility for your use of them.\n\n" +
            "Download them now? (About 1 MB. You can also do it later from the menu: Alerts → Get Warcraft sounds & cursor.)",
            "Warcraft sounds and cursor", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        bool done = await Sound.FetchExtras();
        Art.ReloadCursor();
        ApplyStyle();
        if (done) tray.ShowBalloonTip(4000, "Fantasy Widget", "Warcraft sounds and cursor are ready.", ToolTipIcon.Info);
        else Warn("Couldn't download all the Warcraft sounds and cursor (offline?). Try again from the menu later.");
    }

    void RoundCorners()
    {
        int corners = Theme.Warcraft ? 1 : 2; // DWMWCP_DONOTROUND for the iron frame, DWMWCP_ROUND for the plain card (Windows 11)
        Native.DwmSetWindowAttribute(Handle, 33, ref corners, sizeof(int));
    }

    // Click the card over and over and, like a Warcraft III critter, it gets annoyed, then bursts, then comes back.
    readonly List<long> clicks = [];
    bool CountClick()
    {
        long now = Environment.TickCount64;
        clicks.RemoveAll(t => now - t > 2500);
        clicks.Add(now);
        if (!Theme.Warcraft) return false;
        if (clicks.Count == 4) Say(Sound.Voice.Annoyed);
        if (clicks.Count < 8) return false;
        clicks.Clear();
        Confetti.Pop(Bounds, S, Confetti.Style.Gore);
        Say(Sound.Voice.Explode);
        Hide();
        var back = new System.Windows.Forms.Timer { Interval = 2000 };
        back.Tick += (_, _) =>
        {
            back.Dispose();
            if (!settings.Visible) return; // hidden to the tray meanwhile
            double target = Opacity;
            Opacity = 0;
            Show();
            var fade = new System.Windows.Forms.Timer { Interval = 30 };
            fade.Tick += (_, _) => { Opacity = Math.Min(target, Opacity + target / 12); CastShadow(); if (Opacity >= target) fade.Dispose(); };
            fade.Start();
        };
        back.Start();
        return true;
    }
    Chats.Chat? ChatAt(Point p) => panelRows.FirstOrDefault(r => r.Chat != null && RowBox(r).Contains(p))?.Chat;

    public static bool JustReset(bool? before, bool? now) => before == false && now == true;

    public WidgetForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Theme.Warcraft = settings.Warcraft;
        Text = "Fantasy Widget for Claude Code";
        TopMost = settings.TopMost;
        Opacity = Math.Clamp(settings.Opacity, 0.2, MaxOpacity);
        ApplyLayout();
        Location = PlaceOnScreen();

        ContextMenuStrip = tray.ContextMenuStrip = menu = BuildMenu();
        ApplyStyle();
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleVisible(); };
        tray.Visible = true;
        timer.Tick += (_, _) =>
        {
            Reload();
            if (Theme.Warcraft && !settings.AskedForExtras && !Sound.HasExtras) OfferWarcraftExtras(); // once, after the card is up
        };
        pulseTimer.Tick += (_, _) => { if (BarsPulse) Invalidate(); else Invalidate(MarkArea); };
        if (Directory.Exists(Chats.JobsDir))
        {
            jobsWatcher = new(Chats.JobsDir, "state.json") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            FileSystemEventHandler dirty = (_, _) => chatsDirty = true;
            jobsWatcher.Changed += dirty;
            jobsWatcher.Created += dirty;
            jobsWatcher.Deleted += dirty;
            jobsWatcher.Renamed += (_, _) => chatsDirty = true;
            jobsWatcher.EnableRaisingEvents = true;
        }
        chatTip.OwnerDraw = true; // a dark, bronze-rimmed tooltip like the game's
        chatTip.Popup += (_, e) => e.ToolTipSize = TipSize(tipText);
        chatTip.Draw += (_, e) => DrawTip(e);
        timer.Start();
        Reload();
    }

    void ApplyLayout()
    {
        panelRows = BuildPanelRows();
        float panel = panelRows.Count == 0 ? 0 : RowsHeight + 18;
        ClientSize = new Size((int)(CardWidth * S), (int)((BodyHeight + panel + Edge - 2) * S));
        var area = Screen.FromRectangle(Bounds).WorkingArea;
        if (Bottom > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height); // a growing panel must stay on screen
        if (Right > area.Right) Left = Math.Max(area.Left, area.Right - Width); // and so must a wider or bigger card
        Invalidate();
    }

    async Task RefreshChats()
    {
        (chatsLoading, chatsDirty) = (true, false);
        var all = await Chats.Load();
        (chatsLoading, chatsLoadedAt) = (false, DateTime.Now);
        if (all == null || !settings.ShowChats) return; // keep the last list if the CLI failed
        if (VoiceForChanges(all, chatStates) is { } voice) Say(voice);
        allChats = [.. all.Select(c => Chats.ReadJob(c) is var (detail, updated) ? c with { Detail = detail, UpdatedAt = updated } : c)];
        bool changed = settings.Seen == null;
        settings.Seen ??= allChats.ToDictionary(c => c.Id, c => c.UpdatedAt); // the first list: everything so far counts as seen
        foreach (var gone in settings.Seen.Keys.Except(allChats.Select(c => c.Id)).ToList()) changed |= settings.Seen.Remove(gone); // removed chats
        foreach (var c in allChats.Where(c => c.UpdatedAt.Length > 0 && settings.Seen.GetValueOrDefault(c.Id) == ""))
            (settings.Seen[c.Id], changed) = (c.UpdatedAt, true); // its job file couldn't be read when you last looked: take what it says now
        if (allChats.Any(c => Chats.Unread(c, settings.Seen)))
        {
            var watched = Chats.AttachedIds();
            foreach (var c in allChats.Where(c => Chats.Unread(c, settings.Seen) && watched.Contains(c.Id)))
                (settings.Seen[c.Id], changed) = (c.UpdatedAt, true); // it finished while you watched it in its window
        }
        if (changed) settings.Save();
        ShowChats();
    }

    // The panel's list from the last load: what needs you, what's working, what finished since you looked.
    void ShowChats()
    {
        chats = [.. Chats.Visible(allChats, settings.Seen).Select(c => c with { Context = Chats.ReadContext(c) })];
        ApplyLayout();
    }

    // Looked at: its "?" goes, until it finishes again.
    void MarkSeen(Chats.Chat chat)
    {
        (settings.Seen ??= [])[chat.Id] = chat.UpdatedAt;
        settings.Save();
        ShowChats();
    }

    // A chat that just changed state gets a line; needing you beats failing beats finishing. Chats seen for the first time stay quiet.
    public static Sound.Voice? VoiceForChanges(List<Chats.Chat> all, Dictionary<string, string> seen)
    {
        Sound.Voice? voice = null;
        foreach (var c in all)
        {
            if (seen.TryGetValue(c.Id, out var was) && was != c.State)
                voice = c.State switch
                {
                    "blocked" => Sound.Voice.NeedsInput,
                    "failed" when voice != Sound.Voice.NeedsInput => Sound.Voice.Failed,
                    _ => voice,
                };
            seen[c.Id] = c.State;
        }
        return voice;
    }

    // Right-click on a chat: the rarer actions. Stop keeps the conversation; Remove deletes the background chat.
    void ShowChatMenu(Chats.Chat chat)
    {
        hoveredChat = null;
        chatTip.Hide(this);
        var m = ChatMenu(chat);
        m.Closed += (_, _) => { Say(Sound.Voice.MenuClose); BeginInvoke(m.Dispose); }; // dispose after the clicked item has run
        Say(Sound.Voice.MenuOpen);
        m.Show(Cursor.Position);
    }

    ContextMenuStrip ChatMenu(Chats.Chat chat)
    {
        var m = new ContextMenuStrip();
        m.Items.AddRange([
            new ToolStripMenuItem("Open chat", null, (_, _) => OpenChat(chat)),
            new ToolStripMenuItem("Open folder", null, (_, _) => OpenChatFolder(chat)),
            new ToolStripMenuItem("Copy id", null, (_, _) => Clipboard.SetText(chat.Id)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Stop", null, (_, _) => _ = ChatCommand(chat, "stop")),
            new ToolStripMenuItem("Remove…", null, (_, _) =>
            {
                if (MessageBox.Show(this, $"Remove “{chat.Name}” from your background chats?", "Fantasy Widget",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                    _ = ChatCommand(chat, "rm");
            }),
        ]);
        if (Chats.Unread(chat, settings.Seen)) m.Items.Insert(3, new ToolStripMenuItem("Mark as read", null, (_, _) => MarkSeen(chat)));
        UseSerif(m);
        return m;
    }

    async Task ChatCommand(Chats.Chat chat, string verb)
    {
        var r = await Chats.Run("", verb, chat.Id);
        if (r is not { Exit: 0 }) Warn($"claude {verb} failed: {Chats.LastLine(r?.Err)}");
        else if (verb == "rm") Say(Sound.Voice.Removed);
        chatsDirty = true;
    }

    void NewChat()
    {
        var folders = new[] { settings.LastFolder ?? "" }.Concat(allChats.AsEnumerable().Reverse().Select(c => c.Cwd))
            .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        using var dialog = new NewChatForm(folders);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        settings.LastFolder = dialog.Folder;
        settings.Save();
        _ = StartChat(dialog.Prompt, dialog.Folder);
    }

    async Task StartChat(string prompt, string folder)
    {
        var r = await Chats.Run(folder, "--bg", prompt);
        if (r is not { Exit: 0 }) Warn($"Couldn't start the chat: {Chats.LastLine(r?.Err)}"); // e.g. a folder Claude doesn't trust yet
        else Say(Sound.Voice.NewChat);
        chatsDirty = true;
    }

    // Auto-update: a publish moves the running exe aside and writes a new one at the launch path (see the .csproj).
    // Restart into it once it has stopped changing for 3 s, so a half-written file never starts.
    void CheckForUpdate()
    {
        var stamp = File.Exists(Program.ExePath) ? File.GetLastWriteTimeUtc(Program.ExePath) : exeStamp;
        if (stamp != exeSeen) (exeSeen, exeSeenAt) = (stamp, DateTime.Now);
        else if (stamp != exeStamp && DateTime.Now - exeSeenAt > TimeSpan.FromSeconds(3))
        {
            Program.RestartAfterExit = true;
            Close();
        }
    }

    void OpenChat(Chats.Chat chat)
    {
        hoveredChat = null;
        chatTip.Hide(this); // its row may go now
        MarkSeen(chat); // opened: no longer "finished since you looked"
        Say(Sound.Voice.Open);
        try { Chats.Open(chat, settings.OpenInTerminal); }
        catch (Win32Exception e) { Warn($"Couldn't open the chat: {e.Message}"); }
    }

    // The chat's project folder in Explorer. Checked to be a folder first, so the shell never runs a file.
    void OpenChatFolder(Chats.Chat chat)
    {
        try
        {
            if (Directory.Exists(chat.Cwd))
            {
                Say(Sound.Voice.OpenFolder);
                Process.Start(new ProcessStartInfo(chat.Cwd) { UseShellExecute = true });
            }
            else Warn($"Folder not found: {chat.Cwd}");
        }
        catch (Win32Exception e) { Warn($"Couldn't open the folder: {e.Message}"); }
    }

    Point PlaceOnScreen()
    {
        var area = Screen.PrimaryScreen!.WorkingArea;
        var fallback = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        if (settings.X is not int x || settings.Y is not int y) return fallback;
        var saved = new Rectangle(x, y, Width, Height);
        return Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(saved)) ? saved.Location : fallback; // monitor may be gone
    }

    // A checked menu item bound to a setting. Any click saves and re-lays out the card.
    ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new ToolStripMenuItem(text) { Checked = get() };
        item.Click += (_, _) => { set(!get()); settings.Save(); RefreshMenu(); ApplyLayout(); Say(Sound.Voice.OptionTick); };
        menuRefreshers.Add(() => item.Checked = get());
        return item;
    }

    void RefreshMenu() { foreach (var refresh in menuRefreshers) refresh(); }

    // "Open chats in Fantasy Terminal": ticked when it's installed and chosen; greyed, saying so, when it isn't installed
    // (checked each time the menu opens: it may have been installed since). Unticked, chats open in a console window.
    ToolStripMenuItem OpenInTerminalItem()
    {
        var item = Toggle("Open chats in Fantasy Terminal", () => settings.OpenInTerminal && Chats.WowTerminal() != null, v => settings.OpenInTerminal = v);
        menuRefreshers.Add(() =>
        {
            bool there = Chats.WowTerminal() != null;
            item.Enabled = there;
            item.Text = there ? "Open chats in Fantasy Terminal" : "Open chats in Fantasy Terminal (not installed)";
        });
        return item;
    }

    static ToolStripMenuItem Submenu(string text, params ToolStripItem[] items)
    {
        var sub = new ToolStripMenuItem(text);
        sub.DropDownItems.AddRange(items);
        return sub;
    }

    ContextMenuStrip BuildMenu()
    {
        var slider = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, AutoSize = false, Width = (int)(180 * S), Height = (int)(32 * S),
            Value = Math.Clamp(settings.SoundVolume, 0, 100) };
        menuRefreshers.Add(() => slider.BackColor = Theme.Warcraft ? Color.FromArgb(24, 18, 13) : SystemColors.Control);
        var volume = Submenu($"Sound volume: {slider.Value}%", new ToolStripControlHost(slider));
        slider.ValueChanged += (_, _) => { settings.SoundVolume = slider.Value; volume.Text = $"Sound volume: {slider.Value}%"; settings.Save(); };
        var customSound = Toggle("Choose file…", () => settings.SoundFile != null, _ => PickSound());
        menuRefreshers.Add(() => customSound.Text = settings.SoundFile is string f ? $"Custom: {Path.GetFileName(f)} (change…)" : "Choose file…");
        var defaultSound = Toggle("Default", () => settings.SoundFile == null, _ => settings.SoundFile = null);
        menuRefreshers.Add(() => defaultSound.Text = Theme.Warcraft ? "Default (level up / quest complete)" : "Default (confetti pop)");
        var soundFile = Submenu("Sound file", defaultSound, customSound);
        var opacity = Submenu("Opacity", [.. new[] { 100, 90, 80, 70, 60, 50, 40, 30, 20 }.Select(pct =>
            Toggle($"{pct}%", () => (int)Math.Round(Opacity * 100) == pct, _ => SetOpacity(pct / 100.0)))]);
        opacity.DropDownItems.Add(new ToolStripMenuItem("Tip: scroll on the widget") { Enabled = false });
        var getExtras = new ToolStripMenuItem("Get Warcraft sounds && cursor…", null, (_, _) => OfferWarcraftExtras()); // &&: a single & would mark a shortcut key and vanish
        menuRefreshers.Add(() => (getExtras.Enabled, getExtras.Text) = Sound.HasExtras
            ? (false, "Warcraft sounds && cursor: installed") : (true, "Get Warcraft sounds && cursor…"));
        var confetti = Toggle("Confetti", () => settings.ConfettiOn, v => settings.ConfettiOn = v);
        menuRefreshers.Add(() => confetti.Text = Theme.Warcraft ? "Level-up glow" : "Confetti");
        var toggle = new ToolStripMenuItem("Hide to tray", null, (_, _) => ToggleVisible());

        var menu = new ContextMenuStrip();
        menu.Opening += (_, e) =>
        {
            // Right-click on a chat row gets that chat's menu instead.
            if (Visible && Bounds.Contains(Cursor.Position) && ChatAt(PointToClient(Cursor.Position)) is { } chat)
            {
                e.Cancel = true;
                ShowChatMenu(chat);
                return;
            }
            toggle.Text = Visible ? "Hide to tray" : "Show widget";
            Say(Sound.Voice.MenuOpen);
            RefreshMenu();
        };
        menu.Closed += (_, _) => Say(Sound.Voice.MenuClose);
        menu.Items.AddRange([
            new ToolStripMenuItem("New chat…", null, (_, _) => NewChat()),
            OpenInTerminalItem(),
            new ToolStripSeparator(),
            Submenu("Celebration",
                Toggle("Sound", () => settings.SoundOn, v => settings.SoundOn = v),
                soundFile,
                volume,
                confetti,
                new ToolStripSeparator(),
                Toggle("On 5-hour reset", () => settings.CelebrateSession, v => settings.CelebrateSession = v),
                Toggle("On weekly reset", () => settings.CelebrateWeek, v => settings.CelebrateWeek = v),
                new ToolStripSeparator(),
                new ToolStripMenuItem("Test celebration", null, (_, _) => Celebrate(weekly: false))),
            Submenu("Display",
                Toggle("Show remaining instead of used", () => settings.ShowRemaining, v => settings.ShowRemaining = v),
                Toggle("Compact mode", () => settings.Compact, v => settings.Compact = v),
                new ToolStripSeparator(),
                // Hiding one limit shows the other, so the card is never empty.
                Toggle("Show 5-hour limit", () => settings.ShowSession, v => { settings.ShowSession = v; settings.ShowWeek |= !v; }),
                Toggle("Show weekly limit", () => settings.ShowWeek, v => { settings.ShowWeek = v; settings.ShowSession |= !v; }),
                Toggle("Show chats panel", () => settings.ShowChats, v => { settings.ShowChats = v; chats = []; chatsDirty = true; }),
                new ToolStripSeparator(),
                Toggle("Fantasy look", () => settings.Warcraft, v => { settings.Warcraft = Theme.Warcraft = v; ApplyStyle(); }),
                new ToolStripMenuItem("Reset size", null, (_, _) => { settings.Zoom = 1; settings.ExtraWidth = 0; settings.Save(); ApplyLayout(); })),
            Submenu("Alerts",
                Toggle("Notify when a limit resets", () => settings.NotifyOnReset, v => settings.NotifyOnReset = v),
                Toggle("Warn at 80% and 95%", () => settings.WarnHigh, v => settings.WarnHigh = v),
                Toggle("Game sounds", () => settings.Voices, v => settings.Voices = v),
                getExtras,
                Toggle($"Pulse bar above {PulseAt}%", () => settings.PulseHigh, v => settings.PulseHigh = v)),
            new ToolStripSeparator(),
            opacity,
            Toggle("Always on top", () => settings.TopMost, v => TopMost = settings.TopMost = v),
            Toggle("Shadow under the frame (fantasy look)", () => settings.Shadow, v => { settings.Shadow = v; CastShadow(); }),
            Toggle("Lock position", () => settings.Locked, v => settings.Locked = v),
            Toggle("Click-through (turn off from the tray)", () => settings.ClickThrough, SetClickThrough),
            Toggle("Launch at Windows startup", () => Startup.Enabled, v => Startup.Enabled = v),
            new ToolStripSeparator(),
            toggle,
            new ToolStripMenuItem("Exit", null, (_, _) => Close()),
        ]);
        return menu;
    }

    void PickSound()
    {
        using var dialog = new OpenFileDialog { Title = "Celebration sound", Filter = "Audio (*.mp3;*.wav;*.wma)|*.mp3;*.wav;*.wma|All files|*.*" };
        if (dialog.ShowDialog() == DialogResult.OK) settings.SoundFile = dialog.FileName;
    }

    void SetClickThrough(bool on)
    {
        settings.ClickThrough = on;
        if (Opacity > MaxOpacity) SetOpacity(MaxOpacity);
        UpdateStyles(); // re-applies CreateParams, which adds WS_EX_TRANSPARENT
    }

    void Reload()
    {
        try
        {
            var stamp = File.Exists(Program.UsageFile) ? File.GetLastWriteTimeUtc(Program.UsageFile) : default;
            if (stamp != fileStamp)
            {
                usage = stamp == default ? null : Usage.Parse(ReadShared(Program.UsageFile));
                fileStamp = stamp;
            }
            error = null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            error = "Can't read usage file, retrying"; // stamp not updated, so the next tick retries
        }
        bool? session = usage?.Session?.HasReset, week = usage?.Week?.HasReset;
        bool sessionJust = JustReset(sessionWasReset, session), weekJust = JustReset(weekWasReset, week);
        if (sessionJust && settings.CelebrateSession || weekJust && settings.CelebrateWeek) Celebrate(weekly: weekJust && settings.CelebrateWeek);
        if ((sessionJust || weekJust) && settings.NotifyOnReset)
            tray.ShowBalloonTip(5000, "Fantasy Widget", sessionJust && weekJust ? "5-hour and weekly limits reset"
                : sessionJust ? "5-hour limit reset" : "Weekly limit reset", ToolTipIcon.Info);
        (sessionWasReset, weekWasReset) = (session, week);
        foreach (var (label, limit) in new[] { ("5-hour", usage?.Session), ("Weekly", usage?.Week) })
        {
            if (limit == null) continue;
            if (settings.WarnHigh && lastUsed.TryGetValue(label, out var before) && Crossed(before, limit.UsedNow))
            {
                Warn($"{label} limit at {limit.UsedNow:0}%");
                if (before < 95 && limit.UsedNow >= 95) Say(Sound.Voice.Busy); // 80% is a note, not a siren
            }
            lastUsed[label] = limit.UsedNow; // first sight only records, so launching at 90% doesn't warn
        }
        animate = Native.AnimationsOn;
        pulseTimer.Enabled = Visible && (BarsPulse || MarksMove);
        var sinceChats = DateTime.Now - chatsLoadedAt;
        if (settings.ShowChats && !chatsLoading && (chatsDirty && sinceChats.TotalSeconds >= 2 || sinceChats.TotalSeconds >= 60))
            _ = RefreshChats();
        CheckForUpdate();
        UpdateTray();
        if (Visible) Invalidate();
    }

    // Burst out of the whole card, or out of a strip by the tray when the card is hidden.
    // weekly: the weekly limit reset (the bigger fanfare); otherwise the 5-hour one.
    void Celebrate(bool weekly)
    {
        if (settings.ConfettiOn)
        {
            var area = Screen.FromControl(this).WorkingArea;
            var spawn = Visible ? Bounds : new Rectangle(area.Right - (int)(160 * S), area.Bottom - (int)(20 * S), (int)(140 * S), (int)(20 * S));
            Confetti.Pop(spawn, S, Theme.Warcraft ? Confetti.Style.LevelUp : Confetti.Style.Confetti); // WoW's golden level-up, or confetti
        }
        if (!settings.SoundOn) return;
        // Quest complete for the week, level up for 5 hours (or an orc's war cry); without those, or with a file of your own, that one.
        if (!(Theme.Warcraft && settings.SoundFile == null && Sound.Say(weekly ? Sound.Voice.WeeklyReset : Sound.Voice.SessionReset, settings.SoundVolume)))
            Sound.Play(settings.SoundFile, settings.SoundVolume);
    }

    // Share Delete so statusline.js can replace the file while we read it.
    internal static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    void UpdateTray()
    {
        tray.Text = Fmt.Tooltip(usage, error);
        double? used = usage?.Session?.UsedNow;
        int level = used is double u ? (int)Math.Round(u) : -1;
        if (level == trayLevel) return;
        trayLevel = level;

        // A vertical column that fills up with the 5-hour session usage.
        var size = SystemInformation.SmallIconSize;
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            int w = Math.Max(6, size.Width * 9 / 16), x = (size.Width - w) / 2, h = size.Height;
            using var track = new SolidBrush(Color.FromArgb(235, 32, 31, 30));
            g.FillRectangle(track, x, 0, w, h);
            if (used is double v && v > 0)
            {
                int fill = (int)Math.Ceiling((h - 2) * v / 100);
                var column = new RectangleF(x + 1, h - 1 - fill, w - 2, fill);
                using var brush = Theme.Gradient(column, v, vertical: true);
                g.FillRectangle(brush, column);
            }
            using var outline = new Pen(Theme.Fg);
            g.DrawRectangle(outline, x, 0, w - 1, h - 1);
        }
        var handle = bmp.GetHicon();
        var old = tray.Icon;
        tray.Icon = Icon.FromHandle(handle);
        old?.Dispose();
        if (trayIconHandle != 0) Native.DestroyIcon(trayIconHandle); // Icon.FromHandle doesn't own the handle
        trayIconHandle = handle;
    }

    void ToggleVisible()
    {
        Say(Visible ? Sound.Voice.CardHide : Sound.Voice.CardShow);
        if (Visible) Hide(); else { Show(); Activate(); }
        settings.Visible = Visible;
        settings.Save();
    }

    void SetOpacity(double value)
    {
        Opacity = Math.Clamp(Math.Round(value, 2), 0.2, MaxOpacity);
        settings.Opacity = Opacity;
        CastShadow(); // as see-through as the card
        settings.Save();
        opacityHintUntil = DateTime.Now.AddSeconds(1.5);
        Invalidate();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: keep it out of Alt+Tab
            if (settings.ClickThrough) cp.ExStyle |= 0x20; // WS_EX_TRANSPARENT: clicks pass through (layered windows only)
            return cp;
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (firstShow)
        {
            firstShow = false;
            if (!settings.Visible) { CreateHandle(); value = false; } // it was hidden in the tray when you quit
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RoundCorners();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Middle && ChatAt(e.Location) is { } project) { OpenChatFolder(project); return; }
        if (e.Button == MouseButtons.Middle && e.Y < BodyHeight * S) // the usage part, percentages included
        {
            settings.Compact = !settings.Compact;
            settings.Save();
            ApplyLayout();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (GripBox.Contains(e.Location) && !settings.Locked) { resizing = (Cursor.Position, ClientSize, settings.Zoom); return; }
        if (OnRightEdge(e.Location)) { widening = (Cursor.Position.X, settings.ExtraWidth); return; }
        if (ChatAt(e.Location) is { } chat) { OpenChat(chat); return; }
        if (HeaderAt(e.Location) is { } group) { ToggleFold(group); return; }
        if (!settings.Compact) // compact mode has no buttons
        {
            if (HideBox.Contains(e.Location)) { ToggleVisible(); return; }
            if (ConfettiBox.Contains(e.Location)) { Celebrate(weekly: false); return; }
            if (PlusBox.Contains(e.Location)) { NewChat(); return; }
            if (GearBox.Contains(e.Location)) { menu.Show(this, new Point((int)GearBox.Left, (int)GearBox.Bottom)); return; }
        }
        if (CountClick()) return; // it just burst
        if (settings.Locked) return;
        Native.ReleaseCapture();
        Native.SendMessage(Handle, 0xA1, 2, 0); // WM_NCLBUTTONDOWN on HTCAPTION: drag the borderless window
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (widening is var (fromX, extra0))
        {
            double extra = Widened(extra0, Cursor.Position.X - fromX, S);
            if (extra != settings.ExtraWidth) { settings.ExtraWidth = extra; ApplyLayout(); }
            return;
        }
        if (resizing is var (from, size, zoom0))
        {
            double zoom = Resized(zoom0, size, Cursor.Position.X - from.X, Cursor.Position.Y - from.Y);
            if (zoom != settings.Zoom) { settings.Zoom = zoom; ApplyLayout(); }
            return;
        }
        Cursor = GripBox.Contains(e.Location) && !settings.Locked ? Cursors.SizeNWSE
            : OnRightEdge(e.Location) ? Cursors.SizeWE
            : Theme.Warcraft ? Art.Cursor : Cursors.Default;
        var chat = ChatAt(e.Location);
        if (chat?.Id == hoveredChat) return;
        hoveredChat = chat?.Id;
        if (chat == null) chatTip.Hide(this);
        else ShowChatTip(chat);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (resizing == null && widening == null) return;
        resizing = null;
        widening = null;
        settings.Save();
    }

    // Beside the card, never over it: a tip that lands under the cursor takes the mouse, hides itself, and flickers.
    void ShowChatTip(Chats.Chat chat)
    {
        tipText = Chats.Tooltip(chat, Chats.Unread(chat, settings.Seen));
        int width = TipSize(tipText).Width, gap = (int)(6 * S);
        var area = Screen.FromControl(this).WorkingArea;
        int x = Right + gap + width <= area.Right ? ClientSize.Width + gap : -width - gap;
        chatTip.Show(tipText, this, x, (int)ChatSlot(chat).Y);
    }

    Font TipFont(string text) => Art.Covers(text) ? Art.Font(13.5f * S) : new("Segoe UI", 13.5f * S, GraphicsUnit.Pixel);

    // GDI+ throughout: TextRenderer can't use Cinzel, a private font.
    Size TipSize(string text)
    {
        using var f = TipFont(text);
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        var size = g.MeasureString(text, f, (int)TipWidth);
        return new Size((int)(size.Width + 18 * S), (int)(size.Height + 12 * S));
    }

    float TipWidth => 380 * S; // longer lines wrap

    // The chat's name in gold, the rest in parchment, on near-black with a bronze rim.
    void DrawTip(DrawToolTipEventArgs e)
    {
        using (var bg = new SolidBrush(Theme.Warcraft ? Color.FromArgb(14, 10, 7) : Theme.Panel)) e.Graphics.FillRectangle(bg, e.Bounds);
        using (var rim = new Pen(Theme.Bronze)) e.Graphics.DrawRectangle(rim, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
        var text = e.ToolTipText ?? "";
        using var f = TipFont(text);
        var lines = text.Split('\n', 2);
        float x = 9 * S, y = 6 * S;
        e.Graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        float nameHeight = e.Graphics.MeasureString(lines[0], f, (int)TipWidth).Height;
        using (var gold = new SolidBrush(Theme.Gold)) e.Graphics.DrawString(lines[0], f, gold, new RectangleF(x, y, TipWidth, nameHeight));
        if (lines.Length > 1)
            using (var fg = new SolidBrush(Theme.Fg)) e.Graphics.DrawString(lines[1], f, fg, new RectangleF(x, y + nameHeight, TipWidth, e.Bounds.Height));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoveredChat = null;
        chatTip.Hide(this);
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        (settings.X, settings.Y) = (Left, Top);
        settings.Save();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        SetOpacity(Opacity + Math.Sign(e.Delta) * 0.05);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) ToggleVisible();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float s = S, pad = Pad * s, right = ClientSize.Width - pad;

        // The background (frames are images, slow to scale) is drawn once per card size and look into a cached bitmap.
        var key = (ClientSize, settings.Compact, RowsHeight, Theme.Warcraft, settings.ShowRemaining); // the bar frames move with "% left"
        if (frameCache == null || frameKey != key)
        {
            frameCache?.Dispose();
            frameCache = new Bitmap(Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height));
            using (var fg2 = Graphics.FromImage(frameCache))
            {
                fg2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                fg2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                fg2.SmoothingMode = SmoothingMode.AntiAlias;
                if (Theme.Warcraft)
                {
                    fg2.Clear(Color.Transparent);
                    if (settings.Compact) Art.Frame(fg2, Art.Panel, ClientRectangle, Art.PanelEdge, 0.16f * s, Theme.Bg);
                    else Art.Frame(fg2, Art.Card, ClientRectangle, Art.CardEdge, 0.42f * s, Theme.Bg);
                    if (panelRows.Count > 0) Art.Frame(fg2, Art.Panel, Rectangle.Round(PanelBox), Art.PanelEdge, 0.16f * s, Theme.Panel);
                    for (int i = 0; i < Rows().Count; i++) Art.LoadingBar(fg2, BarBox(i)); // their frames; the fill is drawn live
                }
                else
                {
                    fg2.Clear(Theme.Bg);
                    if (panelRows.Count > 0) using (var path = Rounded(PanelBox, 10 * s)) using (var b = new SolidBrush(Theme.Panel)) fg2.FillPath(b, path);
                }
            }
            if (Theme.Warcraft) KeyOutTransparency(frameCache);
            frameKey = key;
            BeginInvoke((Action)CastShadow); // a new card: its shadow anew (after this paint)
        }
        g.DrawImageUnscaled(frameCache, 0, 0);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        // Pixel units scaled by this monitor's DPI (point sizes would follow the primary monitor only).
        using var titleFont = Art.Font(15.5f * s, bold: true);
        using var pctFont = Art.Font(16 * s, bold: true);
        using var textFont = Art.Font(12 * s);
        using var smallFont = Art.Font(11 * s);
        using var nameFont = Art.Font(13 * s);
        using var nameFallback = new Font("Segoe UI", 13 * s, GraphicsUnit.Pixel); // for names Cinzel can't spell
        using var symbolFont = new Font("Segoe UI Symbol", 13.5f * s, GraphicsUnit.Pixel);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var rows = Rows();
        // A limit that will fill before it resets is written in orange.
        Color RowColor(int i) => rows[i].Limit?.FullAt(rows[i].Window) != null ? Theme.Level(75) : Theme.Muted;

        // Text with the game's dark drop shadow, so it reads on the wood.
        void Write(string text, Font font, Color color, float x, float y)
        {
            using var shadow = new SolidBrush(Color.Black); // hard: it has to read on textured wood
            using var brush = new SolidBrush(color);
            if (Theme.Warcraft) g.DrawString(text, font, shadow, x + s, y + s);
            g.DrawString(text, font, brush, x, y);
        }

        void DrawPercent(Limit? limit, float y)
        {
            var pct = Fmt.Percent(limit, settings.ShowRemaining);
            Write(pct, pctFont, Theme.Fg, right - g.MeasureString(pct, pctFont).Width, y);
        }

        // The plain card's bar: a rounded track, filled with the usage colour.
        void DrawPill(RectangleF bar, Limit? limit)
        {
            var track = new RectangleF(bar.X, bar.Y + bar.Height / 2 - 4 * s, bar.Width, 8 * s);
            using (var path = Rounded(track, track.Height)) using (var b = new SolidBrush(Theme.Track)) g.FillPath(b, path);
            if (limit is not { UsedNow: > 0 } l) return;
            var fill = track with { Width = Math.Max(track.Height, track.Width * (float)(l.UsedNow / 100)) };
            using var fillPath = Rounded(fill, fill.Height);
            using (var b = new SolidBrush(Theme.Level(l.UsedNow))) g.FillPath(b, fillPath); // solid, as the terminal's plain bar
            if (settings.PulseHigh && l.UsedNow >= PulseAt)
            {
                double phase = 0.5 + 0.5 * Math.Sin(Environment.TickCount64 / 1000.0 * Math.PI * 2 * 0.8); // 0.8 Hz
                using var dim = new SolidBrush(Color.FromArgb((int)(140 * phase), Theme.Bg));
                g.FillPath(dim, fillPath);
            }
        }

        // The WoW loading bar. Its frame is in the cached background (Art.LoadingBar); in its well goes the fill, lit along
        // the top and dark along the bottom like the game's, with a bright leading edge.
        void DrawBar(RectangleF bar, Limit? limit)
        {
            if (!Theme.Warcraft) { DrawPill(bar, limit); return; }
            if (limit is not { UsedNow: > 0 } l) return;
            var well = Art.BarWell(bar);
            var fill = well with { Width = Math.Max(2 * s, well.Width * (float)(Math.Min(l.UsedNow, 100) / 100)) };
            var c = Theme.BarFill(l.UsedNow);
            using (var b = new LinearGradientBrush(RectangleF.Inflate(fill, 0, 1), Color.Black, Color.Black, LinearGradientMode.Vertical)
            {
                InterpolationColors = new ColorBlend { Colors = [Theme.Shade(c, 1.7f), c, Theme.Shade(c, 0.4f)], Positions = [0f, 0.45f, 1f] },
            }) g.FillRectangle(b, fill);
            using (var edge = new Pen(Color.FromArgb(170, Theme.Shade(c, 2.2f)), Math.Max(1, s))) g.DrawLine(edge, fill.Right - s / 2, fill.Top, fill.Right - s / 2, fill.Bottom);
            if (settings.PulseHigh && l.UsedNow >= PulseAt)
            {
                double phase = 0.5 + 0.5 * Math.Sin(Environment.TickCount64 / 1000.0 * Math.PI * 2 * 0.8); // 0.8 Hz
                using var dim = new SolidBrush(Color.FromArgb((int)(140 * phase), Theme.Bg));
                g.FillRectangle(dim, fill);
            }
        }

        // While only the marks move, just their column is repainted: draw nothing else.
        bool marksOnly = panelRows.Count > 0 && MarkArea.Contains(e.ClipRectangle);
        if (panelRows.Count > 0)
        {
            using var ellipsis = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
            using var ringFont = Art.Font(9 * s, bold: true);
            using var trackPen = new Pen(Color.FromArgb(200, 6, 5, 4), 2.5f * s);
            using var fgBrush = new SolidBrush(Theme.Fg);
            double t = Environment.TickCount64 / 1000.0;
            float lift = animate ? (float)(1 - Math.Cos(t * Math.PI * 2 / 1.6)) * s : 0; // the "!" bobs up 2 px and back every 1.6 s
            float? dig = animate ? (float)(t / 1.2 % 1) : null; // how far the pickaxe is through its 1.2 s swing; null: it stays still
            using var headerFont = Art.Font(11 * s, bold: true);
            // A group's header: its fold arrow in the marks' column, its name in its colour, its count, and a rule.
            void DrawHeader(PanelRow row, RectangleF box)
            {
                bool folded = settings.Folded.Contains(row.Group);
                float cx = box.X + MarkWidth * s / 2, cy = box.Y + box.Height / 2, a = 3.5f * s;
                PointF[] arrow = folded ? [new(cx - a * 0.6f, cy - a), new(cx + a * 0.8f, cy), new(cx - a * 0.6f, cy + a)]
                    : [new(cx - a, cy - a * 0.6f), new(cx + a, cy - a * 0.6f), new(cx, cy + a * 0.8f)];
                using (var b = new SolidBrush(Theme.Warcraft ? Theme.Gold : Theme.Muted)) g.FillPolygon(b, arrow);
                if (marksOnly) return;
                float x = box.X + (MarkWidth + 1) * s, y = box.Y + 3 * s;
                Write(row.Group, headerFont, GroupColor(row.Group), x, y);
                x += g.MeasureString(row.Group, headerFont).Width + 3 * s; // the count, a little apart
                Write($"{row.Count}", headerFont, Theme.Muted, x, y);
                x += g.MeasureString($"{row.Count}", headerFont).Width + 6 * s;
                using var rule = new Pen(Color.FromArgb(90, Theme.Warcraft ? Theme.Bronze : Theme.Muted), Math.Max(1, s));
                if (x < box.Right - 4 * s) g.DrawLine(rule, x, cy, box.Right - 2 * s, cy);
            }
            bool striped = chats.Select(c => c.Cwd.ToLowerInvariant()).Distinct().Count() > 1; // project colours only tell projects apart
            foreach (var row in panelRows)
            {
                var slot = RowBox(row);
                if (row.Chat is not { } chat) { DrawHeader(row, slot); continue; }
                if (striped) // the chat's project: a stripe in the margin before the row and a wash of its colour fading across it
                {
                    var tint = ProjectColor(chat.Cwd, Theme.Warcraft);
                    var wash = new RectangleF(slot.X - 2 * s, slot.Y + 2 * s, slot.Width * 0.55f, slot.Height - 4 * s);
                    using (var fade = new LinearGradientBrush(RectangleF.Inflate(wash, 1, 0), Color.FromArgb(Theme.Warcraft ? 70 : 55, tint), Color.FromArgb(0, tint), LinearGradientMode.Horizontal))
                        g.FillRectangle(fade, wash);
                    using var stripe = new SolidBrush(tint);
                    g.FillRectangle(stripe, slot.X - 5 * s, slot.Y + 3 * s, 2.5f * s, slot.Height - 6 * s);
                }
                var color = Chats.Status(chat.State).Color; // the state shows as the mark; its name is in the tooltip
                var markBox = new RectangleF(slot.X, slot.Y, MarkWidth * s, slot.Height);
                bool unread = Chats.Unread(chat, settings.Seen);
                if (Theme.Warcraft)
                {
                    if (chat.State == "blocked") Marks.Gold(g, "!", markBox, s, lift);
                    else if (unread) Marks.Gold(g, "?", markBox, s, 0); // "?" waits calmly; only "!" moves
                    else if (chat.State is "working" or "running") Marks.Pickaxe(g, markBox, s, dig);
                    else Marks.Dot(g, markBox, s, color);
                }
                else if (chat.State == "blocked") Marks.Badge(g, "!", Color.FromArgb(0xf0, 0x88, 0x3e), markBox, s);
                else if (unread) Marks.Badge(g, "?", Color.FromArgb(0x7c, 0xb9, 0xff), markBox, s);
                else Marks.Dot(g, markBox, s, color);
                if (marksOnly) continue;

                // Context ring on the right: fills and turns red as the chat's context fills up.
                var ring = new RectangleF(slot.Right - 22 * s, slot.Y + 2 * s, 21 * s, 21 * s);
                if (chat.Context is double ctx)
                {
                    g.DrawEllipse(trackPen, ring);
                    using var arc = new Pen(Theme.Level(ctx), 2 * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    if (ctx >= 1) g.DrawArc(arc, ring, -90, (float)(3.6 * ctx));
                    g.DrawString($"{ctx:0}", ringFont, fgBrush, RectangleF.Inflate(ring, 2 * s, 0), center);
                }

                float nameX = slot.X + (MarkWidth + 1) * s;
                var nameBox = new RectangleF(nameX, slot.Y + 3 * s, ring.Left - 6 * s - nameX, 20 * s);
                var name = chat.Name.Length > 0 ? chat.Name : chat.Id;
                var font = Art.Covers(name) ? nameFont : nameFallback;
                if (Theme.Warcraft) g.DrawString(name, font, Brushes.Black, nameBox with { X = nameBox.X + s, Y = nameBox.Y + s }, ellipsis); // hard shadow on the wood
                g.DrawString(name, font, fgBrush, nameBox, ellipsis);
            }
        }
        if (marksOnly) return;

        // The resize grip: three short diagonal strokes in the corner, gold on the iron frame, grey on the plain card.
        if (!settings.Locked)
            using (var grip = new Pen(Theme.Warcraft ? Theme.Gold : Theme.Muted, Math.Max(1, 1.4f * s)))
            {
                float gx = ClientSize.Width - 5 * s, gy = ClientSize.Height - 5 * s;
                for (int k = 1; k <= 3; k++) g.DrawLine(grip, gx - 3.5f * k * s, gy, gx, gy - 3.5f * k * s);
            }

        if (settings.Compact)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                float y = (Top0 + 26 * i) * s;
                Write(rows[i].Short, textFont, RowColor(i), pad, y + 2 * s);
                DrawPercent(rows[i].Limit, y);
                DrawBar(BarBox(i), rows[i].Limit);
            }
            return;
        }

        Write(Theme.Warcraft ? "Claude Usage" : "Claude usage", titleFont, Theme.Gold, pad, (Top0 - 1) * s);
        // Small command buttons, like the game's: a dark well, a bronze rim and a gold glyph.
        foreach (var (box, glyph) in new[] { (HideBox, "–"), (ConfettiBox, "✦"), (GearBox, "⚙"), (PlusBox, "+") })
        {
            if (!Theme.Warcraft) // the plain card: bare glyphs, the sparkle in Claude orange
            {
                using var plain = new SolidBrush(glyph == "✦" ? Theme.Level(75) : Theme.Muted);
                g.DrawString(glyph, symbolFont, plain, box, center);
                continue;
            }
            using (var well = new SolidBrush(Color.FromArgb(170, 8, 6, 4))) g.FillRectangle(well, box);
            using (var rim = new Pen(Theme.Bronze, Math.Max(1, s))) g.DrawRectangle(rim, box.X, box.Y, box.Width, box.Height);
            using var gold = new SolidBrush(Theme.Gold);
            g.DrawString(glyph, symbolFont, gold, box, center);
        }

        // Each limit: its line across the full width, then the bar with the percentage beside it, like a unit's hit points.
        for (int i = 0; i < rows.Count; i++)
        {
            float y = (Top0 + 28 + 44 * i) * s;
            Write(Fmt.Detail(rows[i].Label, rows[i].Limit, rows[i].Window), textFont, RowColor(i), pad, y);
            DrawBar(BarBox(i), rows[i].Limit);
            DrawPercent(rows[i].Limit, y + 17 * s);
        }

        var footer = DateTime.Now < opacityHintUntil ? $"opacity {Opacity:P0}"
            : error ?? (usage == null ? "No data yet: send a message in Claude Code" : $"updated {Fmt.Ago(usage.UpdatedAt)}");
        Write(footer, smallFont, Theme.Muted, pad, (Top0 + 23 + 44 * rows.Count) * s);
    }

    // Rectangle with corners of diameter d.
    static GraphicsPath Rounded(RectangleF r, float d)
    {
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Pixels the frame art leaves (mostly) transparent become the colour key, so the desktop shows there instead of black;
    // the rest are made opaque over dark wood, so soft edges don't fringe pink.
    static void KeyOutTransparency(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        var px = new int[bmp.Width * bmp.Height]; // 32-bit rows have no padding
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        int key = SeeThrough.ToArgb(), bg = Theme.Bg.ToArgb();
        for (int i = 0; i < px.Length; i++)
        {
            int a = px[i] >>> 24, c = px[i];
            if (a < 128) { px[i] = key; continue; }
            if (a == 255) continue;
            int Mix(int shift) => (((c >> shift) & 255) * a + ((bg >> shift) & 255) * (255 - a)) / 255;
            px[i] = unchecked((int)0xFF000000) | Mix(16) << 16 | Mix(8) << 8 | Mix(0);
        }
        Marshal.Copy(px, 0, data.Scan0, px.Length);
        bmp.UnlockBits(data);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        tray.Visible = false; // otherwise a dead icon lingers in the tray until hovered
        tray.Dispose();
        pulseTimer.Dispose();
        jobsWatcher?.Dispose();
        chatTip.Dispose();
        frameCache?.Dispose();
        ironShadow.Dispose();
        Sound.Close();
        if (trayIconHandle != 0) Native.DestroyIcon(trayIconHandle);
        base.OnFormClosed(e);
    }
}

// The "+" box: what Claude should do, and in which folder. Enter starts it in the background, Esc cancels.
sealed class NewChatForm : Form
{
    readonly TextBox task = new()
    {
        Multiline = true, WordWrap = true, Bounds = new(16, 16, 356, 80), BorderStyle = BorderStyle.FixedSingle,
        BackColor = Theme.Panel, ForeColor = Theme.Fg, PlaceholderText = "What should Claude do?",
    };
    readonly ComboBox folder = new() { Bounds = new(16, 104, 314, 24), FlatStyle = FlatStyle.Flat, BackColor = Theme.Panel, ForeColor = Theme.Fg };
    public string Prompt => task.Text.Trim();
    public string Folder => folder.Text.Trim();

    public NewChatForm(List<string> folders)
    {
        AutoScaleDimensions = new SizeF(96, 96); // laid out at 96 DPI, scaled to the monitor
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "New Claude chat — what should it do?  Enter starts"; // the box is focused, so its placeholder never shows
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        Cursor = Theme.Warcraft ? Art.Cursor : Cursors.Default;
        ClientSize = new Size(388, 178);
        DoubleBuffered = true;
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = new Font("Segoe UI", 9f);
        folder.Items.AddRange([.. folders]);
        folder.Text = folders.FirstOrDefault() ?? "";

        static Button Flat(string text, Rectangle bounds, Color back) =>
            new() { Text = text, Bounds = bounds, FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = Theme.Fg, FlatAppearance = { BorderColor = Theme.Track } };
        var browse = Flat("…", new(336, 103, 36, 26), Theme.Panel);
        browse.FlatAppearance.BorderColor = Theme.Bronze;
        var start = Flat("Start", new(276, 138, 96, 28), Theme.Warcraft ? Theme.Bg : Theme.Level(75));
        if (Theme.Warcraft) // the warcraftcn button: its own image, no border, gold Cinzel lettering
        {
            (start.BackgroundImage, start.BackgroundImageLayout, start.ForeColor) = (Art.Button, ImageLayout.Stretch, Theme.Gold);
            start.FlatAppearance.BorderSize = 0;
            start.Font = new Font(Art.Serif, 10f, FontStyle.Bold);
        }
        browse.Click += (_, _) =>
        {
            using var pick = new FolderBrowserDialog { Description = "Folder for the new chat", UseDescriptionForTitle = true, InitialDirectory = Folder };
            if (pick.ShowDialog(this) == DialogResult.OK) folder.Text = pick.SelectedPath;
        };
        start.Click += (_, _) =>
        {
            if (Prompt.Length == 0) { task.Focus(); return; }
            if (!Directory.Exists(Folder)) { folder.BackColor = Color.FromArgb(96, 44, 44); folder.Focus(); return; } // red tint: no such folder
            DialogResult = DialogResult.OK;
        };
        folder.TextChanged += (_, _) => folder.BackColor = Theme.Panel;
        AcceptButton = start; // Enter in the task box (Ctrl+Enter still makes a new line)
        Controls.AddRange([task, folder, browse, start]);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1; // DWMWA_USE_IMMERSIVE_DARK_MODE: dark title bar to match the card
        Native.DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    protected override void OnPaint(PaintEventArgs e) // the dark wood frame behind the fields
    {
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        if (Theme.Warcraft) Art.Frame(e.Graphics, Art.Panel, ClientRectangle, Art.PanelEdge, 0.16f * DeviceDpi / 96f, Theme.Bg);
        else base.OnPaint(e);
    }
}

// A click-through, see-through window over the card for a moment, closing itself when done: confetti in the plain look,
// the golden level-up glow in the Warcraft look, or the click-spam burst. A layered window with per-pixel alpha, so glows
// and soft edges blend with whatever is behind it.
sealed class Confetti : Form
{
    public enum Style { Confetti, LevelUp, Gore }

    sealed class Piece
    {
        public float X, Y, Vx, Vy, Angle, Spin, Size, Length, Phase;
        public required Color Color;
        public bool Round, Spark; // Spark: one of the level-up's twinkling stars
        public int Born, Life;
    }

    readonly Style style;
    readonly int frames; // at ~60 a second
    readonly List<Piece> pieces = [];
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    readonly float scale;
    readonly RectangleF source; // the card (or the strip by the tray), in this window's pixels
    int frame;

    public static void Pop(Rectangle spawn, float scale, Style style) { var c = new Confetti(spawn, scale, style); c.Show(); c.Render(); }

    Confetti(Rectangle spawn, float scale, Style style)
    {
        (this.scale, this.style) = (scale, style);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        // Room around the card: confetti flies up and flutters down, the burst goes every way, the level-up rises.
        var (side, up, down) = style switch { Style.Gore => (216f, 396f, 180f), Style.LevelUp => (40f, 300f, 24f), _ => (120f, 220f, 100f) };
        Bounds = Rectangle.FromLTRB(spawn.Left - (int)(side * scale), spawn.Top - (int)(up * scale), spawn.Right + (int)(side * scale), spawn.Bottom + (int)(down * scale));
        source = new RectangleF(spawn.Left - Left, spawn.Top - Top, spawn.Width, spawn.Height);
        frames = style == Style.LevelUp ? 150 : 100;
        if (style != Style.LevelUp) Burst();
        timer.Tick += (_, _) => { if (++frame > frames) Close(); else { Step(); Render(); } };
        timer.Start();
    }

    // Confetti: an upward fan of paper strips and dots. The burst: blood and chunks flying every way.
    void Burst()
    {
        bool gore = style == Style.Gore;
        var rnd = Random.Shared;
        Color[] colors = gore
            ? [Color.FromArgb(170, 10, 10), Color.FromArgb(200, 20, 16), Color.FromArgb(232, 38, 30), Color.FromArgb(140, 6, 6), Color.FromArgb(150, 52, 40)]
            : [Theme.Level(0), Theme.Level(50), Theme.Level(75), Theme.Level(100), Theme.Fg, Color.FromArgb(150, 180, 240)];
        for (int i = 0; i < (gore ? 170 : 90); i++)
        {
            double angle = -Math.PI / 2 + (rnd.NextDouble() - 0.5) * (gore ? 5.0 : 1.8); // gore: nearly all round; confetti: about ±50°
            float speed = (gore ? 5 + rnd.NextSingle() * 12 : 4 + rnd.NextSingle() * 7) * scale;
            pieces.Add(new Piece
            {
                X = source.X + rnd.NextSingle() * source.Width, Y = source.Y + rnd.NextSingle() * source.Height,
                Vx = (float)Math.Cos(angle) * speed, Vy = (float)Math.Sin(angle) * speed,
                Angle = rnd.NextSingle() * 360, Spin = (rnd.NextSingle() - 0.5f) * 24,
                Size = (gore ? 2 + rnd.NextSingle() * 6 : 2.5f + rnd.NextSingle() * 3) * scale, Color = colors[rnd.Next(colors.Length)],
                Round = gore ? rnd.Next(4) != 0 : rnd.Next(4) == 0, // gore: mostly droplets, some chunks
            });
        }
    }

    // The level-up, after WoW's: for its first second, golden streaks shoot up out of the card, gathering speed, with
    // sparkles drifting up among them.
    void Emit()
    {
        if (frame > 70) return;
        var rnd = Random.Shared;
        for (int i = 0, n = frame < 12 ? 3 : 1; i < n; i++)
            pieces.Add(new Piece
            {
                X = source.X + rnd.NextSingle() * source.Width, Y = source.Y + source.Height * (0.45f + 0.55f * rnd.NextSingle()),
                Vy = -(1.2f + rnd.NextSingle() * 2.6f) * scale, Length = (16 + rnd.NextSingle() * 46) * scale, Size = (1.2f + rnd.NextSingle() * 2.2f) * scale,
                Color = rnd.Next(3) == 0 ? Color.FromArgb(255, 255, 236) : Color.FromArgb(255, 222, 120), Born = frame, Life = 30 + rnd.Next(26),
            });
        if (frame % 3 == 0)
            pieces.Add(new Piece
            {
                Spark = true, X = source.X + rnd.NextSingle() * source.Width, Y = source.Y + rnd.NextSingle() * source.Height,
                Vx = (rnd.NextSingle() - 0.5f) * 0.4f * scale, Vy = -(0.4f + rnd.NextSingle() * 0.9f) * scale, Size = (1.8f + rnd.NextSingle() * 2.4f) * scale,
                Phase = rnd.NextSingle() * 6.28f, Color = Color.FromArgb(255, 246, 200), Born = frame, Life = 45 + rnd.Next(40),
            });
    }

    void Step()
    {
        if (style == Style.LevelUp)
        {
            Emit();
            foreach (var p in pieces) { p.Vy *= p.Spark ? 1.01f : 1.025f; p.X += p.Vx; p.Y += p.Vy; } // rising, faster and faster
            pieces.RemoveAll(p => frame - p.Born > p.Life);
            return;
        }
        foreach (var p in pieces)
        {
            p.Vy += 0.3f * scale; // gravity
            p.Vx *= 0.97f; p.Vy *= 0.97f; // air drag, so pieces flutter down
            p.X += p.Vx; p.Y += p.Vy;
            p.Angle += p.Spin;
        }
    }

    void Render()
    {
        using var image = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image)) { g.SmoothingMode = SmoothingMode.AntiAlias; Draw(g); }
        Native.ShowLayered(Handle, image, Location);
    }

    void Draw(Graphics g)
    {
        if (style == Style.LevelUp) { DrawLevelUp(g); return; }
        float shrink = Math.Min(1f, (frames - frame) / 25f); // pieces shrink away at the end instead of fading
        foreach (var p in pieces)
        {
            using var brush = new SolidBrush(p.Color);
            float s = p.Size * shrink;
            if (p.Round) { g.FillEllipse(brush, p.X - s / 2, p.Y - s / 2, s, s); continue; }
            double a = p.Angle * Math.PI / 180;
            float cos = (float)Math.Cos(a), sin = (float)Math.Sin(a), hw = s, hh = s / 2; // 2:1 paper strip
            PointF Corner(float dx, float dy) => new(p.X + dx * cos - dy * sin, p.Y + dx * sin + dy * cos);
            g.FillPolygon(brush, [Corner(-hw, -hh), Corner(hw, -hh), Corner(hw, hh), Corner(-hw, hh)]);
        }
    }

    static int Alpha(float a) => (int)Math.Clamp(a * 255, 0, 255);

    void DrawLevelUp(Graphics g)
    {
        // A golden column of light up through the card, swelling for a moment, then fading; and a flash at its base.
        float column = frame < 10 ? frame / 10f : Math.Max(0, 1 - (frame - 10) / 70f);
        if (column > 0)
        {
            var beam = RectangleF.FromLTRB(source.Left - 6 * scale, source.Top - 140 * scale, source.Right + 6 * scale, source.Bottom);
            using var light = new LinearGradientBrush(RectangleF.Inflate(beam, 0, 1), Color.FromArgb(0, 255, 220, 120), Color.FromArgb(Alpha(0.35f * column), 255, 200, 70), LinearGradientMode.Vertical);
            g.FillRectangle(light, beam);
        }
        float flash = Math.Max(0, 1 - frame / 45f);
        if (flash > 0)
        {
            float w = source.Width * (1 + 0.4f * (1 - flash)), h = 34 * scale * (1 + 0.5f * (1 - flash));
            var spot = new RectangleF(source.X + source.Width / 2 - w / 2, source.Bottom - h / 2, w, h);
            using var path = new GraphicsPath();
            path.AddEllipse(spot);
            using var glow = new PathGradientBrush(path) { CenterColor = Color.FromArgb(Alpha(0.8f * flash), 255, 236, 160), SurroundColors = [Color.FromArgb(0, 255, 190, 60)] };
            g.FillEllipse(glow, spot);
        }
        foreach (var p in pieces)
        {
            float t = (frame - p.Born) / (float)p.Life, a = t < 0.15f ? t / 0.15f : Math.Max(0, (1 - t) / 0.85f);
            if (p.Spark)
            {
                float twinkle = a * (0.55f + 0.45f * MathF.Sin((frame - p.Born) * 0.45f + p.Phase)), r = p.Size;
                using (var halo = new SolidBrush(Color.FromArgb(Alpha(0.28f * twinkle), 255, 200, 80))) g.FillEllipse(halo, p.X - r, p.Y - r, 2 * r, 2 * r);
                using var star = new Pen(Color.FromArgb(Alpha(0.9f * twinkle), p.Color), Math.Max(1, 0.25f * r));
                g.DrawLine(star, p.X - r * 1.4f, p.Y, p.X + r * 1.4f, p.Y);
                g.DrawLine(star, p.X, p.Y - r * 1.4f, p.X, p.Y + r * 1.4f);
                continue;
            }
            // A streak: a bright head with a tail fading behind it, longer as it speeds up, in a soft orange halo.
            float length = p.Length * (0.6f + 0.4f * Math.Min(1, -p.Vy / (3 * scale)));
            var along = new RectangleF(p.X - 1, p.Y - 1, 2, length + 2);
            using (var haloBrush = new LinearGradientBrush(along, Color.FromArgb(Alpha(0.35f * a), 255, 180, 40), Color.FromArgb(0, 255, 180, 40), LinearGradientMode.Vertical))
            using (var halo = new Pen(haloBrush, p.Size * 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(halo, p.X, p.Y, p.X, p.Y + length);
            using var coreBrush = new LinearGradientBrush(along, Color.FromArgb(Alpha(a), p.Color), Color.FromArgb(0, p.Color), LinearGradientMode.Vertical);
            using var core = new Pen(coreBrush, p.Size) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(core, p.X, p.Y, p.X, p.Y + length);
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        // WS_EX_TRANSPARENT (clicks pass through) | WS_EX_TOOLWINDOW (no Alt+Tab) | WS_EX_NOACTIVATE | WS_EX_LAYERED (per-pixel alpha)
        get { var cp = base.CreateParams; cp.ExStyle |= 0x20 | 0x80 | 0x08000000 | 0x80000; return cp; }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Dispose();
        base.OnFormClosed(e);
    }
}

// The Warcraft look's shadow: a soft one under the card's iron, its shape and hinges, to lift it off the desktop. The card's
// see-through colour key can't be half see-through, so the shadow is its own click-through window just under the card:
// drawn once per card size and look, and only moved while the card moves.
sealed class CardShadow : Form
{
    Bitmap? image, source;
    int margin;
    byte shownAlpha;

    public CardShadow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        // WS_EX_TRANSPARENT (clicks pass through) | WS_EX_TOOLWINDOW (no Alt+Tab) | WS_EX_NOACTIVATE | WS_EX_LAYERED (per-pixel alpha)
        get { var cp = base.CreateParams; cp.ExStyle |= 0x20 | 0x80 | 0x08000000 | 0x80000; return cp; }
    }

    // Under the card as it is now. `shape` is its frame (pixels not `clear` are the card); a new one is shadowed anew.
    public void Follow(Form card, Bitmap shape, int clear, float s)
    {
        byte alpha = (byte)Math.Round(255 * card.Opacity);
        bool fresh = !ReferenceEquals(shape, source);
        if (fresh) { image?.Dispose(); (image, margin) = Of(shape, clear, s); source = shape; }
        var at = new Point(card.Left - margin, card.Top - margin);
        if (!Visible) { Show(); fresh = true; }
        if (fresh || alpha != shownAlpha) { Native.ShowLayered(Handle, image!, at, alpha); shownAlpha = alpha; }
        if (TopMost != card.TopMost) TopMost = card.TopMost;
        Native.SetWindowPos(Handle, card.Handle, at.X, at.Y, 0, 0, 0x0001 | 0x0010); // right under the card: SWP_NOSIZE | SWP_NOACTIVATE
    }

    // A shape's shadow, black with alpha: blurred and a little lower, a darker rim close around it, none under the shape
    // itself (the card can be made half see-through). With the margin it needs on each side.
    public static (Bitmap image, int margin) Of(Bitmap shape, int clear, float s)
    {
        int r = Math.Max(1, (int)Math.Round(4 * s)), drop = (int)Math.Round(5 * s), m = 3 * r + drop + 1;
        int w = shape.Width + 2 * m, h = shape.Height + 2 * m;
        var px = new int[shape.Width * shape.Height];
        var data = shape.LockBits(new Rectangle(0, 0, shape.Width, shape.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        shape.UnlockBits(data);
        byte[] inside = new byte[w * h], lower = new byte[w * h];
        for (int y = 0; y < shape.Height; y++)
            for (int x = 0; x < shape.Width; x++)
                if (px[y * shape.Width + x] != clear) { inside[(y + m) * w + x + m] = 255; lower[(y + m + drop) * w + x + m] = 255; }
        byte[] soft = Blur(lower, w, h, r), rim = Blur(inside, w, h, Math.Max(1, (int)Math.Round(s)));
        var argb = new int[w * h];
        for (int i = 0; i < argb.Length; i++) argb[i] = Math.Max(soft[i] * 70, rim[i] * 85) / 100 * (255 - inside[i]) / 255 << 24;
        var image = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var to = image.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(argb, 0, to.Scan0, argb.Length);
        image.UnlockBits(to);
        return (image, m);
    }

    // Three box blurs of radius r across, then down: near enough a Gaussian of σ ≈ r.
    static byte[] Blur(byte[] a, int w, int h, int r)
    {
        byte[] x = (byte[])a.Clone(), t = new byte[a.Length];
        for (int pass = 0; pass < 3; pass++) { Box(x, t, h, w, r, 1, w); Box(t, x, w, h, r, w, 1); }
        return x;
    }

    // One box blur along `lines` lines of `n` pixels, `step` apart within a line, the lines `stride` apart.
    static void Box(byte[] src, byte[] dst, int lines, int n, int r, int step, int stride)
    {
        for (int line = 0; line < lines; line++)
        {
            int start = line * stride, sum = 0;
            int At(int k) => src[start + Math.Clamp(k, 0, n - 1) * step];
            for (int k = -r; k <= r; k++) sum += At(k);
            for (int k = 0; k < n; k++)
            {
                dst[start + k * step] = (byte)(sum / (2 * r + 1));
                sum += At(k + r + 1) - At(k - r);
            }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        image?.Dispose();
        base.OnFormClosed(e);
    }
}

// A chat row's state mark, drawn as vector shapes (no Blizzard art). Warcraft look: a gold quest-giver "!" (needs you),
// a gold "?" (finished since you last looked), a pickaxe (working). Plain look: an orange or blue disc with "!" or "?".
static class Marks
{
    static readonly FontFamily Chunky = LoadChunky();
    static readonly StringFormat Centre = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

    static FontFamily LoadChunky()
    {
        try { return new FontFamily("Arial Black"); }
        catch (ArgumentException) { return FontFamily.GenericSansSerif; }
    }

    // A chunky gold glyph, black-outlined and glowing; lift raises it (the "!" bobs).
    public static void Gold(Graphics g, string glyph, RectangleF box, float s, float lift)
    {
        using var path = new GraphicsPath();
        path.AddString(glyph, Chunky, (int)FontStyle.Bold, 20 * s, PointF.Empty, StringFormat.GenericTypographic);
        var b = path.GetBounds();
        using (var place = new Matrix())
        {
            place.Translate(box.X + (box.Width - b.Width) / 2 - b.X, box.Y + (box.Height - b.Height) / 2 - b.Y - lift);
            path.Transform(place);
        }
        foreach (var (width, alpha) in new[] { (6f, 40), (4f, 70), (2.5f, 110) }) // a soft orange glow, widest and faintest first
            using (var glow = new Pen(Color.FromArgb(alpha, 255, 170, 0), width * s) { LineJoin = LineJoin.Round })
                g.DrawPath(glow, path);
        using (var gold = new LinearGradientBrush(RectangleF.Inflate(path.GetBounds(), 0, 1), Color.Black, Color.Black, LinearGradientMode.Vertical)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Color.FromArgb(0xff, 0xf7, 0xb0), Color.FromArgb(0xff, 0xd1, 0x00), Color.FromArgb(0xe0, 0x7b, 0x00)],
                Positions = [0f, 0.45f, 1f],
            },
        }) g.FillPath(gold, path);
        using var outline = new Pen(Color.Black, Math.Max(1, 0.9f * s)) { LineJoin = LineJoin.Round };
        g.DrawPath(outline, path);
    }

    // The plain look's mark: a 16 px disc with a dark glyph.
    public static void Badge(Graphics g, string glyph, Color fill, RectangleF box, float s)
    {
        float d = 16 * s;
        var disc = new RectangleF(box.X + (box.Width - d) / 2, box.Y + (box.Height - d) / 2, d, d);
        using (var b = new SolidBrush(fill)) g.FillEllipse(b, disc);
        using var font = new Font("Segoe UI", 11 * s, FontStyle.Bold, GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Color.FromArgb(31, 30, 29));
        g.DrawString(glyph, font, ink, disc, Centre);
    }

    public static void Dot(Graphics g, RectangleF box, float s, Color color)
    {
        using var b = new SolidBrush(color);
        g.FillEllipse(b, box.X + (box.Width - 8 * s) / 2, box.Y + (box.Height - 8 * s) / 2, 8 * s, 8 * s);
    }

    // Fantasy Terminal's pickaxe (its SVG, a 16-unit box drawn 18 px), mining as it does there (skin-wow.css,
    // pick-swing): lifted slowly, a held breath, down hard, kicked back off the rock, and sparks where the point lands.
    // dig: how far through the 1.2 s swing; null: still, as the terminal's is with animations off.
    public static void Pickaxe(Graphics g, RectangleF box, float s, float? dig)
    {
        float k = 18 * s / 16, ox = box.X + (box.Width - 18 * s) / 2, oy = box.Y + (box.Height - 18 * s) / 2;
        using var place = new Matrix();
        place.Translate(ox, oy);
        place.Scale(k, k);
        place.RotateAt(dig is { } d ? SwingAt(d) : 0, new PointF(1.92f, 14.4f)); // it turns on the grip, 12% 90% of the icon
        using var handle = new GraphicsPath();
        handle.AddPolygon(new PointF[] { new(1.23f, 14.03f), new(9.63f, 5.63f), new(10.76f, 6.76f), new(2.36f, 15.16f) });
        using var head = new GraphicsPath();
        Quad(head, new(1.5f, 3.5f), new(15, .5f), new(12.5f, 14.5f));
        Quad(head, new(12.5f, 14.5f), new(12, 3.5f), new(1.5f, 3.5f));
        head.CloseFigure();
        handle.Transform(place);
        head.Transform(place);
        // The terminal's outline (drop-shadows): a faint warm glow, a 1 px shadow below, a thin black edge.
        foreach (var (width, alpha) in new[] { (6f, 22), (4f, 36), (2.5f, 52) })
            using (var glow = new Pen(Color.FromArgb(alpha, 255, 214, 150), width * s) { LineJoin = LineJoin.Round })
            { g.DrawPath(glow, handle); g.DrawPath(glow, head); }
        using (var drop = new Matrix()) using (var shade = new SolidBrush(Color.Black))
        {
            drop.Translate(0, s);
            using var h = (GraphicsPath)handle.Clone(); using var p = (GraphicsPath)head.Clone();
            h.Transform(drop); p.Transform(drop);
            g.FillPath(shade, h); g.FillPath(shade, p);
        }
        using (var edge = new Pen(Color.FromArgb(220, 0, 0, 0), 1.4f * s) { LineJoin = LineJoin.Round })
        { g.DrawPath(edge, handle); g.DrawPath(edge, head); }
        // Light oak and polished iron, the gradients turning with the pick as the terminal's do.
        using (var wood = new LinearGradientBrush(new PointF(0, 0), new PointF(0, 16), Color.FromArgb(0xd2, 0x9a, 0x58), Color.FromArgb(0x8f, 0x5d, 0x2c)))
        {
            wood.Transform = place;
            g.FillPath(wood, handle);
        }
        using (var iron = new LinearGradientBrush(new PointF(0, 0), new PointF(16, 16), Color.White, Color.White)
        {
            InterpolationColors = new ColorBlend { Colors = [Color.White, Color.FromArgb(0xe4, 0xde, 0xd0), Color.FromArgb(0xb5, 0xaf, 0xa2)], Positions = [0f, .5f, 1f] },
        })
        {
            iron.Transform = place;
            g.FillPath(iron, head);
        }
        if (dig is not { } at) return;
        foreach (var (from, peak, gone, x, y, flyX, flyY, grow, dots) in Sparks)
        {
            float p = at * 100;
            if (p <= from || p >= gone) continue;
            bool rising = p < peak;
            float e = Ease(.25f, .1f, .25f, 1, rising ? (p - from) / (peak - from) : (p - peak) / (gone - peak)); // CSS "ease"
            float alpha = rising ? e : 1 - e, size = rising ? 1 + (grow - 1) * e : grow + (.5f - grow) * e;
            float cx = x + (rising ? 0 : flyX * e), cy = y + (rising ? 0 : flyY * e);
            foreach (var (dx, dy, r, rgb) in dots)
                using (var spark = new SolidBrush(Color.FromArgb((int)(255 * alpha), Color.FromArgb(rgb))))
                {
                    float rr = r * size * s;
                    g.FillEllipse(spark, ox + (cx + dx * size) * s - rr, oy + (cy + dy * size) * s - rr, 2 * rr, 2 * rr);
                }
        }
    }

    // A quadratic curve (an SVG Q) as the cubic GDI+ draws.
    static void Quad(GraphicsPath path, PointF a, PointF c, PointF b) =>
        path.AddBezier(a, new PointF(a.X + 2 * (c.X - a.X) / 3, a.Y + 2 * (c.Y - a.Y) / 3), new PointF(b.X + 2 * (c.X - b.X) / 3, b.Y + 2 * (c.Y - b.Y) / 3), b);

    // pick-swing's keys: when (% of the swing), the angle (°, clockwise), and the easing on to the next key (CSS cubic-bezier).
    static readonly (float at, float deg, float x1, float y1, float x2, float y2)[] Swing =
    [
        (0, 10, .45f, 0, .4f, 1), // on the rock: lifted slowly
        (54, -26, 0, 0, .58f, 1), // up (ease-out)
        (62, -29, .75f, 0, 1, .35f), // a held breath, then down hard
        (70, 12, 0, 0, .58f, 1), // the smash (ease-out)
        (74, 5, .42f, 0, 1, 1), // the rock kicks it back (ease-in)
        (79, 10, 0, 0, 1, 1), // and it rests there
        (100, 10, 0, 0, 1, 1),
    ];

    // The sparks (spark-left, spark-right): when (%) each flashes in, is brightest and is gone; its centre in the 18 px
    // icon; how far it flies; its size at the flash; its dots (offset, radius, colour), shrinking to half as they go.
    static readonly (float from, float peak, float gone, float x, float y, float flyX, float flyY, float grow, (float dx, float dy, float r, int rgb)[] dots)[] Sparks =
    [
        (69, 70.5f, 88, 13.8f, 15.3f, -5, -6, 1.3f, [(0, 0, .8f, 0xfffbe6), (-2, .5f, .7f, 0xffd36a), (1, -1.5f, .6f, 0xffe9a8), (-1, -2.5f, .5f, 0xffb030)]),
        (70, 71.5f, 86, 14.8f, 15.8f, 1.5f, -5, 1.2f, [(0, 0, .8f, 0xfffbe6), (1.5f, .5f, .7f, 0xffc04a), (.5f, -1.5f, .6f, 0xfff3c4)]),
    ];

    public static float SwingAt(float at)
    {
        float p = at * 100;
        int i = 0;
        while (i < Swing.Length - 2 && p >= Swing[i + 1].at) i++;
        var (a, b) = (Swing[i], Swing[i + 1]);
        return a.deg + (b.deg - a.deg) * Ease(a.x1, a.y1, a.x2, a.y2, (p - a.at) / (b.at - a.at));
    }

    // CSS cubic-bezier(x1, y1, x2, y2) at progress x: the curve's t for x found by halving, then its y.
    static float Ease(float x1, float y1, float x2, float y2, float x)
    {
        static float B(float a, float b, float t) => 3 * a * t * (1 - t) * (1 - t) + 3 * b * t * t * (1 - t) + t * t * t;
        float lo = 0, hi = 1;
        for (int i = 0; i < 24; i++) { float mid = (lo + hi) / 2; if (B(x1, x2, mid) < x) lo = mid; else hi = mid; }
        return B(y1, y2, (lo + hi) / 2);
    }
}

static class Native
{
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(int action, int param, out bool value, int winIni);
    // Windows' "Animation effects" setting (SPI_GETCLIENTAREAANIMATION); on if it can't tell.
    public static bool AnimationsOn => !SystemParametersInfo(0x1042, 0, out bool on, 0) || on;

    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadCursorFromFileW")] public static extern nint LoadCursorFromFile(string fileName);
    [DllImport("userenv.dll", SetLastError = true)] public static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);
    [DllImport("userenv.dll")] public static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern int mciSendString(string command, StringBuilder? ret, int retLength, nint callback);
    [DllImport("user32.dll")] static extern nint GetDC(nint window);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [StructLayout(LayoutKind.Sequential)] struct Pt { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Sz { public int Cx, Cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(nint window, nint dst, ref Pt at, ref Sz size, nint src, ref Pt from, int key, ref Blend blend, int flags);

    // Makes a 32-bit image a layered window's whole content at the given screen position, keeping its alpha per pixel.
    public static bool ShowLayered(nint window, Bitmap image, Point at, byte alpha = 255)
    {
        nint screen = GetDC(0), memory = CreateCompatibleDC(screen), bitmap = image.GetHbitmap(Color.FromArgb(0)), old = SelectObject(memory, bitmap);
        try
        {
            var (pos, size, from) = (new Pt { X = at.X, Y = at.Y }, new Sz { Cx = image.Width, Cy = image.Height }, new Pt());
            var blend = new Blend { Alpha = alpha, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA; the whole of it as see-through as asked
            return UpdateLayeredWindow(window, screen, ref pos, ref size, memory, ref from, 0, ref blend, 2); // ULW_ALPHA
        }
        finally { SelectObject(memory, old); DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
    }
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern nint GetConsoleWindow();
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int infoClass, nint buffer, int length, out int needed);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint window, int flags);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);

    // Another process's command line (ProcessCommandLineInformation: a UNICODE_STRING followed by its text), or null.
    public static string? CommandLine(int pid)
    {
        nint process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == 0) return null;
        try
        {
            NtQueryInformationProcess(process, 60, 0, 0, out int needed);
            if (needed <= 0) return null;
            nint buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (NtQueryInformationProcess(process, 60, buffer, needed, out _) != 0) return null;
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(process); }
    }

    // The window a console process shows in: its console window, or in Windows Terminal the terminal window that owns its
    // pseudo-console window. Borrows the process's console for a moment (the widget has none of its own). 0 if it can't.
    public static nint ConsoleWindowOf(int pid)
    {
        if (!AttachConsole(pid)) return 0;
        nint console = GetConsoleWindow();
        FreeConsole();
        return console == 0 ? 0 : GetAncestor(console, 3) is not 0 and var root ? root : console; // GA_ROOTOWNER
    }

    // Allowed because the widget was just clicked, so it's the foreground window handing over.
    public static void Focus(nint window)
    {
        if (IsIconic(window)) ShowWindow(window, 9); // SW_RESTORE
        SetForegroundWindow(window);
    }
}

static class SelfTest
{
    public static int Run()
    {
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        var failures = new List<string>();
        void Check(bool ok, string name) { if (!ok) failures.Add(name); }

        var u = Usage.Parse($$$"""
            {"rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":{{{now + 3 * 3600 + 150}}}},
             "seven_day":{"used_percentage":141,"resets_at":{{{now - 10}}}}},"updated_at":{{{now}}}}
            """)!;
        Check(u.Session is { Used: 23.5 }, "parses session %");
        Check(u.Week is { Used: 100 }, "clamps to 100%");
        Check(u.Week!.UsedNow == 0 && u.Week.HasReset, "passed reset counts as 0%");
        Check(Fmt.Until(u.Session!.ResetsAt) == "3h 2m", "countdown");
        Check(Usage.Parse("""{"rate_limits":{"five_hour":{"used_percentage":"9"}}}""")!.Session == null, "ignores bad fields");
        Check(Usage.Parse("""{"other":1}""") == null && Usage.Parse("[]") == null, "no rate_limits = no data");
        Check(Fmt.Tooltip(u, null).Length <= 127 && Fmt.Tooltip(null, new string('x', 300)).Length == 127, "tooltip fits");
        Check(Theme.Level(0) == ColorTranslator.FromHtml("#1eb300") && Theme.Level(59) == Theme.Level(0) && Theme.Level(60) == ColorTranslator.FromHtml("#d86a00")
            && Theme.Level(85) == ColorTranslator.FromHtml("#c4141e") && Theme.Level(-5) == Theme.Level(0), "three levels: under 60, from 60, from 85");
        Theme.Warcraft = false;
        Check(Theme.Level(0) == ColorTranslator.FromHtml("#2bd45b") && Theme.Level(70) == ColorTranslator.FromHtml("#ff6a1a")
            && Theme.Bg == Color.FromArgb(31, 30, 29) && !Art.Covers("plain"), "the plain look keeps its own palette and font");
        Theme.Warcraft = true;
        Check(WidgetForm.JustReset(false, true) && !WidgetForm.JustReset(null, true) && !WidgetForm.JustReset(true, true)
            && !WidgetForm.JustReset(false, null), "confetti only on a live reset");
        Check(Fmt.Percent(u.Session, false) == "24%" && Fmt.Percent(u.Session, true) == "77% left"
            && Fmt.Percent(u.Week, true) == "100% left" && Fmt.Percent(null, true) == "–", "used / remaining text");
        Check(File.Exists(Sound.FilePath), "confetti.mp3 ships next to the exe");

        var parsed = Chats.Parse("""
            [{"id":"aa11","kind":"background","name":"fix bug","state":"working","cwd":"D:\\x"},
             {"id":"bb22","kind":"background","name":"ask","state":"blocked"},
             {"id":"cc33","kind":"background","name":"old","state":"done"},
             {"id":"x; rm","kind":"background","state":"working"},
             {"pid":1,"kind":"interactive","id":"dd44","state":"working"}, 7]
            """);
        Check(parsed.Select(c => c.Id).SequenceEqual(["aa11", "bb22", "cc33"]) && parsed[0] is { Name: "fix bug", Cwd: @"D:\x" }, "parses background chats only");
        var pasted = Chats.Parse($$"""
            [{"id":"ee55","kind":"background","name":"first line\n{{new string('x', 50000)}}","state":"failed"},
             {"id":"ff66","kind":"background","name":"{{new string('y', 300)}}","state":"working"}]
            """);
        Check(pasted[0].Name == "first line" && pasted[1].Name.Length == 121, "a pasted-log name is cut to one short line");
        var live = Chats.Parse("""
            [{"id":"a1","kind":"background","state":"working","status":"idle","pid":1},
             {"id":"a2","kind":"background","state":"done","status":"busy","pid":2},
             {"id":"a3","kind":"background","state":"working","status":"waiting","pid":3},
             {"id":"a4","kind":"background","state":"blocked","status":"idle","pid":4},
             {"id":"a5","kind":"background","state":"working"}]
            """);
        Check(live.Select(c => c.State).SequenceEqual(["done", "working", "blocked", "blocked", "working"]), "a running chat's live status wins over its stale state");
        var first = parsed.Select(c => c with { UpdatedAt = "t0" }).ToList();
        var lastSeen = first.ToDictionary(c => c.Id, c => c.UpdatedAt); // the first list: all seen
        Check(Chats.Visible(first, lastSeen).Select(c => c.Id).SequenceEqual(["bb22", "aa11"]), "hides finished chats you've seen, needs-input first");
        var later = first.Select(c => c.Id == "aa11" ? c with { State = "done", UpdatedAt = "t1" } : c).ToList();
        Check(Chats.Visible(later, lastSeen).Select(c => c.Id).SequenceEqual(["bb22", "aa11"]) && Chats.Unread(later[0], lastSeen), "a chat that finished since you looked is listed, unread");
        lastSeen["aa11"] = "t1";
        Check(Chats.Visible(later, lastSeen).Select(c => c.Id).SequenceEqual(["bb22"]) && !Chats.Unread(later[0], lastSeen), "opening it, or Mark as read, clears it");
        Check(Chats.Unread(later[0] with { UpdatedAt = "t2" }, lastSeen) && !Chats.Unread(later[1], null) && !Chats.Unread(later[0] with { UpdatedAt = "" }, null),
            "finishing again makes it unread again; only done chats with a known finish count");
        var odd = Chats.Parse("""[{"id":"e1","kind":"background","name":"ship it 🚀️ now","state":"failed","cwd":""}]""")[0];
        Check(odd.Name == "ship it now" && Chats.Status("failed").Color is { R: > 200, G: < 130 } && !Chats.Tooltip(odd).Contains("\n\n"),
            "emoji dropped from names, failed is loud, no blank popup line");
        Check(Chats.Status("blocked").Text == "needs input" && Chats.Status("whatever").Text == "whatever", "status labels");
        var t0 = DateTimeOffset.Now;
        var pace = new Limit(60, t0.AddHours(3)); // 2 h into a 5 h window at 30 %/h: full in 80 min
        Check(pace.FullAt(TimeSpan.FromHours(5)) is { } fullAt && Math.Abs((fullAt - t0).TotalMinutes - 80) < 1, "forecasts when a limit fills");
        Check(new Limit(50, t0.AddHours(2.5)).FullAt(TimeSpan.FromHours(5)) == null
            && new Limit(10, t0.AddHours(4.9)).FullAt(TimeSpan.FromHours(5)) == null, "no forecast when it lasts, or too early to tell");
        Check(Fmt.Detail("5-hour", pace, TimeSpan.FromHours(5)).Contains("full ~"), "forecast shows on the card");
        Check(WidgetForm.Widened(0, 150, 1.5f) == 100 && WidgetForm.Widened(50, -400, 1) == 0 && WidgetForm.Widened(450, 300, 1) == 500,
            "the right edge widens within 0-500 px, in the card's own scale");
        var card = new Size(316, 200);
        Check(WidgetForm.Resized(1, card, 158, 100) == 1.5 && WidgetForm.Resized(1, card, -158, -100) == 0.7
            && WidgetForm.Resized(2, card, 5000, 5000) == 2.5 && WidgetForm.Resized(1.2, card, 0, 0) == 1.2, "the corner grip scales within 70%-250%");
        Check(WidgetForm.Crossed(79, 81) && WidgetForm.Crossed(70, 96) && !WidgetForm.Crossed(81, 90) && !WidgetForm.Crossed(96, 99), "warns once per threshold");
        Check(Art.Card != null && Art.Panel != null && Art.Button != null && Art.Serif.Name == "Cinzel",
            "the Warcraft frames and font ship in art\\");
        Check(Art.Covers("BIG NEW TUNNEL LOGIC · café…") && !Art.Covers("Привет"), "Cinzel only for text it can spell");
        Theme.Warcraft = true;
        Check(Theme.BarFill(10) == Theme.Level(10) && Theme.BarFill(70) == Theme.Level(70) && Theme.BarFill(90) == Theme.Level(90),
            "the Warcraft bar fills in the level's color");
        Check(Chats.ExeOf("\"C:\\Users\\a b\\Fantasy Terminal\\fantasy-terminal.exe\" \"%1\"") == @"C:\Users\a b\Fantasy Terminal\fantasy-terminal.exe"
            && Chats.ExeOf(@"C:\x\app.exe %1") == @"C:\x\app.exe" && Chats.ExeOf(null) == null, "finds Fantasy Terminal's exe in its registered link");
        Check(Chats.Link("35be1a30") == "wow-claude-terminal://chat/35be1a30", "the link Fantasy Terminal opens a chat by");
        var picked = new Dictionary<string, string> { [@"d:\games\mygame"] = "#f48cba" }; // pink, picked in the WoW look
        Check(WidgetForm.ProjectColor(@"D:\Games\MyGame", true, picked) == ColorTranslator.FromHtml("#f48cba")
            && WidgetForm.ProjectColor(@"D:\Games\MyGame", false, picked) == ColorTranslator.FromHtml("#ff3e8a"), "a color picked in the terminal, in either look");
        var bar = new RectangleF(10, 10, 200, 16);
        Check(bar.Contains(Art.BarWell(bar)) && Art.BarWell(bar).Width > 150, "the bar's well sits inside its box, between the caps");
        Check(Chats.IsAttach("\"C:\\u\\.local\\bin\\claude.exe\" attach 35be1a30", "35be1a30") && Chats.IsAttach("claude attach 35be1a30 --x", "35be1a30")
            && !Chats.IsAttach("claude attach 35be1a301", "35be1a30") && !Chats.IsAttach("claude --bg attach-it 35be1a30", "35be1a30"),
            "finds the window attached to exactly this chat");
        Check(Native.CommandLine(Environment.ProcessId)?.Contains("--selftest") == true, "reads a process's command line");
        Check(WidgetForm.ProjectColor(@"D:\Games\MyGame", true) == WidgetForm.ProjectColor(@"d:\games\mygame", true)
            && Chats.ProjectName(@"D:\Games\MyGame\") == "MyGame" && Chats.ProjectName(@"C:\Users\someone") == "Home",
            "a project keeps its colour whatever the case, and has a short name");
        Check(Chats.AttachId("\"C:\\u\\claude.exe\" attach 35be1a30") == "35be1a30" && Chats.AttachId("claude agents --json --all") == null,
            "knows which chat a window is attached to, so one that finishes while you watch it gets no question mark");
        Check(File.Exists(Path.Combine(AppContext.BaseDirectory, "sounds", "explode.wav")), "our own splat ships in sounds\\");
        var (su, sc, sid, sline) = StatusLine.Parse("""{"session_id":"abc-1","model":{"display_name":"Opus 5.5"},"context_window":{"used_percentage":41.5},"rate_limits":{"five_hour":{"used_percentage":15,"resets_at":1},"seven_day":{"used_percentage":35.4,"resets_at":2}}}""");
        Check(sline == "Opus 5.5 · ctx 42% · 5h 15% · 7d 35%" && su?["rate_limits"] != null && sc?["used_percentage"]?.GetValue<double>() == 41.5 && sid == "abc-1",
            "the built-in status line does statusline.js's job");
        Check(StatusLine.Parse("""{"session_id":"..\x","context_window":{"used_percentage":5}}""").Context == null && StatusLine.Parse("junk").Line == "",
            "the status line ignores unsafe session ids and junk");
        var (merged, replaced) = Installer.WithStatusLine("""{"model":"opus", "statusLine":{"type":"command","command":"node x.js"},}""", "\"C:/w/a.exe\" --statusline");
        var mergedRoot = JsonNode.Parse(merged)!;
        Check(replaced == "node x.js" && mergedRoot["model"]!.ToString() == "opus" && mergedRoot["statusLine"]!["command"]!.ToString() == "\"C:/w/a.exe\" --statusline",
            "the installer keeps every other setting and says what it replaces");
        Check(Installer.WithStatusLine(null, "x").Replaced == null && Installer.WithStatusLine("""{"statusLine":{"command":"x"}}""", "x").Replaced == null,
            "a fresh or already-hooked setup replaces nothing");
        var payload = typeof(Installer).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("payload/")).ToList();
        Check(payload.Count == 9 && payload.Any(n => n.EndsWith("card.png")) && payload.Any(n => n.EndsWith("explode.wav"))
            && !payload.Any(n => n.Contains("Peon") || n.Contains("Grunt") || n.EndsWith(".cur")),
            "the setup carries the art and our own sounds, and no Blizzard audio");
        Check(Sound.PackCoversLines, "every orc line can be fetched (and hash-checked), and nothing unused is");
        Dictionary<string, string> seen = [];
        Chats.Chat C(string id, string state) => new(id, id, state, "");
        Check(WidgetForm.VoiceForChanges([C("a", "working"), C("b", "working")], seen) == null, "first sight is quiet");
        Check(WidgetForm.VoiceForChanges([C("a", "done"), C("b", "working")], seen) == null, "a finished chat is quiet");
        Check(WidgetForm.VoiceForChanges([C("a", "failed"), C("b", "blocked")], seen) == Sound.Voice.NeedsInput, "needing you beats failing");
        Check(WidgetForm.VoiceForChanges([C("a", "failed"), C("b", "blocked")], seen) == null, "no change, no line");
        Check(parsed[0].SessionId == "" && Chats.ReadContext(parsed[0] with { SessionId = @"..\..\x" }) == null, "context file name must be a plain id");
        Check(Chats.Tooltip(parsed[0] with { Context = 85 }).Contains("context 85% (nearly full") && Chats.Tooltip(parsed[1]).Contains("no data yet"), "chat popup text");

        {
            var key = Color.FromArgb(255, 0, 255);
            using var shape = new Bitmap(40, 30, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(shape)) { g.Clear(key); g.FillRectangle(Brushes.Gray, 10, 10, 20, 10); }
            var (shade, m) = CardShadow.Of(shape, key.ToArgb(), 1);
            int A(int x, int y) => shade.GetPixel(x + m, y + m).A;
            Check(A(20, 15) == 0 && A(20, 21) > A(20, 8) && A(20, 8) > 0 && A(-m, -m) == 0, "the card's shadow: none under it, darker below than above, none far off");
            shade.Dispose();
        }

        var report = failures.Count == 0 ? "selftest ok\n" : $"selftest FAILED: {string.Join(", ", failures)}\n";
        using var stdout = Console.OpenStandardOutput(); // WinExe has no console; this still works when piped
        stdout.Write(Encoding.UTF8.GetBytes(report));
        return failures.Count == 0 ? 0 : 1;
    }
}
