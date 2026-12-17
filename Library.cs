using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnderTheSkin;

internal enum WallpaperKind { Image, Video, Web, Url }

internal enum FitMode { Cover, Contain, Stretch, Center }

internal sealed class WallpaperItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public WallpaperKind Kind { get; set; }
    /// <summary>Path relative to the item's library folder, or the address for <see cref="WallpaperKind.Url"/>.</summary>
    public string Entry { get; set; } = "";
    public FitMode Fit { get; set; } = FitMode.Cover;
    public DateTime AddedUtc { get; set; }
    /// <summary>Original file in the auto-import folder; the item is removed when that file is deleted.</summary>
    public string? SourcePath { get; set; }
    /// <summary>
    /// Transparent PNG of the subject in the item's folder. For a picture it is drawn in front of the clock; for a video
    /// it only hides the clock where the subject is, so the subject itself keeps moving. A video's cut-out has the frame
    /// it was cut from beside it (same name, .jpg), for the previews.
    /// Null: never made. Empty: tried, but there is no clear subject.
    /// </summary>
    public string? CutOut { get; set; }

    /// <summary>Who made the cut-out: "quick", "refined" or "own". Null when it isn't known.</summary>
    public string? CutOutBy { get; set; }

    [JsonIgnore]
    public bool HasCutOut => !string.IsNullOrEmpty(CutOut);

    /// <summary>Still pictures and videos can have a cut-out; animated GIFs, web wallpapers and websites can't.</summary>
    [JsonIgnore]
    public bool CanCutOut =>
        Kind == WallpaperKind.Video || (Kind == WallpaperKind.Image && !Path.GetExtension(Entry).Equals(".gif", StringComparison.OrdinalIgnoreCase));

    /// <summary>Decides the page it's on and which clock it gets. A video with a cut-out is a Depth wallpaper that still plays.</summary>
    [JsonIgnore]
    public WallpaperType Type =>
        CanCutOut && HasCutOut ? WallpaperType.Depth
        : Kind == WallpaperKind.Image && CanCutOut ? WallpaperType.Wallpapers : WallpaperType.Live;
}

internal sealed class Slideshow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> ItemIds { get; set; } = [];
    public int IntervalMinutes { get; set; } = 15;
    public bool Shuffle { get; set; }
    /// <summary>Also cycle through everything imported from the auto-import folder, including future files.</summary>
    public bool IncludeWatchFolder { get; set; }
    public string? CurrentItemId { get; set; }
    public DateTime LastAdvancedUtc { get; set; }
}

internal sealed class AppSettings
{
    public List<WallpaperItem> Items { get; set; } = [];
    public List<Slideshow> Slideshows { get; set; } = [];
    /// <summary>Folder whose images and videos are imported automatically; null means Desktop\wallpapers.</summary>
    public string? WatchFolder { get; set; }
    /// <summary>
    /// What every display without an override shows: an item id, or <see cref="Library.SlideshowPrefix"/> + slideshow id.
    /// </summary>
    public string? AllDisplays { get; set; }
    /// <summary>Display device name → assignment (as above). An empty value means "show the normal wallpaper here".</summary>
    public Dictionary<string, string> PerDisplay { get; set; } = [];
    public bool Muted { get; set; } = true;
    public int Volume { get; set; } = 40;
    public bool PauseWhenCovered { get; set; } = true;
    public bool PauseOnBattery { get; set; } = true;
    public bool Paused { get; set; }
    public ClockSettings Clock { get; set; } = new();
    /// <summary>Which cut-out method the one-click buttons use; null picks Refined once its model is downloaded.</summary>
    public bool? PreferQuickCut { get; set; }
    /// <summary>Where the app window was when it was last closed.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>Drops whatever a damaged, hand-edited or newer settings file holds that this build can't use, so the rest keeps working.</summary>
    public void Repair()
    {
        Items ??= [];
        var unusable = Items.RemoveAll(i => i is null || string.IsNullOrEmpty(i.Id) || i.Entry is null || !Enum.IsDefined(i.Kind));
        if (unusable > 0)
            Log.Write($"Settings: left out {unusable} wallpaper(s) of a kind this version doesn't know.");
        foreach (var item in Items)
        {
            item.Name ??= "";
            if (!Enum.IsDefined(item.Fit))
                item.Fit = FitMode.Cover;
        }
        Slideshows ??= [];
        Slideshows.RemoveAll(s => s is null || string.IsNullOrEmpty(s.Id));
        foreach (var show in Slideshows)
        {
            show.Name ??= "";
            show.ItemIds ??= [];
        }
        PerDisplay ??= [];
        Clock ??= new();
        Clock.Repair();
    }
}

/// <summary>
/// Reads and writes enums by name, like <see cref="JsonStringEnumConverter"/>, except that a name this build doesn't
/// know (a clock face from a newer version, say) becomes a value outside the enum instead of an error that would
/// throw away the whole settings file. <see cref="AppSettings.Repair"/> then replaces those with defaults.
/// </summary>
internal sealed class LenientEnums : JsonConverterFactory
{
    public override bool CanConvert(Type type) => type.IsEnum;

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(type))!;

    private sealed class Converter<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly T Unknown = (T)Enum.ToObject(typeof(T), -1);

        public override bool HandleNull => true;

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return Parse(reader.GetString());
                case JsonTokenType.Number:
                    return reader.TryGetInt32(out var number) ? (T)Enum.ToObject(typeof(T), number) : Unknown;
                default:
                    reader.Skip();
                    return Unknown;
            }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());

        // Dictionaries keyed by an enum, such as each face's placement.
        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => Parse(reader.GetString());

        public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WritePropertyName(value.ToString());

        private static T Parse(string? name) => Enum.TryParse<T>(name, ignoreCase: true, out var value) ? value : Unknown;
    }
}

internal sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

internal sealed class Library
{
    public const string VirtualHost = "undertheskin.local";

    public static readonly string DataRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "underTheSkin");
    public static readonly string LibraryRoot = Path.Combine(DataRoot, "library");
    public static readonly string WebViewData = Path.Combine(DataRoot, "webview");
    private static readonly string SettingsPath = Path.Combine(DataRoot, "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new LenientEnums() },
    };

    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".avif", ".svg", ".ico" };
    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".webm", ".mov", ".ogv" };
    private static readonly HashSet<string> WebExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm" };

    public const string FileDialogFilter =
        "Wallpapers|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp;*.avif;*.svg;*.mp4;*.m4v;*.webm;*.mov;*.ogv;*.html;*.htm" +
        "|Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp;*.avif;*.svg|Videos|*.mp4;*.m4v;*.webm;*.mov;*.ogv|Web pages|*.html;*.htm|All files|*.*";

    public AppSettings Settings { get; private set; } = new();

    /// <summary>
    /// Set when the settings file couldn't be read and the app started empty: the copy of it that was kept. Until the
    /// user has been told (<see cref="SettingsLossTold"/>), nothing is imported on top of the empty library.
    /// </summary>
    public string? KeptSettings { get; private set; }

    public bool SettingsLossTold { get; set; }

    public static Library Load() => Load(SettingsPath);

    /// <param name="path">The settings file; only tests pass another one.</param>
    internal static Library Load(string path)
    {
        Directory.CreateDirectory(LibraryRoot);
        var library = new Library();
        try
        {
            if (File.Exists(path))
                library.Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Write($"Settings unreadable, starting fresh: {ex.Message}");
            library.Settings = new();
            library.KeptSettings = KeepUnreadable(path);
        }
        library.Settings.Repair();
        // Drop entries whose files were deleted by hand.
        library.Settings.Items.RemoveAll(i => i.Kind != WallpaperKind.Url && !File.Exists(Path.Combine(LibraryRoot, i.Id, i.Entry)));
        library.TidyCutOuts();
        try
        {
            Directory.CreateDirectory(library.WatchFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Auto-import folder unavailable: {ex.Message}");
        }
        return library;
    }

    /// <summary>
    /// Copies a settings file that can't be read to a name of its own, because the next save replaces the original.
    /// Each one gets a new name, so an earlier kept copy is never overwritten.
    /// </summary>
    /// <returns>The copy, or the file itself when it couldn't be copied.</returns>
    private static string KeepUnreadable(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        var stem = $"{Path.GetFileNameWithoutExtension(path)}.unreadable-{DateTime.Now:yyyy-MM-dd-HHmmss}";
        try
        {
            for (var n = 1; ; n++)
            {
                var kept = Path.Combine(folder, $"{stem}{(n > 1 ? $"-{n}" : "")}.json");
                if (File.Exists(kept))
                    continue;
                File.Copy(path, kept);
                Log.Write($"The unreadable settings were kept as {kept}.");
                return kept;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"The unreadable settings couldn't be copied: {ex.Message}");
            return path;
        }
    }

    public void Save()
    {
        // The only copy of settings that couldn't be read is the file itself: leave it for the user to rescue.
        if (KeptSettings == SettingsPath)
            return;
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Settings, Json));
        File.Move(temp, SettingsPath, overwrite: true);
    }

    public WallpaperItem? Find(string? id) =>
        string.IsNullOrEmpty(id) ? null : Settings.Items.FirstOrDefault(i => i.Id == id);

    public WallpaperItem? ResolveFor(string deviceName) =>
        ResolveAssignment(Settings.PerDisplay.TryGetValue(deviceName, out var id) ? id : Settings.AllDisplays);

    private WallpaperItem? ResolveAssignment(string? id) =>
        id is not null && id.StartsWith(SlideshowPrefix, StringComparison.Ordinal)
            ? CurrentItem(FindSlideshow(id[SlideshowPrefix.Length..]))
            : Find(id);

    /// <summary>The slideshow a display is showing, if it's showing one.</summary>
    public Slideshow? SlideshowFor(string deviceName) =>
        (Settings.PerDisplay.TryGetValue(deviceName, out var id) ? id : Settings.AllDisplays) is { } assigned &&
        assigned.StartsWith(SlideshowPrefix, StringComparison.Ordinal) ? FindSlideshow(assigned[SlideshowPrefix.Length..]) : null;

    public static bool CanImport(string path) =>
        Directory.Exists(path) || KindForFile(path) is not null;

    // ---- auto-import folder ----------------------------------------------------------------------------------

    public static string DefaultWatchFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "wallpapers");

    public string WatchFolder => string.IsNullOrWhiteSpace(Settings.WatchFolder) ? DefaultWatchFolder : Settings.WatchFolder;

    public static bool IsWatchable(string path) => KindForFile(path) is WallpaperKind.Image or WallpaperKind.Video;

    // ---- slideshows ------------------------------------------------------------------------------------------

    public const string SlideshowPrefix = "slideshow:";

    public Slideshow? FindSlideshow(string? id) => Settings.Slideshows.FirstOrDefault(s => s.Id == id);

    public List<WallpaperItem> Members(Slideshow show)
    {
        var members = show.ItemIds.Select(Find).OfType<WallpaperItem>().ToList();
        if (show.IncludeWatchFolder)
        {
            members.AddRange(Settings.Items
                .Where(i => i.SourcePath is not null && !members.Contains(i))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase));
        }
        return members;
    }

    public WallpaperItem? CurrentItem(Slideshow? show)
    {
        if (show is null)
            return null;
        var members = Members(show);
        var current = members.FirstOrDefault(i => i.Id == show.CurrentItemId) ?? members.FirstOrDefault();
        show.CurrentItemId = current?.Id;
        return current;
    }

    /// <summary>Moves to the next wallpaper; returns false when there's nothing to change to.</summary>
    public bool Advance(Slideshow show)
    {
        show.LastAdvancedUtc = DateTime.UtcNow;
        var members = Members(show);
        if (members.Count < 2)
            return false;

        var index = members.FindIndex(i => i.Id == show.CurrentItemId);
        int next;
        if (show.Shuffle)
        {
            do next = Random.Shared.Next(members.Count);
            while (next == index);
        }
        else
        {
            next = (index + 1) % members.Count;
        }
        show.CurrentItemId = members[next].Id;
        return true;
    }

    public IEnumerable<Slideshow> ActiveSlideshows() =>
        Settings.PerDisplay.Values.Append(Settings.AllDisplays)
            .Where(id => id is not null && id.StartsWith(SlideshowPrefix, StringComparison.Ordinal))
            .Select(id => FindSlideshow(id![SlideshowPrefix.Length..]))
            .OfType<Slideshow>()
            .Distinct();

    public void RemoveSlideshow(Slideshow show)
    {
        Settings.Slideshows.Remove(show);
        ClearAssignments(SlideshowPrefix + show.Id);
    }

    private void ClearAssignments(string assignment)
    {
        if (Settings.AllDisplays == assignment)
            Settings.AllDisplays = null;
        foreach (var display in Settings.PerDisplay.Where(p => p.Value == assignment).Select(p => p.Key).ToList())
            Settings.PerDisplay.Remove(display);
    }

    private static WallpaperKind? KindForFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (ImageExtensions.Contains(ext)) return WallpaperKind.Image;
        if (VideoExtensions.Contains(ext)) return WallpaperKind.Video;
        if (WebExtensions.Contains(ext)) return WallpaperKind.Web;
        return null;
    }

    /// <summary>Copies a file or web-wallpaper folder into the library. Safe to run off the UI thread.</summary>
    public static WallpaperItem Import(string path)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var target = Path.Combine(LibraryRoot, id);

        try
        {
            if (Directory.Exists(path))
                return ImportFolder(path, id, target);

            var kind = KindForFile(path) ?? throw new NotSupportedException("It isn't a picture, video or web page that can be used here.");
            Directory.CreateDirectory(target);
            var fileName = Path.GetFileName(path);
            File.Copy(path, Path.Combine(target, fileName));
            return new WallpaperItem
            {
                Id = id,
                Name = Path.GetFileNameWithoutExtension(path),
                Kind = kind,
                Entry = fileName,
                AddedUtc = DateTime.UtcNow,
            };
        }
        catch
        {
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            throw;
        }
    }

    private static WallpaperItem ImportFolder(string source, string id, string target)
    {
        var entry = new[] { "index.html", "index.htm" }.Select(n => Path.Combine(source, n)).FirstOrDefault(File.Exists)
                    ?? Directory.EnumerateFiles(source, "*.htm*").FirstOrDefault()
                    ?? throw new NotSupportedException("That folder has no index.html (or other .html file) at its top level.");

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        return new WallpaperItem
        {
            Id = id,
            Name = new DirectoryInfo(source).Name,
            Kind = WallpaperKind.Web,
            Entry = Path.GetRelativePath(source, entry).Replace('\\', '/'),
            AddedUtc = DateTime.UtcNow,
        };
    }

    public static WallpaperItem FromUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new NotSupportedException("Enter a full http:// or https:// address.");

        return new WallpaperItem
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = uri.Host,
            Kind = WallpaperKind.Url,
            Entry = uri.AbsoluteUri,
            AddedUtc = DateTime.UtcNow,
        };
    }

    public void Remove(WallpaperItem item)
    {
        _replaced.Remove(item.Id);
        Settings.Items.Remove(item);
        ClearAssignments(item.Id);
        foreach (var show in Settings.Slideshows)
            show.ItemIds.Remove(item.Id);

        var folder = Path.Combine(LibraryRoot, item.Id);
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (IOException ex)
        {
            // Usually a video still held open by the player; it's orphaned but harmless.
            Log.Write($"Could not delete {folder}: {ex.Message}");
        }
    }

    // ---- Windows' own wallpaper ------------------------------------------------------------------------------

    public const string SystemItemId = "_system";

    /// <summary>
    /// Windows' current wallpaper as a pseudo item, so the clock can be drawn over it when nothing else is applied.
    /// The setting is only read, never changed; the file is copied because the virtual host serves the library only.
    /// </summary>
    public static WallpaperItem SystemWallpaper()
    {
        var folder = Path.Combine(LibraryRoot, SystemItemId);
        var item = new WallpaperItem { Id = SystemItemId, Name = "your Windows wallpaper", Kind = WallpaperKind.Image };
        try
        {
            Directory.CreateDirectory(folder);
            if (SystemWallpaperFile() is { } source)
            {
                var info = new FileInfo(source);
                var ext = ImageExtensions.Contains(info.Extension) ? info.Extension : ".jpg"; // TranscodedWallpaper has none
                // Named by version so a changed wallpaper gets a new URL and the window reloads it.
                item.Entry = $"wallpaper-{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}{ext}";
                item.Fit = SystemWallpaperFit();
                WriteIfMissing(folder, item.Entry, path => File.Copy(source, path));
                return item;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Can't read the Windows wallpaper: {ex.Message}");
        }

        // A solid-colour desktop (or an unreadable picture): draw the desktop colour instead.
        var rgb = Native.GetSysColor(Native.COLOR_DESKTOP);
        var hex = $"{rgb & 0xFF:X2}{(rgb >> 8) & 0xFF:X2}{(rgb >> 16) & 0xFF:X2}";
        item.Entry = $"solid-{hex}.svg";
        item.Fit = FitMode.Stretch;
        try
        {
            WriteIfMissing(folder, item.Entry, path => File.WriteAllText(path,
                $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16\" height=\"16\"><rect width=\"16\" height=\"16\" fill=\"#{hex}\"/></svg>"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Can't write the desktop colour: {ex.Message}");
        }
        return item;
    }

    private static string? SystemWallpaperFile()
    {
        var buffer = new System.Text.StringBuilder(1024);
        if (!Native.SystemParametersInfo(Native.SPI_GETDESKWALLPAPER, (uint)buffer.Capacity, buffer, 0))
            return null;
        var path = buffer.ToString();
        if (path.Length == 0)
            return null; // solid colour
        if (File.Exists(path))
            return path;

        // The original may be gone or unreadable (e.g. a policy path); Explorer keeps the rendered copy here.
        var transcoded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        return File.Exists(transcoded) ? transcoded : null;
    }

    private static FitMode SystemWallpaperFit()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
        var tiled = key?.GetValue("TileWallpaper") as string == "1";
        return (key?.GetValue("WallpaperStyle") as string) switch
        {
            "2" => FitMode.Stretch,
            "6" => FitMode.Contain,
            "0" when !tiled => FitMode.Center,
            _ => FitMode.Cover, // Fill, Span, and tiling (approximated)
        };
    }

    private static void WriteIfMissing(string folder, string name, Action<string> write)
    {
        var path = Path.Combine(folder, name);
        if (File.Exists(path))
            return;
        foreach (var old in Directory.EnumerateFiles(folder))
        {
            try
            {
                File.Delete(old);
            }
            catch (IOException)
            {
                // Still held by a window that's about to switch to the new file.
            }
        }
        write(path);
    }

    public static string FilePath(WallpaperItem item) => Path.Combine(LibraryRoot, item.Id, item.Entry);

    // The cut-out each picture had before its latest change, so it can be put back while the app runs.
    private readonly Dictionary<string, (string? CutOut, string? By)> _replaced = [];

    public bool CanRestoreCutOut(WallpaperItem item) => _replaced.TryGetValue(item.Id, out var old) && !string.IsNullOrEmpty(old.CutOut);

    /// <summary>The frame a video's cut-out was made from, which the previews show under it.</summary>
    public static string StillFor(string cutOut) => Path.ChangeExtension(cutOut, ".jpg");

    /// <summary>Installs a cut-out (or with null removes it). Each one gets a new name, so windows reload it.</summary>
    /// <param name="still">For a video: the frame the cut-out was made from.</param>
    public void SetCutOut(WallpaperItem item, string? png, string? by, string? still = null)
    {
        string? name = null;
        if (png is not null)
        {
            name = $"cutout-{DateTime.UtcNow.Ticks:x}.png";
            if (still is not null)
                File.Copy(still, Path.Combine(LibraryRoot, item.Id, StillFor(name)));
            File.Copy(png, Path.Combine(LibraryRoot, item.Id, name));
        }
        // With nothing to replace (depth was just removed), the one kept from before stays available.
        if (item.HasCutOut)
        {
            if (_replaced.TryGetValue(item.Id, out var older))
                DeleteCutOut(item, older.CutOut);
            _replaced[item.Id] = (item.CutOut, item.CutOutBy);
        }
        (item.CutOut, item.CutOutBy) = (name, name is null ? null : by);
    }

    public string? ReplacedCutOut(WallpaperItem item) => _replaced.GetValueOrDefault(item.Id).CutOut;

    /// <summary>Puts back the cut-out with this name, if it's still the one kept; the current one is kept in its place.</summary>
    public bool RestoreCutOut(WallpaperItem item, string? name)
    {
        if (string.IsNullOrEmpty(name) || !_replaced.TryGetValue(item.Id, out var old) || old.CutOut != name)
            return false;
        if (item.HasCutOut)
            _replaced[item.Id] = (item.CutOut, item.CutOutBy);
        else
            _replaced.Remove(item.Id);
        (item.CutOut, item.CutOutBy) = old;
        return true;
    }

    private static void DeleteCutOut(WallpaperItem item, string? name)
    {
        if (string.IsNullOrEmpty(name) || name == item.CutOut)
            return;
        try
        {
            File.Delete(Path.Combine(LibraryRoot, item.Id, name));
            File.Delete(Path.Combine(LibraryRoot, item.Id, StillFor(name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not delete {name}: {ex.Message}");
        }
    }

    /// <summary>At start-up: forgets cut-outs whose file is gone, and deletes replaced ones kept for putting back.</summary>
    private void TidyCutOuts()
    {
        foreach (var item in Settings.Items.Where(i => i.CanCutOut))
        {
            var folder = Path.Combine(LibraryRoot, item.Id);
            if (item.HasCutOut && !File.Exists(Path.Combine(folder, item.CutOut!)))
                (item.CutOut, item.CutOutBy) = (null, null);
            foreach (var file in Directory.EnumerateFiles(folder, "cutout-*.png").Select(Path.GetFileName).ToList())
            {
                if (file != item.Entry) // a wallpaper can be called that too
                    DeleteCutOut(item, file);
            }
        }
    }

    /// <summary>The address a wallpaper window should load for this item.</summary>
    /// <param name="depth">Also load the subject's cut-out, if there is one, so the clock goes behind the subject.</param>
    public static string UrlFor(WallpaperItem item, bool depth)
    {
        var escapedEntry = string.Join('/', item.Entry.Split('/').Select(Uri.EscapeDataString));
        return item.Kind switch
        {
            WallpaperKind.Url => item.Entry,
            WallpaperKind.Web => $"https://{VirtualHost}/{Uri.EscapeDataString(item.Id)}/{escapedEntry}",
            _ => $"https://{VirtualHost}/player.html?kind={item.Kind.ToString().ToLowerInvariant()}" +
                 $"&fit={item.Fit.ToString().ToLowerInvariant()}&src={Uri.EscapeDataString(item.Id + "/" + item.Entry)}" +
                 (depth && item.HasCutOut ? $"&cut={Uri.EscapeDataString(item.Id + "/" + item.CutOut)}" : ""),
        };
    }

    /// <summary>
    /// Writes the built-in image/video player, and the page that reads frames out of a video, next to the library so
    /// the virtual host can serve them.
    /// </summary>
    public static void WritePlayer()
    {
        foreach (var page in new[] { "player.html", "frames.html" })
        {
            using var resource = typeof(Library).Assembly.GetManifestResourceStream(page)
                                 ?? throw new InvalidOperationException($"{page} resource missing.");
            using var file = File.Create(Path.Combine(LibraryRoot, page));
            resource.CopyTo(file);
        }
    }
}

internal static class Log
{
    private static readonly object Gate = new();
    public static string FilePath => LogPath;
    private static readonly string LogPath = Path.Combine(Library.DataRoot, "undertheskin.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Library.DataRoot);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 512_000)
                    File.Move(LogPath, LogPath + ".old", overwrite: true);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
