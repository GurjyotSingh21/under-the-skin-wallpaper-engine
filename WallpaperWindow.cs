using System.Globalization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace UnderTheSkin;

/// <summary>One per display: a borderless WebView2 host that lives inside the desktop layer.</summary>
internal sealed class WallpaperWindow : Form
{
    private readonly WebView2 _web;
    private string? _url;
    private int _volume;
    private bool _hidden, _held, _arriving;
    private string _clockMessage = Clock.MessageFor(null);

    public string DeviceName { get; }
    public Rectangle ScreenBounds { get; private set; }
    public IntPtr HostHandle { get; private set; }
    public bool IsReady { get; private set; }

    public event Action<WallpaperWindow, string>? ContentError;

    public WallpaperWindow(string deviceName)
    {
        DeviceName = deviceName;
        Text = "underTheSkin wallpaper";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;

        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
        Controls.Add(_web);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void AttachTo(DesktopLayer layer, Rectangle screenBounds)
    {
        HostHandle = Handle;
        layer.Adopt(HostHandle);
        Show();
        MoveTo(layer, screenBounds);
    }

    public void MoveTo(DesktopLayer layer, Rectangle screenBounds)
    {
        ScreenBounds = screenBounds;
        layer.Place(HostHandle, screenBounds);
    }

    public async Task InitializeAsync(CoreWebView2Environment environment)
    {
        await _web.EnsureCoreWebView2Async(environment);
        var core = _web.CoreWebView2;
        await PrepareAsync(core);
        core.WebMessageReceived += OnWebMessage;
        core.NavigationCompleted += (_, e) =>
        {
            if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
                return; // replaced by the next wallpaper before it finished
            if (!e.IsSuccess)
                ContentError?.Invoke(this, $"Page failed to load ({e.WebErrorStatus}).");
            PushVolume();
            PushHeld();
            PushClock(); // normally the page has asked for it by now
        };

        IsReady = true;
    }

    /// <summary>Turns off the browser parts of a WebView2; the app window uses this too.</summary>
    public static void Restrict(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        core.NewWindowRequested += (_, e) => e.Handled = true; // no pop-ups from web wallpapers
    }

    private static async Task PrepareAsync(CoreWebView2 core)
    {
        Restrict(core);
        core.SetVirtualHostNameToFolderMapping(Library.VirtualHost, Library.LibraryRoot, CoreWebView2HostResourceAccessKind.Allow);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Clock.Script);
    }

    /// <summary>Shows, restyles or (with null) hides the clock on this display.</summary>
    public void SetClock(ClockSettings? clock, WallpaperType type)
    {
        var message = Clock.MessageFor(clock, type);
        if (message == _clockMessage)
            return;
        _clockMessage = message;
        // The clock may belong to the wallpaper that is still loading; the one on its way out shouldn't flash it.
        if (IsReady && !_arriving)
            PushClock();
    }

    private void PushClock()
    {
        _arriving = false;
        _web.CoreWebView2?.PostWebMessageAsJson(_clockMessage);
    }

    /// <returns>Whether this is a different wallpaper from before.</returns>
    public bool Display(WallpaperItem item, bool depth, bool muted, int volume)
    {
        if (!IsReady)
            return false;

        _web.CoreWebView2.IsMuted = muted;
        _volume = volume;

        var url = Library.UrlFor(item, depth);
        if (url == _url)
        {
            PushVolume();
            return false;
        }
        _url = url;
        _arriving = true;
        _web.CoreWebView2.Navigate(url);
        return true;
    }

    /// <param name="hidden">The display is covered: stop drawing altogether, which also frees memory.</param>
    /// <param name="held">Keep showing the wallpaper, but hold videos still. (Hiding would leave the desktop black.)</param>
    public async void SetPaused(bool hidden, bool held)
    {
        if (!IsReady)
            return;
        if (held != _held)
        {
            _held = held;
            PushHeld();
        }
        if (hidden == _hidden)
            return;

        _hidden = hidden;
        _web.Visible = !hidden;
        if (!hidden)
            return;

        try
        {
            await _web.CoreWebView2.TrySuspendAsync();
        }
        catch (Exception ex)
        {
            // Suspension is an optimization only; a hidden view is already throttled.
            Log.Write($"Suspend skipped on {DeviceName}: {ex.Message}");
        }
    }

    private void PushHeld() => _web.CoreWebView2?.PostWebMessageAsJson(_held ? "{\"held\":true}" : "{\"held\":false}");

    private void PushVolume() =>
        _web.CoreWebView2?.PostWebMessageAsJson(
            $"{{\"volume\":{(_volume / 100.0).ToString(CultureInfo.InvariantCulture)}}}");

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // Every newly loaded page asks for the clock settings.
        if (Clock.IsReadyMessage(e.WebMessageAsJson))
        {
            PushHeld();
            PushClock();
            return;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
            {
                ContentError?.Invoke(this, error.GetString() ?? "Unknown error");
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Web wallpapers may post their own messages; ignore anything that isn't ours.
        }
    }
}
