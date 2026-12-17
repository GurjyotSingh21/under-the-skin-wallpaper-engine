using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace UnderTheSkin;

/// <summary>
/// The app window. The interface itself is a local page (Assets/ui) in a WebView2; this class sends it the app's state
/// as JSON, carries out the commands it posts back, and shows the native file pickers.
/// Closing the window frees the page; the wallpaper keeps running from the tray.
/// </summary>
internal sealed class ManagerForm : Form
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Color Back = Color.FromArgb(0x11, 0x13, 0x15);
    private static readonly Dictionary<string, string> FontFallbacks =
        new() { ["Anurati"] = "Michroma (built in)", ["OsakaPulse"] = "Turret Road (built in)" };

    private readonly AppController _app;
    private readonly Library _library;
    private readonly Label _notice;
    private WebView2? _web;
    private bool _pageReady, _statePending;
    private readonly Dictionary<int, Action> _undo = []; // one for each message that still offers it
    private int _undoCount;

    public ManagerForm(AppController app)
    {
        _app = app;
        _library = app.Library;

        Text = "underTheSkin";
        Icon = AppIcon.Create();
        BackColor = Back;
        AutoScaleMode = AutoScaleMode.None; // OnLoad sizes the window; the page scales itself
        StartPosition = FormStartPosition.Manual;

        _notice = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.FromArgb(0x9A, 0xA3, 0xAB),
            Font = new Font("Segoe UI", 11f), Text = "Opening…",
        };
        Controls.Add(_notice);

        _app.StatusChanged += PushState;
        _app.LibraryChanged += PushState;
        _app.Trouble += OnTrouble;
        _ = StartPageAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Title bar in the same colour as the page. Older Windows versions simply ignore these.
        int dark = 1, caption = ColorTranslator.ToWin32(Back);
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        MinimumSize = LogicalToDeviceUnits(new Size(900, 600));
        if (_library.Settings.Window is { } saved)
        {
            var bounds = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
            if (Screen.AllScreens.Any(s => Rectangle.Intersect(s.WorkingArea, bounds) is { Width: > 200, Height: > 100 }))
            {
                Bounds = bounds;
                if (saved.Maximized)
                    WindowState = FormWindowState.Maximized;
                return;
            }
            // That monitor is gone, so open like the first time.
        }
        var area = Screen.FromControl(this).WorkingArea;
        var size = LogicalToDeviceUnits(new Size(1320, 840));
        size = new Size(Math.Min(size.Width, area.Width * 95 / 100), Math.Min(size.Height, area.Height * 95 / 100));
        Bounds = new Rectangle(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        PushState(); // displays or the Windows wallpaper may have changed
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_web is not null)
            _web.Visible = WindowState != FormWindowState.Minimized; // a hidden page stops drawing
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _library.Settings.Window = new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height, WindowState == FormWindowState.Maximized);
        _library.Save();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _app.StatusChanged -= PushState;
            _app.LibraryChanged -= PushState;
            _app.Trouble -= OnTrouble;
        }
        base.Dispose(disposing);
    }

    // ---- the page -------------------------------------------------------------------------------------------

    private async Task StartPageAsync()
    {
        try
        {
            var environment = await _app.WebViewEnvironment;
            if (IsDisposed)
                return;
            UiServer.Prune(_library);
            var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Back };
            Controls.Add(web);
            web.BringToFront();
            _web = web;
            await web.EnsureCoreWebView2Async(environment);
            var core = web.CoreWebView2;
            WallpaperWindow.Restrict(core);
            core.IsMuted = true; // hover previews never make sound
            core.SetVirtualHostNameToFolderMapping(Library.VirtualHost, Library.LibraryRoot, CoreWebView2HostResourceAccessKind.Allow);
            new UiServer(_library, environment).Attach(core);
            core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(UiServer.Origin + "/", StringComparison.Ordinal);
            core.WebMessageReceived += OnMessage;
            core.ProcessFailed += (_, e) => Log.Write($"Window page: {e.ProcessFailedKind}.");
            core.Navigate(UiServer.Origin + "/index.html");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _notice.Text = "Microsoft Edge WebView2 Runtime is missing.\nInstall the Evergreen runtime (no admin needed) and restart underTheSkin.";
        }
        catch (Exception ex)
        {
            Log.Write($"Window page failed: {ex}");
            if (!IsDisposed)
                _notice.Text = "The window couldn't be opened.\nClose it, then open it again from the tray icon.";
        }
    }

    private void Post(object message)
    {
        if (!IsDisposed && _pageReady)
            _web?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    /// <param name="kind">info, success, notice (nothing broke, but it didn't happen) or error.</param>
    /// <param name="show">Id of the wallpaper the message is about; the toast offers to show it.</param>
    /// <param name="undo">Offered as Undo.</param>
    /// <param name="added">The wallpaper is new, so the page goes to it if it's open.</param>
    /// <param name="key">A later message with the same key replaces this one.</param>
    /// <param name="log">Offer the log, for problems the app can't explain.</param>
    /// <param name="sticky">Stays until it is dismissed.</param>
    private void Toast(string title, string? detail = null, string kind = "info", string? show = null, Action? undo = null, bool added = false, string? key = null, bool log = false, bool sticky = false)
    {
        int? token = null;
        if (undo is not null)
        {
            _undo[(token = ++_undoCount).Value] = undo;
            _undo.Remove(_undoCount - 5); // more than can be on screen at once
        }
        // The state goes along, so the page knows about a wallpaper before it's asked to show it.
        Post(new { state = State(), toast = new { title, detail, kind, show, undo = token, added, key, log, sticky } });
    }

    private void OnTrouble(string title, string why) => Toast(title, why, "error");

    /// <summary>Says, once the page can show it, that the app started empty because its settings couldn't be read.</summary>
    private void TellSettingsLoss()
    {
        if (_library.KeptSettings is not { } kept || _library.SettingsLossTold)
            return;
        Toast("Your settings couldn't be read, so underTheSkin started empty",
            $"Nothing was deleted. The old settings were kept as {Path.GetFileName(kept)} in {Path.GetDirectoryName(kept)}, and your wallpapers are still in the library folder beside it. " +
            "A newer or older version of the app may be able to read them.", "error", key: "settings", log: true, sticky: true);
        _app.SettingsLossWasTold();
    }

    /// <summary>Several changes in one go are sent as a single update.</summary>
    private void PushState()
    {
        if (IsDisposed || !_pageReady || _statePending || !IsHandleCreated)
            return;
        _statePending = true;
        BeginInvoke(() =>
        {
            _statePending = false;
            Post(new { state = State() });
        });
    }

    private object State()
    {
        var s = _library.Settings;
        var active = _library.ActiveSlideshows().ToHashSet();
        return new
        {
            problem = _app.Problem,
            items = s.Items.OrderByDescending(i => i.AddedUtc).Select(Describe),
            shows = s.Slideshows.Select(show => new
            {
                show.Id, show.Name, show.Shuffle,
                interval = show.IntervalMinutes,
                folder = show.IncludeWatchFolder,
                picked = show.ItemIds,
                members = _library.Members(show).Select(i => i.Id),
                active = active.Contains(show),
                current = active.Contains(show) ? _library.CurrentItem(show)?.Id : null,
                nextAt = new DateTimeOffset(DateTime.SpecifyKind(show.LastAdvancedUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                         + Math.Max(1, show.IntervalMinutes) * 60_000L,
            }),
            displays = Screen.AllScreens.Select((screen, n) => new
            {
                id = screen.DeviceName,
                label = $"Display {n + 1}{(screen.Primary ? " (main)" : "")}",
                width = screen.Bounds.Width,
                height = screen.Bounds.Height,
                main = screen.Primary,
                item = _library.ResolveFor(screen.DeviceName)?.Id,
                show = _library.SlideshowFor(screen.DeviceName)?.Id,
            }),
            backdrop = Describe(_app.PreviewBackdrop()),
            clock = new
            {
                s.Clock.Enabled, h24 = s.Clock.TwentyFourHour, seconds = s.Clock.ShowSeconds, mainOnly = s.Clock.MainDisplayOnly, s.Clock.Depth,
                looks = Enum.GetValues<WallpaperType>().ToDictionary(TypeName, type =>
                {
                    var look = s.Clock.LookFor(type);
                    return new
                    {
                        face = look.Face.ToString(), look.Color,
                        placements = look.Placements.ToDictionary(p => p.Key.ToString(), p => Describe(p.Value)),
                    };
                }),
            },
            faces = Clock.Faces.Select(f => new
            {
                id = f.Face.ToString(), name = f.Name, about = f.Description, deep = Clock.IsDepthFace(f.Face), suggest = Describe(Clock.Suggested(f.Face)),
            }),
            fonts = Clock.CustomFonts.Select(font => new
            {
                font.Key, font.Name, font.UsedBy,
                file = Clock.FileFor(font) is not null,
                installed = Clock.InstalledInWindows(font),
                fallback = FontFallbacks.GetValueOrDefault(font.Key, "built in"),
            }),
            fontVersion = Clock.ScriptVersion,
            settings = new
            {
                s.Muted, s.Volume, s.Paused, coveredPause = s.PauseWhenCovered, batteryPause = s.PauseOnBattery,
                watchFolder = _library.WatchFolder,
            },
            job = _app.Job is { } job
                ? new { job.Id, job.Quick, job.Number, job.Count, started = job.Started.ToUnixTimeMilliseconds(), job.Download, job.Stage, job.Step, job.Of } : null,
            quickFirst = s.PreferQuickCut ?? !DepthCutter.ModelReady,
            model = new { ready = DepthCutter.ModelReady, megabytes = DepthCutter.ModelBytes / 1_000_000 },
        };
    }

    private static string TypeName(WallpaperType type) => type.ToString().ToLowerInvariant();

    private static object Describe(ClockPlacement p) => new { position = p.Position.ToString(), p.X, p.Y, align = p.Align.ToString(), p.Spacing, p.Size };

    private object Describe(WallpaperItem item) => new
    {
        item.Id, item.Name, item.Entry,
        kind = item.Kind.ToString().ToLowerInvariant(),
        type = TypeName(item.Type),
        fit = item.Fit.ToString(),
        added = item.AddedUtc,
        source = item.SourcePath,
        cut = item.CutOut,
        cutBy = item.CutOutBy,
        canRestore = _library.CanRestoreCutOut(item),
        result = _app.CutResults.TryGetValue(item.Id, out var result) ? new { result.Code, result.Detail } : null,
        // Hover previews play local files only; a website isn't contacted until it's applied.
        file = item.Kind == WallpaperKind.Url ? null
            : $"https://{Library.VirtualHost}/{Uri.EscapeDataString(item.Id)}/{string.Join('/', item.Entry.Split('/').Select(Uri.EscapeDataString))}",
    };

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(UiServer.Origin + "/", StringComparison.Ordinal))
            return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var message = doc.RootElement;
            if (Str(message, "cmd") is not { } command)
                return;
            if (command == "drop")
                await ImportAsync(e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).ToList());
            else
                await RunAsync(command, message);
        }
        catch (Exception ex)
        {
            Log.Write($"Window command failed: {ex}");
            Toast("That didn't work", Problems.Explain(ex), "error", log: true);
        }
        PushState();
    }

    private static string? Str(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Flag(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static double? Number(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static T? Choice<T>(JsonElement message, string name) where T : struct, Enum =>
        Enum.TryParse<T>(Str(message, name), out var value) && Enum.IsDefined(value) ? value : null;

    private async Task RunAsync(string command, JsonElement m)
    {
        var s = _library.Settings;
        var id = Str(m, "id");
        var item = _library.Find(id);
        var show = _library.FindSlideshow(id);
        switch (command)
        {
            case "ready":
                _pageReady = true;
                TellSettingsLoss();
                break;

            // Adding and organising
            case "addFiles":
                await AddFilesAsync();
                break;
            case "addFolder":
                await AddFolderAsync();
                break;
            case "addUrl":
                try
                {
                    var site = Library.FromUrl(Str(m, "url") ?? "");
                    AddItem(site);
                    Toast("Website added", kind: "success", show: site.Id, added: true);
                }
                catch (NotSupportedException ex)
                {
                    Toast("That address can't be used", ex.Message, "error");
                }
                break;
            case "remove" when item is not null:
                _app.Remove(item);
                UiServer.Prune(_library);
                _app.SettingsChanged();
                Toast($"Removed \"{item.Name}\"");
                break;
            case "rename" when item is not null && Str(m, "name")?.Trim() is { Length: > 0 } name:
                item.Name = name;
                _app.SettingsChanged();
                break;
            case "fit" when item is not null && Choice<FitMode>(m, "fit") is { } fit:
                item.Fit = fit;
                _app.SettingsChanged();
                break;
            case "reveal" when item is { Kind: not WallpaperKind.Url }:
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Path.GetFullPath(Library.FilePath(item))}\"") { UseShellExecute = true });
                break;

            // What the displays show
            case "apply" when item is not null:
                Assign(Str(m, "display"), item.Id, $"\"{item.Name}\" is on your desktop");
                break;
            case "clear":
                Assign(Str(m, "display"), null, "Your normal Windows wallpaper is back");
                break;
            case "pause":
                _app.TogglePaused();
                break;
            case "next":
                _app.AdvanceActiveSlideshows();
                break;

            // Depth
            case "cut":
                if (m.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                {
                    var pictures = ids.EnumerateArray().Select(i => _library.Find(i.GetString())).OfType<WallpaperItem>()
                        .Where(i => i.CanCutOut).ToList();
                    if (pictures.Count > 0)
                        await CutAsync(pictures, Flag(m, "quick") == true);
                }
                break;
            case "stopCut":
                _app.StopCutting();
                break;
            case "getModel":
                await CutAsync([], quick: false);
                break;
            case "ownCut" when item is { Kind: WallpaperKind.Image, CanCutOut: true }: // a video's cut-out needs the frame it came from
                PickCutOut(item);
                break;
            case "removeCut" when item is { HasCutOut: true }:
                var removed = item.CutOut;
                _library.SetCutOut(item, null, null);
                _app.CutResults.Remove(item.Id);
                _app.SettingsChanged();
                Toast("Depth removed", $"\"{item.Name}\" is a normal wallpaper again.", undo: () => RestoreCut(item, removed), key: "cut");
                break;
            case "restoreCut" when item is not null && Str(m, "cut") == item.CutOut: // a second click finds it already swapped
                RestoreCut(item, _library.ReplacedCutOut(item));
                break;
            case "undo":
                if (Number(m, "token") is { } which && _undo.Remove((int)which, out var revert))
                    revert();
                break;

            // Slideshows
            case "showNew" when Str(m, "name")?.Trim() is { Length: > 0 } title:
                var created = new Slideshow { Id = Guid.NewGuid().ToString("N")[..12], Name = title };
                s.Slideshows.Add(created);
                _app.SettingsChanged();
                Post(new { state = State(), opened = created.Id });
                break;
            case "showEdit" when show is not null:
                if (Str(m, "name")?.Trim() is { Length: > 0 } newName)
                    show.Name = newName;
                if (Number(m, "interval") is { } minutes)
                    show.IntervalMinutes = (int)Math.Clamp(minutes, 1, 10_080);
                show.Shuffle = Flag(m, "shuffle") ?? show.Shuffle;
                show.IncludeWatchFolder = Flag(m, "folder") ?? show.IncludeWatchFolder;
                _app.SettingsChanged();
                break;
            case "showMember" when show is not null && _library.Find(Str(m, "item")) is { } member:
                show.ItemIds.Remove(member.Id);
                if (Flag(m, "on") == true)
                    show.ItemIds.Add(member.Id);
                _app.SettingsChanged();
                break;
            case "showDelete" when show is not null:
                _library.RemoveSlideshow(show);
                _app.SettingsChanged();
                break;
            case "showApply" when show is not null:
                if (_library.Members(show).Count == 0)
                {
                    Toast("This slideshow is empty", "Add at least one wallpaper to it first.", "notice");
                    break;
                }
                show.LastAdvancedUtc = DateTime.UtcNow;
                Assign(Str(m, "display"), Library.SlideshowPrefix + show.Id, $"The {show.Name} slideshow is on your desktop");
                break;
            case "showNext" when show is not null:
                _app.AdvanceSlideshow(show);
                break;

            // Clock
            case "clock":
                EditClock(s.Clock, m);
                _app.SettingsChanged();
                break;
            case "fontPick" when FontFor(m) is { } font:
                PickFont(font);
                break;
            case "fontRemove" when FontFor(m) is { } font:
                ChangeFont(font, null);
                break;
            case "fontPage" when FontFor(m) is { } font:
                Process.Start(new ProcessStartInfo(font.DownloadPage) { UseShellExecute = true });
                break;

            // Settings
            case "set":
                s.Muted = Flag(m, "muted") ?? s.Muted;
                s.Volume = (int)Math.Clamp(Number(m, "volume") ?? s.Volume, 0, 100);
                s.PauseWhenCovered = Flag(m, "coveredPause") ?? s.PauseWhenCovered;
                s.PauseOnBattery = Flag(m, "batteryPause") ?? s.PauseOnBattery;
                s.PreferQuickCut = Flag(m, "quickFirst") ?? s.PreferQuickCut;
                _app.SettingsChanged();
                break;
            case "pageError":
                Log.Write($"Window page: {Str(m, "text")}");
                break;
            case "openLog":
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Log.FilePath}\"") { UseShellExecute = true });
                break;
            case "openWatch":
                Directory.CreateDirectory(_library.WatchFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_library.WatchFolder}\"") { UseShellExecute = true });
                break;
            case "changeWatch":
                ChangeWatchFolder();
                break;
            case "exit":
                BeginInvoke(_app.Exit);
                break;
        }
    }

    // ---- adding wallpapers ----------------------------------------------------------------------------------

    private async Task AddFilesAsync()
    {
        using var dialog = new OpenFileDialog { Title = "Add wallpapers", Filter = Library.FileDialogFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            await ImportAsync(dialog.FileNames);
    }

    private async Task AddFolderAsync()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Pick a folder containing index.html (HTML/CSS/JS/WebGL wallpaper)",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            await ImportAsync([dialog.SelectedPath]);
    }

    private async Task ImportAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            Toast("Nothing was added", "Those items can't be read as files. Save them to a folder first, then drop them here.", "notice");
            return;
        }
        var errors = new List<(string Name, string Why)>();
        var added = new List<WallpaperItem>();
        foreach (var path in paths)
        {
            Toast("Adding to your library…", paths.Count == 1 ? Path.GetFileName(path) : $"{added.Count + errors.Count + 1} of {paths.Count}", key: "import");
            try
            {
                var item = await Task.Run(() => Library.Import(path));
                AddItem(item);
                added.Add(item);
                PushState();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Log.Write($"Couldn't add {path}: {ex.Message}");
                errors.Add((Path.GetFileName(path), Problems.Explain(ex)));
            }
        }
        if (added.Count > 0)
        {
            Toast(added.Count == 1 ? "Added to your library" : $"Added {added.Count} wallpapers", added.Count == 1 ? added[0].Name : null,
                "success", show: added[^1].Id, added: true, key: "import");
        }
        if (errors.Count == 1)
            Toast($"\"{errors[0].Name}\" couldn't be added", errors[0].Why, "error", key: added.Count > 0 ? null : "import");
        else if (errors.Count > 1)
            Toast($"{errors.Count} files couldn't be added", string.Join("\n", errors.Take(3).Select(e => $"{e.Name}: {e.Why}")) +
                (errors.Count > 3 ? $"\nand {errors.Count - 3} more" : ""), "error", key: added.Count > 0 ? null : "import");
    }

    private void AddItem(WallpaperItem item)
    {
        var s = _library.Settings;
        s.Items.Add(item);
        // First wallpaper ever: apply it straight away so adding one "just works".
        if (s.AllDisplays is null && s.PerDisplay.Count == 0)
            s.AllDisplays = item.Id;
        _app.SettingsChanged();
    }

    private void ChangeWatchFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder to import wallpapers from automatically",
            UseDescriptionForTitle = true,
            InitialDirectory = _library.WatchFolder,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        _library.Settings.WatchFolder = dialog.SelectedPath;
        _app.WatchFolderChanged();
    }

    // ---- applying -------------------------------------------------------------------------------------------

    /// <param name="device">Display device name, or null for all displays.</param>
    /// <param name="assignment">Item id, slideshow assignment, or null for the normal Windows wallpaper.</param>
    private void Assign(string? device, string? assignment, string done)
    {
        var s = _library.Settings;
        // Already so (a double-click on Use, say): keep the Undo of the change that mattered.
        var same = device is null ? s.AllDisplays == assignment && s.PerDisplay.Count == 0
            : s.PerDisplay.TryGetValue(device, out var here) && here == (assignment ?? "");
        if (same && (assignment is null || !s.Paused))
            return;
        var (all, each, paused) = (s.AllDisplays, new Dictionary<string, string>(s.PerDisplay), s.Paused);
        var running = _library.ActiveSlideshows().ToList();
        if (device is not null)
        {
            s.PerDisplay[device] = assignment ?? ""; // explicit "none", even if an all-displays wallpaper is set
        }
        else
        {
            s.AllDisplays = assignment;
            s.PerDisplay.Clear();
        }
        if (assignment is not null)
            s.Paused = false;
        _app.SettingsChanged();

        var stopped = "";
        foreach (var show in running.Except(_library.ActiveSlideshows()))
            stopped += $"The {show.Name} slideshow stopped. ";
        Toast(done, stopped.TrimEnd(), undo: () =>
        {
            // Something in it may have been removed in the meantime.
            bool Exists(string? a) => string.IsNullOrEmpty(a) || _library.Find(a) is not null ||
                (a.StartsWith(Library.SlideshowPrefix, StringComparison.Ordinal) && _library.FindSlideshow(a[Library.SlideshowPrefix.Length..]) is not null);
            s.AllDisplays = Exists(all) ? all : null;
            s.PerDisplay = each.Where(p => Exists(p.Value)).ToDictionary();
            s.Paused = paused;
            _app.SettingsChanged();
        }, key: "desktop");
    }

    // ---- depth ----------------------------------------------------------------------------------------------

    private async Task CutAsync(IReadOnlyList<WallpaperItem> items, bool quick)
    {
        var work = _app.MakeCutOutsAsync(items, quick);
        PushState();
        var ended = await work;
        // The page words the outcome, because the panel beside the picture says the same.
        var results = items.Where(_library.Settings.Items.Contains).Select(i =>
        {
            var (code, detail) = _app.CutResults.GetValueOrDefault(i.Id, ("", null));
            return new { i.Id, code, detail };
        });
        if (items.Count == 0 || items.Any(_library.Settings.Items.Contains))
            Post(new { state = State(), cut = new { quick, ended, results } });
    }

    private void RestoreCut(WallpaperItem item, string? name)
    {
        if (!_library.Settings.Items.Contains(item) || !_library.RestoreCutOut(item, name))
            return;
        _app.CutResults.Remove(item.Id);
        _app.SettingsChanged();
    }

    private void PickCutOut(WallpaperItem item)
    {
        using var dialog = new OpenFileDialog { Title = "Transparent PNG of the subject, same shape as the wallpaper", Filter = "PNG images|*.png" };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            using (var cut = Image.FromFile(dialog.FileName))
            using (var picture = Image.FromFile(Library.FilePath(item)))
            {
                var ratio = (double)cut.Width / cut.Height / ((double)picture.Width / picture.Height);
                if (!Image.IsAlphaPixelFormat(cut.PixelFormat) || Math.Abs(ratio - 1) > 0.01)
                {
                    Toast("That PNG doesn't fit this picture", "It needs a transparent background and the same proportions as the wallpaper, with the subject in the same place.", "notice");
                    return;
                }
            }
            _library.SetCutOut(item, dialog.FileName, "own");
            _app.CutResults[item.Id] = ("made", null);
            _app.SettingsChanged();
            Toast("Ready as a Depth wallpaper", item.Name, "success", show: item.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException or ArgumentException)
        {
            Log.Write($"Own cut-out {dialog.FileName}: {ex.Message}");
            Toast("That PNG couldn't be used", Problems.Explain(ex), "error");
        }
    }

    // ---- clock ----------------------------------------------------------------------------------------------

    /// <summary>With a type, changes that type's own clock; everything else is the same on every wallpaper.</summary>
    private static void EditClock(ClockSettings clock, JsonElement m)
    {
        if (Str(m, "type") is not { } name)
        {
            clock.Enabled = Flag(m, "enabled") ?? clock.Enabled;
            clock.TwentyFourHour = Flag(m, "h24") ?? clock.TwentyFourHour;
            clock.ShowSeconds = Flag(m, "seconds") ?? clock.ShowSeconds;
            clock.MainDisplayOnly = Flag(m, "mainOnly") ?? clock.MainDisplayOnly;
            clock.Depth = Flag(m, "depth") ?? clock.Depth;
            return;
        }
        if (!Enum.TryParse<WallpaperType>(name, ignoreCase: true, out var type) || !Enum.IsDefined(type))
            return;

        var look = clock.LookFor(type);
        look.Face = Choice<ClockFace>(m, "face") ?? look.Face;
        look.Color = Str(m, "color") is { } color && Clock.IsColor(color) ? color.ToUpperInvariant() : look.Color;

        var place = look.Placement;
        place.Position = Choice<ClockPosition>(m, "position") ?? place.Position;
        place.X = Math.Round(Math.Clamp(Number(m, "x") ?? place.X, 0, 100), 1);
        place.Y = Math.Round(Math.Clamp(Number(m, "y") ?? place.Y, 0, 100), 1);
        place.Align = Choice<ClockAlign>(m, "align") ?? place.Align;
        place.Spacing = (int)Math.Clamp(Number(m, "spacing") ?? place.Spacing, Clock.MinSpacing, Clock.MaxSpacing);
        place.Size = (int)Math.Clamp(Number(m, "size") ?? place.Size, Clock.MinSize, Clock.MaxSize);
        look.Placements[look.Face] = place;
    }

    private static Clock.CustomFont? FontFor(JsonElement m) => Clock.CustomFonts.FirstOrDefault(f => f.Key == Str(m, "key"));

    private void PickFont(Clock.CustomFont font)
    {
        using var dialog = new OpenFileDialog
        {
            Title = $"Pick the {font.Name} font file (unzip the download first)",
            Filter = "Fonts|*.otf;*.ttf;*.woff;*.woff2",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            ChangeFont(font, dialog.FileName);
    }

    private void ChangeFont(Clock.CustomFont font, string? path)
    {
        try
        {
            if (path is null)
                Clock.Remove(font);
            else
                Clock.Import(font, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Write($"Font {path}: {ex.Message}");
            Toast(path is null ? $"{font.Name} couldn't be removed" : "That font couldn't be used", Problems.Explain(ex), "error");
            return;
        }
        _app.FontsChanged();
        Toast(path is null ? $"{font.Name} removed" : $"The {font.UsedBy} face now uses {font.Name}", kind: "success");
    }
}
