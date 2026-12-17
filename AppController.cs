using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace UnderTheSkin;

/// <summary>Owns the tray icon, the per-display wallpaper windows and the desktop attachment lifecycle.</summary>
internal sealed class AppController : ApplicationContext
{
    private static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    private readonly List<WallpaperWindow> _windows = [];
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly Timer _watchdog = new() { Interval = 1500 };
    private readonly Timer _displayDebounce = new() { Interval = 1200 };
    private readonly Timer _slideshowTimer = new() { Interval = 10_000 };
    private readonly Timer _watchDebounce = new() { Interval = 2000 };
    private readonly SynchronizationContext _ui;
    private readonly RegisteredWaitHandle _showWait;

    private readonly Task<CoreWebView2Environment> _environment;
    private DesktopLayer? _layer;
    private ManagerForm? _manager;
    private FileSystemWatcher? _watcher;
    private bool _syncing, _syncAgain, _exiting, _importing, _ready;
    private readonly Dictionary<string, string> _lastErrors = [];
    private CancellationTokenSource? _cutting, _cuttingItem;

    public Library Library { get; }
    /// <summary>Set while something keeps the wallpaper from showing.</summary>
    public string? Problem => _problem ?? (_lastErrors.Count > 0 ? "This wallpaper won't play." : null);
    private string? _problem = null;
    public event Action? StatusChanged;
    /// <summary>Items were added or removed, or a slideshow moved on, outside the manager window.</summary>
    public event Action? LibraryChanged;
    /// <summary>Title and explanation of a wallpaper that couldn't be shown, for the app window.</summary>
    public event Action<string, string>? Trouble;

    public AppController(EventWaitHandle showSignal)
    {
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Needs a WinForms synchronization context.");
        Library = Library.Load();
        Library.WritePlayer();

        _pauseItem = new ToolStripMenuItem("Pause", null, (_, _) => TogglePaused());
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open underTheSkin", null, (_, _) => ShowManager());
        menu.Items.Add("Next wallpaper (slideshows)", null, (_, _) => AdvanceActiveSlideshows());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Exit());

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Create(),
            Text = "underTheSkin",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowManager(); };

        _watchdog.Tick += (_, _) => OnWatchdog();
        _displayDebounce.Tick += (_, _) => { _displayDebounce.Stop(); _ = RebuildAsync(); };
        _slideshowTimer.Tick += (_, _) => OnSlideshowTick();
        _watchDebounce.Tick += (_, _) => { _watchDebounce.Stop(); _ = ImportWatchFolderAsync(); };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // A second launch signals this instance to open its window instead of starting twice.
        _showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => _ui.Post(_ => ShowManager(), null), null, -1, false);

        _environment = CoreWebView2Environment.CreateAsync(null, Library.WebViewData,
            new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));

        UpdatePauseItem();
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        ShowManager();

        // Wallpaper windows wait for _ready, so these library changes can't start a sync that the first
        // rebuild below would then tear down mid-way.
        StartWatching();
        await ImportWatchFolderAsync();

        try
        {
            await _environment;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            SetProblem("Microsoft Edge WebView2 Runtime is missing."); // the window explains what to do
            return;
        }

        _ready = true;
        await RebuildAsync();
        _watchdog.Start();
        _slideshowTimer.Start();
    }

    // ---- public actions used by the manager window ---------------------------------------------------------

    public void ShowManager()
    {
        if (_exiting)
            return;
        if (_manager is null || _manager.IsDisposed)
            _manager = new ManagerForm(this);
        _manager.Show();
        if (_manager.WindowState == FormWindowState.Minimized)
            _manager.WindowState = FormWindowState.Normal;
        _manager.Activate();
    }

    public void SettingsChanged()
    {
        Library.Save();
        UpdatePauseItem();
        _ = SyncAsync();
    }

    public void TogglePaused()
    {
        Library.Settings.Paused = !Library.Settings.Paused;
        SettingsChanged();
        UpdatePauseState();
    }

    public void AdvanceSlideshow(Slideshow show)
    {
        Library.Advance(show);
        SettingsChanged();
        LibraryChanged?.Invoke();
    }

    public void AdvanceActiveSlideshows()
    {
        foreach (var show in Library.ActiveSlideshows())
            Library.Advance(show);
        SettingsChanged();
        LibraryChanged?.Invoke();
    }

    /// <summary>The clock script is added when a window's WebView is created, so new fonts need fresh windows.</summary>
    public void FontsChanged()
    {
        Clock.InvalidateScript();
        _ = RebuildAsync();
    }

    /// <summary>The window has shown that the settings couldn't be read; the app carries on as usual from here.</summary>
    public void SettingsLossWasTold()
    {
        if (Library.SettingsLossTold)
            return;
        Library.SettingsLossTold = true;
        _ = ImportWatchFolderAsync();
    }

    public void WatchFolderChanged()
    {
        Library.Save();
        StartWatching();
        _ = ImportWatchFolderAsync();
    }

    // ---- depth cut-outs --------------------------------------------------------------------------------------

    /// <param name="Id">The picture or video being worked on; null while the model downloads.</param>
    /// <param name="Download">Percent, while the Refined model is being downloaded.</param>
    /// <param name="Stage">For a video: "frames" while its frames are read, then "cut".</param>
    /// <param name="Step">How far the stage is: frames read, or the model run that has started.</param>
    /// <param name="Of">How many steps the stage has, or may have.</param>
    public sealed record CutJob(string? Id, bool Quick, int Number, int Count, DateTimeOffset Started, int? Download = null,
        string? Stage = null, int Step = 0, int Of = 0);

    public CutJob? Job { get; private set; }

    public bool IsCutting => _cutting is not null;

    /// <summary>How the latest attempt went, per wallpaper: made, declined, none, moving, stopped, or a <see cref="CutException"/> code.</summary>
    public Dictionary<string, (string Code, string? Detail)> CutResults { get; } = [];

    public void StopCutting() => _cutting?.Cancel();

    /// <summary>Takes a wallpaper out of the library, ending a cut-out that is being made of it.</summary>
    public void Remove(WallpaperItem item)
    {
        Library.Remove(item);
        CutResults.Remove(item.Id);
        if (Job?.Id == item.Id)
            _cuttingItem?.Cancel();
    }

    /// <summary>Makes cut-outs one at a time (each briefly needs a lot of memory). With no items it only fetches the Refined model.</summary>
    /// <returns>Null, or the code of a problem that ended the whole job.</returns>
    public async Task<string?> MakeCutOutsAsync(IReadOnlyList<WallpaperItem> items, bool quick)
    {
        if (_cutting is not null)
            return "busy";
        using var cutting = _cutting = new CancellationTokenSource();
        string? ended = null;
        var temp = Path.Combine(Path.GetTempPath(), $"undertheskin-{Guid.NewGuid():N}.png");
        var still = DepthCutter.StillFor(temp);
        var frames = Path.ChangeExtension(temp, null) + "-frames";
        try
        {
            if (!quick && !DepthCutter.ModelReady)
            {
                SetJob(new(null, false, 0, items.Count, DateTimeOffset.UtcNow, 0));
                try
                {
                    await DepthCutter.DownloadModelAsync(percent => _ui.Post(_ =>
                    {
                        if (Job is { Download: not null } job && job.Download != percent)
                            SetJob(job with { Download = percent });
                    }, null), cutting.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException ||
                                           (ex is OperationCanceledException && !cutting.IsCancellationRequested)) // timed out
                {
                    Log.Write($"Model download failed: {ex.Message}");
                    ended = Problems.IsDiskFull(ex) ? "disk" : "download";
                    foreach (var item in items.Where(Library.Settings.Items.Contains))
                        CutResults[item.Id] = (ended, null);
                    items = [];
                }
            }

            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!Library.Settings.Items.Contains(item))
                    continue; // removed meanwhile
                CutResults.Remove(item.Id);
                SetJob(new(item.Id, quick, i + 1, items.Count, DateTimeOffset.UtcNow));
                using var current = _cuttingItem = CancellationTokenSource.CreateLinkedTokenSource(cutting.Token);
                try
                {
                    var video = item.Kind == WallpaperKind.Video;
                    var source = Library.FilePath(item);
                    if (video)
                    {
                        // One cut-out has to do for the whole loop, so it is made from frames spread across it.
                        if (!File.Exists(source))
                            throw new CutException("missing");
                        Directory.CreateDirectory(frames);
                        SetJob(Job! with { Stage = "frames", Of = VideoFrames.Count });
                        await VideoFrames.ExtractAsync(await _environment, item, frames, taken => SetJob(Job! with { Step = taken }), current.Token);
                        SetJob(Job! with { Stage = "cut", Step = 0, Of = 0, Started = DateTimeOffset.UtcNow });
                        source = frames;
                    }
                    var result = await DepthCutter.CutAsync(source, temp, quick, current.Token, (step, of) =>
                    {
                        if (Job is { } job && job.Id == item.Id)
                            SetJob(job with { Step = step, Of = of });
                    });
                    if (!Library.Settings.Items.Contains(item))
                        continue;
                    if (result == DepthCutter.Result.Made)
                    {
                        Library.SetCutOut(item, temp, quick ? "quick" : "refined", video ? still : null);
                        CutResults[item.Id] = ("made", null);
                    }
                    else if (result == DepthCutter.Result.Moving)
                    {
                        CutResults[item.Id] = ("moving", null);
                    }
                    else if (quick || result == DepthCutter.Result.TooRough)
                    {
                        CutResults[item.Id] = ("declined", null);
                    }
                    else
                    {
                        CutResults[item.Id] = ("none", null);
                        // A cut-out it already has is better than nothing, so it stays.
                        item.CutOut ??= "";
                    }
                    SettingsChanged();
                    LibraryChanged?.Invoke();
                }
                catch (OperationCanceledException) when (!cutting.IsCancellationRequested)
                {
                    // Only this picture was removed; carry on with the next.
                }
                catch (OperationCanceledException)
                {
                    CutResults[item.Id] = ("stopped", null);
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Write($"Cut-out of {item.Name}: {(ex is CutException ? ex.Message : ex)}");
                    var code = (ex as CutException)?.Code ?? (Problems.IsDiskFull(ex) ? "disk" : "failed");
                    CutResults[item.Id] = (code, (ex as CutException)?.Detail);
                    if (code is "memory" or "blocked" or "disk")
                    {
                        ended = code;
                        break; // the rest would fail the same way
                    }
                }
                finally
                {
                    _cuttingItem = null;
                    Discard(still, frames);
                }
            }
        }
        catch (OperationCanceledException)
        {
            ended = "stopped";
        }
        finally
        {
            _cutting = null;
            SetJob(null);
            Discard(temp, frames);
        }
        return ended;
    }

    /// <summary>Deletes what a cut-out left in the temp folder.</summary>
    private static void Discard(string file, string folder)
    {
        try
        {
            File.Delete(file);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only temp files.
        }
    }

    private void SetJob(CutJob? job)
    {
        Job = job;
        StatusChanged?.Invoke();
    }

    public void Exit()
    {
        _exiting = true;
        _cutting?.Cancel();
        _watchdog.Stop();
        _slideshowTimer.Stop();
        _watchDebounce.Stop();
        _watcher?.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _showWait.Unregister(null);
        _manager?.Dispose();
        DisposeWindows();
        _layer?.Repaint();
        _tray.Visible = false;
        _tray.Dispose();
        Log.Write("Exited.");
        ExitThread();
    }

    // ---- window lifecycle -----------------------------------------------------------------------------------

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        _ui.Post(_ => { _displayDebounce.Stop(); _displayDebounce.Start(); }, null);

    // The Windows wallpaper changed; a display that shows it behind the clock needs the new picture.
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.Desktop)
            _ui.Post(_ => _ = SyncAsync(), null);
    }

    private async Task RebuildAsync()
    {
        DisposeWindows();
        _layer = null;
        await SyncAsync();
    }

    /// <summary>Makes the set of wallpaper windows match the settings and the connected displays.</summary>
    private async Task SyncAsync()
    {
        if (!_ready || _exiting)
            return;
        if (_syncing)
        {
            _syncAgain = true;
            return;
        }

        _syncing = true;
        try
        {
            do
            {
                _syncAgain = false;
                try
                {
                    await SyncOnceAsync(_environment.Result);
                }
                catch (Exception ex) when (_syncAgain)
                {
                    // A rebuild disposed a window we were still creating; the next pass starts clean.
                    Log.Write($"Sync interrupted, retrying: {ex.Message}");
                }
            } while (_syncAgain && !_exiting);
        }
        catch (Exception ex)
        {
            Log.Write($"Sync failed: {ex}");
            SetProblem("Something went wrong while showing the wallpaper.");
        }
        finally
        {
            _syncing = false;
        }
    }

    private async Task SyncOnceAsync(CoreWebView2Environment environment)
    {
        var settings = Library.Settings;
        var wanted = Screen.AllScreens
            .Select(s => (Screen: s, Item: ContentFor(s)))
            .Where(x => x.Item is not null)
            .ToList();

        // Displays that no longer exist or no longer have a wallpaper assigned.
        foreach (var window in _windows.Where(w => wanted.All(x => x.Screen.DeviceName != w.DeviceName)).ToList())
            DisposeWindow(window);

        if (wanted.Count == 0)
        {
            _layer?.Repaint();
            SetProblem(null);
            return;
        }

        if (_layer is null || !_layer.IsAlive)
        {
            DisposeWindows();
            _layer = DesktopLayer.Find();
            if (_layer is null)
            {
                SetProblem("Can't reach the desktop. Trying again…");
                return;
            }
            Log.Write($"Attached to {_layer.Description} (parent 0x{_layer.Parent:X}).");
        }

        foreach (var (screen, item) in wanted)
        {
            var window = _windows.FirstOrDefault(w => w.DeviceName == screen.DeviceName);
            if (window is null)
            {
                window = new WallpaperWindow(screen.DeviceName);
                window.ContentError += OnContentError;
                _windows.Add(window);
                window.AttachTo(_layer, screen.Bounds);
                await window.InitializeAsync(environment);
                if (_exiting || window.IsDisposed)
                    return;
            }
            else if (window.ScreenBounds != screen.Bounds)
            {
                window.MoveTo(_layer, screen.Bounds);
            }

            var clockHere = ClockFor(screen);
            if (window.Display(item!, depth: clockHere is { Depth: true }, settings.Muted, settings.Volume))
                _lastErrors.Remove(window.DeviceName); // that was the previous wallpaper's
            window.SetClock(clockHere, item!.Type);
        }

        UpdatePauseState();
        SetProblem(null);
    }

    /// <summary>What a display shows: its assigned wallpaper, or Windows' own wallpaper when only the clock is wanted there.</summary>
    private WallpaperItem? ContentFor(Screen screen) =>
        Library.ResolveFor(screen.DeviceName) ?? (ClockFor(screen) is not null ? Library.SystemWallpaper() : null);

    private ClockSettings? ClockFor(Screen screen)
    {
        var clock = Library.Settings.Clock;
        return clock.Enabled && (!clock.MainDisplayOnly || screen.Primary) ? clock : null;
    }

    /// <summary>What the main display is showing (or would show), as a backdrop for the clock preview.</summary>
    public WallpaperItem PreviewBackdrop() =>
        (Screen.PrimaryScreen is { } main ? Library.ResolveFor(main.DeviceName) : null) ?? Library.SystemWallpaper();

    public Task<CoreWebView2Environment> WebViewEnvironment => _environment;

    private void OnWatchdog()
    {
        if (_syncing || _exiting)
            return;

        // Explorer restarted, or something ripped our windows out of the desktop.
        var layer = _layer;
        if (_windows.Count > 0 && (layer is null || !layer.IsAlive || _windows.Any(w => w.IsDisposed || !layer.Owns(w.HostHandle))))
        {
            Log.Write("Desktop layer lost; reattaching.");
            _ = RebuildAsync();
            return;
        }
        if (_windows.Count == 0 && Screen.AllScreens.Any(s => Library.ResolveFor(s.DeviceName) is not null || ClockFor(s) is not null))
        {
            _ = SyncAsync(); // e.g. Explorer wasn't ready at start-up
            return;
        }

        foreach (var window in _windows)
            layer?.EnsureBelowIcons(window.HostHandle);
        UpdatePauseState();
    }

    // ---- slideshows & auto-import ---------------------------------------------------------------------------

    private void OnSlideshowTick()
    {
        if (_exiting || Library.Settings.Paused)
            return;

        var now = DateTime.UtcNow;
        var changed = false;
        foreach (var show in Library.ActiveSlideshows())
        {
            if (now - show.LastAdvancedUtc >= TimeSpan.FromMinutes(Math.Max(1, show.IntervalMinutes)))
                changed |= Library.Advance(show);
        }
        if (changed)
        {
            SettingsChanged();
            LibraryChanged?.Invoke();
        }
    }

    private void StartWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            var folder = Library.WatchFolder;
            Directory.CreateDirectory(folder);
            _watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            // Events arrive on a worker thread, often several per file; settle for a moment, then import once.
            void Queue() => _ui.Post(_ => { _watchDebounce.Stop(); _watchDebounce.Start(); }, null);
            _watcher.Created += (_, _) => Queue();
            _watcher.Changed += (_, _) => Queue();
            _watcher.Deleted += (_, _) => Queue();
            _watcher.Renamed += (_, _) => Queue();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Write($"Can't watch {Library.WatchFolder}: {ex.Message}");
        }
    }

    /// <summary>Mirrors the auto-import folder: new images/videos are copied in, deleted ones leave the library.</summary>
    private async Task ImportWatchFolderAsync()
    {
        // The settings couldn't be read, so the library is empty: filling it again from the folder would bury that.
        if (_importing || _exiting || (Library.KeptSettings is not null && !Library.SettingsLossTold))
            return;
        _importing = true;
        try
        {
            var folder = Library.WatchFolder;
            var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Where(Library.IsWatchable).ToList() : [];
            var known = Library.Settings.Items.Where(i => i.SourcePath is not null)
                .Select(i => i.SourcePath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var changed = false;

            foreach (var gone in Library.Settings.Items.Where(i => i.SourcePath is not null && !File.Exists(i.SourcePath)).ToList())
            {
                Remove(gone);
                Log.Write($"Removed {gone.Name}: its file left the auto-import folder.");
                changed = true;
            }

            var retry = false;
            foreach (var file in files.Where(f => !known.Contains(f)))
            {
                try
                {
                    var item = await Task.Run(() => Library.Import(file));
                    item.SourcePath = file;
                    Library.Settings.Items.Add(item);
                    Log.Write($"Auto-imported {file}.");
                    changed = true;
                }
                catch (IOException)
                {
                    retry = true; // most likely still being copied into the folder
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or NotSupportedException)
                {
                    Log.Write($"Skipped {file}: {ex.Message}");
                }
            }

            if (changed)
            {
                SettingsChanged();
                LibraryChanged?.Invoke();
            }
            if (retry)
                _watchDebounce.Start();
        }
        finally
        {
            _importing = false;
        }
    }

    private void UpdatePauseState()
    {
        var settings = Library.Settings;
        var onBattery = settings.PauseOnBattery && SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
        var coveredDisplay = settings.PauseWhenCovered ? CoveredDisplay() : null;

        foreach (var window in _windows)
            window.SetPaused(hidden: window.DeviceName == coveredDisplay, held: settings.Paused || onBattery);
    }

    /// <summary>The display whose desktop is hidden by a maximized or full-screen foreground app, if any.</summary>
    private static string? CoveredDisplay()
    {
        var foreground = Native.GetForegroundWindow();
        if (foreground == IntPtr.Zero || Native.IsIconic(foreground) || !Native.IsWindowVisible(foreground) || Native.IsCloaked(foreground))
            return null;
        if (ShellClasses.Contains(Native.ClassOf(foreground)))
            return null;

        var screen = Screen.FromHandle(foreground);
        if (Native.IsZoomed(foreground))
            return screen.DeviceName;

        return Native.GetWindowRect(foreground, out var rect) && rect.ToRectangle().Contains(screen.Bounds)
            ? screen.DeviceName
            : null;
    }

    private void OnContentError(WallpaperWindow window, string message)
    {
        // Pages can report the same failure repeatedly (e.g. a looping video); only surface it once.
        if (_lastErrors.TryGetValue(window.DeviceName, out var last) && last == message)
            return;
        _lastErrors[window.DeviceName] = message;
        StatusChanged?.Invoke();
        Log.Write($"{window.DeviceName}: {message}");
        var item = Library.ResolveFor(window.DeviceName);
        var why = item?.Kind switch
        {
            WallpaperKind.Url => "The website didn't load. Check the address and your internet connection.",
            WallpaperKind.Video => "The file may be damaged, or a kind of video Windows can't play. MP4 with H.264 works best.",
            _ => "The file may be damaged or missing. Remove it and add it again.",
        };
        var title = item is null ? "A wallpaper couldn't be shown" : $"\"{item.Name}\" couldn't be shown";
        if (_manager is { IsDisposed: false, Visible: true } && _manager.WindowState != FormWindowState.Minimized)
            Trouble?.Invoke(title, why);
        else
            _tray.ShowBalloonTip(5000, title, why, ToolTipIcon.Warning);
    }

    private void DisposeWindow(WallpaperWindow window)
    {
        _windows.Remove(window);
        _lastErrors.Remove(window.DeviceName);
        window.ContentError -= OnContentError;
        try
        {
            window.Dispose();
        }
        catch (Exception ex)
        {
            // Explorer may already have destroyed the native window underneath us.
            Log.Write($"Dispose of {window.DeviceName} window: {ex.Message}");
        }
    }

    private void DisposeWindows()
    {
        foreach (var window in _windows.ToList())
            DisposeWindow(window);
    }

    private void UpdatePauseItem() => _pauseItem.Text = Library.Settings.Paused ? "Resume" : "Pause";

    private void SetProblem(string? status)
    {
        _problem = status;
        StatusChanged?.Invoke();
    }
}
