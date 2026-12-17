using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace UnderTheSkin;

/// <summary>
/// Takes still frames out of a video for its depth cut-out, by opening it in a hidden WebView2 (<c>Assets/frames.html</c>).
/// Whatever plays as a wallpaper can be read this way (H.264, AV1, WebM), so the app needs no video decoder of its own.
/// </summary>
internal static class VideoFrames
{
    /// <summary>Moments looked at, spread evenly over the loop.</summary>
    public const int Count = 12;
    /// <summary>Longest edge of a frame. The cut-out is only ever used as a mask and in previews, so Full HD is plenty.</summary>
    private const int Edge = 1920;
    private const int QuietLimit = 30_000; // ms without a frame before giving up

    /// <summary>A small window that is never seen, never focused and not on the taskbar.</summary>
    private sealed class Host : Form
    {
        public Host()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 320, 180);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }
    }

    public static string FileName(int index) => $"frame-{index:00}.jpg";

    /// <summary>Writes <see cref="Count"/> JPEGs into the folder. Must be called on the UI thread.</summary>
    /// <param name="taken">Called with the number of frames written so far.</param>
    /// <exception cref="CutException">Code "video": the frames couldn't be read.</exception>
    public static async Task ExtractAsync(CoreWebView2Environment environment, WallpaperItem item, string folder, Action<int> taken, CancellationToken cancel)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastSign = Environment.TickCount64;

        // Shown, because a page that isn't on any window never loads its video, but far off every screen.
        using var host = new Host();
        var web = new WebView2 { Dock = DockStyle.Fill };
        host.Controls.Add(web);
        host.Show();
        await web.EnsureCoreWebView2Async(environment);
        cancel.ThrowIfCancellationRequested();

        var core = web.CoreWebView2;
        WallpaperWindow.Restrict(core);
        core.IsMuted = true;
        core.SetVirtualHostNameToFolderMapping(Library.VirtualHost, Library.LibraryRoot, CoreWebView2HostResourceAccessKind.Allow);
        var page = $"https://{Library.VirtualHost}/frames.html";
        core.WebMessageReceived += (_, e) =>
        {
            if (!e.Source.StartsWith(page, StringComparison.Ordinal))
                return;
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var message = doc.RootElement;
                if (message.TryGetProperty("frame", out var index) && message.TryGetProperty("data", out var data))
                {
                    var text = data.GetString() ?? "";
                    File.WriteAllBytes(Path.Combine(folder, FileName(index.GetInt32())), Convert.FromBase64String(text[(text.IndexOf(',') + 1)..]));
                    lastSign = Environment.TickCount64;
                    taken(index.GetInt32() + 1);
                }
                else if (message.TryGetProperty("done", out JsonElement _))
                {
                    done.TrySetResult();
                }
                else if (message.TryGetProperty("failed", out var why))
                {
                    done.TrySetException(new CutException("video", why.GetString()));
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
            {
                done.TrySetException(new CutException("video", ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                done.TrySetException(ex); // a full disk is reported as that
            }
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess)
                done.TrySetException(new CutException("video", $"page {e.WebErrorStatus}"));
        };
        core.ProcessFailed += (_, e) => done.TrySetException(new CutException("video", $"browser {e.ProcessFailedKind}"));
        using var stop = cancel.Register(() => done.TrySetCanceled(cancel));

        core.Navigate($"{page}?n={Count}&edge={Edge}&src={Uri.EscapeDataString(item.Id + "/" + item.Entry)}");
        while (!done.Task.IsCompleted)
        {
            await Task.WhenAny(done.Task, Task.Delay(500, CancellationToken.None));
            if (Environment.TickCount64 - lastSign > QuietLimit)
                done.TrySetException(new CutException("video", "no frame for 30 seconds"));
        }
        await done.Task;
    }
}
