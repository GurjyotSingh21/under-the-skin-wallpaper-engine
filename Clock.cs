using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnderTheSkin;

internal enum ClockFace { Weekday, Script, Minimal, Stacked, Analog, Greeting,
    Tall, Glass, Split, Poster, Wide, Editorial, Kanji, Ink, Halo, Speed, Echo }

internal enum ClockPosition { Center, Top, Bottom, Left, Right, TopLeft, TopRight, BottomLeft, BottomRight, Custom }

internal enum ClockAlign { Auto, Left, Center, Right }

/// <summary>The three kinds of wallpaper the library is split into. Each remembers its own clock.</summary>
internal enum WallpaperType { Wallpapers, Live, Depth }

/// <summary>Where one face sits and how large it is.</summary>
internal sealed class ClockPlacement
{
    public ClockPosition Position { get; set; } = ClockPosition.Custom;
    /// <summary>For <see cref="ClockPosition.Custom"/>: percent across the screen, 0 = flush left, 100 = flush right.</summary>
    public double X { get; set; } = 50;
    /// <summary>For <see cref="ClockPosition.Custom"/>: percent down the screen, 0 = flush top, 100 = flush bottom.</summary>
    public double Y { get; set; } = 50;
    /// <summary>How the lines line up with each other; Auto follows the position (left for the left corners, etc.).</summary>
    public ClockAlign Align { get; set; } = ClockAlign.Auto;
    /// <summary>Extra space between characters, in hundredths of the text size; negative tightens.</summary>
    public int Spacing { get; set; }
    /// <summary>Percent of the face's natural size.</summary>
    public int Size { get; set; } = 100;
}

/// <summary>The clock one type of wallpaper gets. Every face keeps its own placement, so switching back restores it.</summary>
internal sealed class ClockLook
{
    public ClockFace Face { get; set; } = ClockFace.Minimal;
    /// <summary>#RRGGBB.</summary>
    public string Color { get; set; } = "#FFFFFF";
    public Dictionary<ClockFace, ClockPlacement> Placements { get; set; } = [];

    public ClockPlacement Placement => Placements.GetValueOrDefault(Face) ?? Clock.Suggested(Face);
}

internal sealed class ClockSettings
{
    // The same on every wallpaper.
    public bool Enabled { get; set; }
    public bool TwentyFourHour { get; set; } = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H');
    public bool ShowSeconds { get; set; }
    public bool MainDisplayOnly { get; set; }
    /// <summary>Let a depth wallpaper's subject stand in front of the clock.</summary>
    public bool Depth { get; set; } = true;

    /// <summary>Null in settings written before each type had its own clock; <see cref="LookFor"/> fills it in.</summary>
    public Dictionary<WallpaperType, ClockLook>? Looks { get; set; }

    // The single clock of earlier versions, only read to carry it over.
    public ClockFace Face { get; set; } = ClockFace.Weekday;
    public ClockPosition Position { get; set; } = ClockPosition.Center;
    public double X { get; set; } = 50;
    public double Y { get; set; } = 50;
    public ClockAlign Align { get; set; } = ClockAlign.Auto;
    public int Spacing { get; set; }
    public int Size { get; set; } = 100;
    public string Color { get; set; } = "#FFFFFF";

    // Switched off doesn't mean never set up.
    private bool WasUsed => Enabled || Face != ClockFace.Weekday || Position != ClockPosition.Center || Align != ClockAlign.Auto ||
                            Spacing != 0 || Size != 100 || !Color.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase);

    /// <summary>Drops whatever a damaged or hand-edited settings file can't mean, so the rest keeps working.</summary>
    public void Repair()
    {
        if (!Enum.IsDefined(Face)) Face = ClockFace.Weekday;
        if (!Enum.IsDefined(Position)) Position = ClockPosition.Center;
        if (!Enum.IsDefined(Align)) Align = ClockAlign.Auto;
        if (Color is null || !Clock.IsColor(Color)) Color = "#FFFFFF";
        foreach (var (type, look) in Looks?.ToList() ?? [])
        {
            if (look is null || !Enum.IsDefined(type))
            {
                Looks!.Remove(type);
                continue;
            }
            if (!Enum.IsDefined(look.Face)) look.Face = ClockFace.Minimal;
            if (look.Color is null || !Clock.IsColor(look.Color)) look.Color = "#FFFFFF";
            look.Placements ??= [];
            foreach (var (face, place) in look.Placements.ToList())
            {
                if (place is null || !Enum.IsDefined(face))
                {
                    look.Placements.Remove(face);
                    continue;
                }
                if (!Enum.IsDefined(place.Position)) place.Position = ClockPosition.Custom;
                if (!Enum.IsDefined(place.Align)) place.Align = ClockAlign.Auto;
            }
        }
    }

    public ClockLook LookFor(WallpaperType type)
    {
        Looks ??= [];
        if (Looks.TryGetValue(type, out var look))
            return look;
        // An existing clock stays exactly as it was on all three types; a first-time user gets one that suits each.
        return Looks[type] = WasUsed
            ? new ClockLook
            {
                Face = Face,
                Color = Color,
                Placements = { [Face] = new() { Position = Position, X = X, Y = Y, Align = Align, Spacing = Spacing, Size = Size } },
            }
            : new ClockLook { Face = type == WallpaperType.Depth ? ClockFace.Poster : ClockFace.Minimal };
    }
}

/// <summary>
/// The desktop clock is drawn by <c>Assets/clock.js</c>, which is injected into every page a wallpaper window loads,
/// so it sits on top of images, videos, web wallpapers and websites alike.
/// </summary>
internal static partial class Clock
{
    public const int MinSize = 50, MaxSize = 160;
    public const int MinSpacing = -20, MaxSpacing = 100;

    public static readonly (ClockFace Face, string Name, string Description)[] Faces =
    [
        (ClockFace.Weekday, "Weekday", "The day's name in wide spaced capitals, with the date and time underneath."),
        (ClockFace.Script, "Script", "Large thin numerals with the day written across them in handwriting."),
        (ClockFace.Minimal, "Minimal", "A date line over a big, clean time, like a phone lock screen."),
        (ClockFace.Stacked, "Stacked", "Bold hours over outlined minutes, with the day and date alongside."),
        (ClockFace.Analog, "Analog", "A slim watch face with the day and date below."),
        (ClockFace.Greeting, "Greeting", "A narrow column between two thin lines: greeting, a bold three-letter day, date and time. Looks best on the Left."),
        (ClockFace.Tall, "Tall", "Stretched numerals that fill the height, day and date above."),
        (ClockFace.Glass, "Glass", "Rounded, see-through numerals with a lit edge."),
        (ClockFace.Split, "Split", "Hours on one side and minutes on the other, with the subject in the middle."),
        (ClockFace.Poster, "Poster", "The weekday across the whole screen, time beneath."),
        (ClockFace.Wide, "Wide", "Heavy, extra-wide numerals."),
        (ClockFace.Editorial, "Editorial", "Slanted magazine numerals with a thin date line."),
        (ClockFace.Kanji, "Kanji", "The day's Japanese character at poster size."),
        (ClockFace.Ink, "Ink sun", "Brushed weekday and time on a red sun."),
        (ClockFace.Halo, "Halo", "An oversized watch dial that rings the subject."),
        (ClockFace.Speed, "Speed", "Slanted motorsport numerals with a red and white bar."),
        (ClockFace.Echo, "Echo", "The time three times over, only the middle one solid."),
    ];

    // How far down the oversized faces look best with a subject in front of them.
    private static readonly Dictionary<ClockFace, double> DepthFaces = new()
    {
        [ClockFace.Tall] = 30, [ClockFace.Glass] = 30, [ClockFace.Split] = 45, [ClockFace.Poster] = 30, [ClockFace.Wide] = 35, [ClockFace.Editorial] = 30,
        [ClockFace.Kanji] = 40, [ClockFace.Ink] = 40, [ClockFace.Halo] = 50, [ClockFace.Speed] = 35, [ClockFace.Echo] = 40,
    };

    public static bool IsDepthFace(ClockFace face) => DepthFaces.ContainsKey(face);

    /// <summary>Where a face goes until the user moves it.</summary>
    public static ClockPlacement Suggested(ClockFace face) =>
        DepthFaces.TryGetValue(face, out var down) ? new() { X = 50, Y = down } : new() { X = 8, Y = 50 };

    private static readonly (string Family, string Resource)[] Fonts =
        [("UTS Outfit", "fonts/Outfit.woff2"), ("UTS Michroma", "fonts/Michroma.woff2"), ("UTS Great Vibes", "fonts/GreatVibes.woff2"), ("UTS Turret Road", "fonts/TurretRoad.woff2"),
         ("UTS Montserrat", "fonts/Montserrat.woff2"), ("UTS Google Sans Flex", "fonts/GoogleSansFlex.woff2"), ("UTS Anton", "fonts/Anton.woff2"),
         ("UTS Bodoni Moda", "fonts/BodoniModa.woff2"),
         ("UTS Archivo", "fonts/Archivo.woff2"), ("UTS Sofia Condensed", "fonts/SofiaCondensed.woff2"), ("UTS Dela Gothic", "fonts/DelaGothic.woff2"),
         ("UTS Yuji Boku", "fonts/YujiBoku.woff2"), ("UTS Barlow Condensed", "fonts/BarlowCondensed.woff2")];

    private static string? _script;

    /// <summary>clock.js with the fonts inlined, so it works on any origin (a website wallpaper can't load our virtual host's fonts).</summary>
    public static string Script => _script ??= BuildScript();

    /// <summary>Call after the fonts change; windows created afterwards get the new script.</summary>
    public static void InvalidateScript()
    {
        _script = null;
        ScriptVersion++;
    }

    /// <summary>Goes up whenever the fonts change, so the app window reloads its clock previews.</summary>
    public static int ScriptVersion { get; private set; }

    /// <summary>The same script for the app window's previews, with the fonts as links, because many run at once there.</summary>
    public static string PreviewScript
    {
        get
        {
            var families = Fonts.Select(f => f.Family).Concat(CustomFonts.Where(f => FileFor(f) is not null).Select(f => f.Family));
            var links = families.ToDictionary(f => f, f => $"/font/{Uri.EscapeDataString(f)}?v={ScriptVersion}");
            return System.Text.Encoding.UTF8.GetString(ReadResource("clock.js")).Replace("/*FONTS*/{}", JsonSerializer.Serialize(links));
        }
    }

    public static (byte[] Data, string Extension)? FontFile(string family)
    {
        if (CustomFonts.FirstOrDefault(f => f.Family == family) is { } custom && FileFor(custom) is { } file)
            return (File.ReadAllBytes(file), Path.GetExtension(file).TrimStart('.').ToLowerInvariant());
        return Fonts.FirstOrDefault(f => f.Family == family).Resource is { } resource ? (ReadResource(resource), "woff2") : null;
    }

    private static string BuildScript()
    {
        var fonts = Fonts.ToDictionary(f => f.Family, f => DataUrl(ReadResource(f.Resource), ".woff2"));
        foreach (var custom in CustomFonts)
        {
            if (FileFor(custom) is not { } file)
                continue;
            try
            {
                fonts[custom.Family] = DataUrl(File.ReadAllBytes(file), Path.GetExtension(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"Can't read {file}: {ex.Message}");
            }
        }
        var script = System.Text.Encoding.UTF8.GetString(ReadResource("clock.js"));
        return script.Replace("/*FONTS*/{}", JsonSerializer.Serialize(fonts));
    }

    private static string DataUrl(byte[] font, string extension) =>
        $"data:font/{extension.TrimStart('.').ToLowerInvariant()};base64,{Convert.ToBase64String(font)}";

    // ---- fonts the user supplies ---------------------------------------------------------------------------------
    // Free for personal use only, so they're never bundled: the user picks the file (or installs the font in Windows,
    // which the page picks up by name).

    /// <param name="Key">File name stem in the fonts folder.</param>
    /// <param name="Family">CSS family clock.js registers the file under.</param>
    /// <param name="WindowsPatterns">File name patterns that show the font is installed in Windows.</param>
    public sealed record CustomFont(string Key, string Name, string Family, string[] WindowsPatterns,
        string DownloadPage, string PickHint, string UsedBy);

    public static readonly CustomFont Anurati = new("Anurati", "Anurati", "UTS Anurati", ["Anurati*"],
        "https://www.behance.net/gallery/33704618/ANURATI-Free-Font",
        "Pick the .otf or .ttf file from the Anurati download.", "Weekday");

    public static readonly CustomFont OsakaPulse = new("OsakaPulse", "Osaka Pulse", "UTS Osaka Pulse",
        ["*OsakaPulse*", "*Osaka Pulse*", "*Osaka-Pulse*"], "https://www.1001fonts.com/osaka-pulse-font.html",
        "Pick OsakaPulse.otf from the Osaka Pulse download.", "Greeting");

    public static readonly CustomFont[] CustomFonts = [Anurati, OsakaPulse];

    private static readonly string[] FontExtensions = [".otf", ".ttf", ".woff", ".woff2"];

    public static string FontsFolder => Path.Combine(Library.DataRoot, "fonts");

    public static string? FileFor(CustomFont font) =>
        Directory.Exists(FontsFolder)
            ? Directory.EnumerateFiles(FontsFolder, font.Key + ".*").FirstOrDefault(f => FontExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            : null;

    public static bool InstalledInWindows(CustomFont font) =>
        new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Fonts"),
        }.Any(folder => Directory.Exists(folder) && font.WindowsPatterns.Any(p => Directory.EnumerateFiles(folder, p).Any()));

    /// <summary>Copies a user-chosen font file into the fonts folder, replacing any earlier one.</summary>
    public static void Import(CustomFont font, string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!FontExtensions.Contains(extension))
            throw new NotSupportedException(font.PickHint);
        Directory.CreateDirectory(FontsFolder);
        Remove(font);
        File.Copy(path, Path.Combine(FontsFolder, font.Key + extension));
        InvalidateScript();
    }

    public static void Remove(CustomFont font)
    {
        if (Directory.Exists(FontsFolder))
            foreach (var old in Directory.EnumerateFiles(FontsFolder, font.Key + ".*"))
                File.Delete(old);
        InvalidateScript();
    }

    private static byte[] ReadResource(string name) =>
        TryReadResource(name) ?? throw new InvalidOperationException($"{name} resource missing.");

    public static byte[]? TryReadResource(string name)
    {
        using var stream = typeof(Clock).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The web message that shows a type's clock, or hides it when the settings are null.</summary>
    public static string MessageFor(ClockSettings? clock, WallpaperType type = default)
    {
        object? payload = null;
        if (clock is not null)
        {
            var look = clock.LookFor(type);
            var place = look.Placement;
            payload = new
            {
                face = look.Face.ToString().ToLowerInvariant(),
                position = place.Position.ToString().ToLowerInvariant(),
                x = Math.Clamp(place.X, 0, 100) / 100,
                y = Math.Clamp(place.Y, 0, 100) / 100,
                align = place.Align.ToString().ToLowerInvariant(),
                spacing = Math.Clamp(place.Spacing, MinSpacing, MaxSpacing) / 100.0,
                scale = Math.Clamp(place.Size, MinSize, MaxSize),
                h24 = clock.TwentyFourHour,
                seconds = clock.ShowSeconds,
                color = IsColor(look.Color) ? look.Color : "#FFFFFF",
            };
        }
        return JsonSerializer.Serialize(new { clock = payload });
    }

    /// <summary>True for the message clock.js sends when a page has loaded and wants its settings.</summary>
    public static bool IsReadyMessage(string json) => Property(json, "clockReady") is not null;

    private static JsonElement? Property(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var value)
                ? value.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsColor(string color) => HexColor().IsMatch(color);

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();
}
