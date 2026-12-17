using System.Collections.Concurrent;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace UnderTheSkin;

/// <summary>
/// Answers the app window's requests from memory: the interface files embedded in the exe, the clock's script and fonts,
/// and small previews of the library (made the first time they're asked for, then kept in the thumbs folder).
/// Nothing here opens a port; WebView2 hands the requests over in-process.
/// </summary>
internal sealed class UiServer(Library library, CoreWebView2Environment environment)
{
    public const string Origin = "https://ui.undertheskin.example"; // .example never resolves, so a miss can't reach the network

    private static readonly string ThumbRoot = Path.Combine(Library.DataRoot, "thumbs");
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> Pending = new();
    private static readonly SemaphoreSlim Workers = new(2); // a 5K picture is ~45 MB while it's being scaled
    private static readonly int[] Widths = [800, 1600];

    private static readonly Dictionary<string, string> Types = new()
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8",
    };

    public void Attach(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnRequest;
    }

    private async void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        using var deferral = e.GetDeferral();
        try
        {
            var (body, type, keep) = await AnswerAsync(new Uri(e.Request.Uri));
            e.Response = body is null
                ? environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                : environment.CreateWebResourceResponse(new MemoryStream(body), 200, "OK",
                    $"Content-Type: {type}\r\nCache-Control: {(keep ? "max-age=31536000, immutable" : "no-store")}\r\nX-Content-Type-Options: nosniff");
        }
        catch (Exception ex)
        {
            Log.Write($"Window request {e.Request.Uri}: {ex.Message}"); // e.g. the window closed while a preview was being made
        }
    }

    private async Task<(byte[]? Body, string Type, bool Keep)> AnswerAsync(Uri uri)
    {
        var parts = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        switch (parts)
        {
            case ["thumb", var id, "pic" or "cut", var width] when int.TryParse(width, out var w) && Widths.Contains(w):
                var item = id == Library.SystemItemId ? Library.SystemWallpaper() : library.Find(id);
                var cut = parts[2] == "cut";
                return item is null || (cut && !item.HasCutOut) ? (null, "", false)
                    : (await ThumbAsync(item, cut, w), cut ? "image/png" : "image/jpeg", true);
            case ["clock.js"]:
                return (System.Text.Encoding.UTF8.GetBytes(Clock.PreviewScript), Types[".js"], false);
            case ["font", var family]:
                var font = Clock.FontFile(family);
                return (font?.Data, $"font/{font?.Extension}", true);
            case ["icon.png"]:
                using (var icon = AppIcon.Create().ToBitmap())
                    return (Encode(icon, png: true), "image/png", true);
            case [var name] when Types.TryGetValue(Path.GetExtension(name), out var type):
                return (Clock.TryReadResource("ui/" + name), type, false);
            default:
                return (null, "", false);
        }
    }

    // ---- previews -------------------------------------------------------------------------------------------

    private static Task<byte[]?> ThumbAsync(WallpaperItem item, bool cut, int width)
    {
        // A video with a cut-out is pictured by the frame the cut-out was made from, so the two line up in the previews.
        var still = !cut && item is { Kind: WallpaperKind.Video, HasCutOut: true } ? Path.Combine(Library.LibraryRoot, item.Id, Library.StillFor(item.CutOut!)) : null;
        if (still is not null && !File.Exists(still))
            still = null;
        var source = cut ? Path.Combine(Library.LibraryRoot, item.Id, item.CutOut!) : still ?? Library.FilePath(item);
        // Library files never change once imported, but cut-outs and the Windows wallpaper do; their names carry a version.
        var stem = cut ? Path.GetFileNameWithoutExtension(item.CutOut!)
            : still is not null ? Path.GetFileNameWithoutExtension(still) + "-still"
            : item.Id == Library.SystemItemId ? Path.GetFileNameWithoutExtension(item.Entry) : "pic";
        var target = Path.Combine(ThumbRoot, item.Id, $"{stem}-{width}.{(cut ? "png" : "jpg")}");
        var readable = item.Kind == WallpaperKind.Image || cut || still is not null; // by GDI+; other videos are pictured by Explorer
        return Pending.GetOrAdd(target, _ => new(() => Task.Run(() => MakeAsync(item.Kind, readable, source, target, cut, width)))).Value;
    }

    private static async Task<byte[]?> MakeAsync(WallpaperKind kind, bool readable, string source, string target, bool cut, int width)
    {
        try
        {
            if (File.Exists(target))
                return await File.ReadAllBytesAsync(target);
            if (kind is not (WallpaperKind.Image or WallpaperKind.Video))
                return null;
            await Workers.WaitAsync();
            try
            {
                using var picture = (readable ? Scale(source, width, cut) : null) ?? (cut ? null : FromShell(source, width));
                if (picture is null)
                    return null;
                var bytes = Encode(picture, cut);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, bytes);
                return bytes;
            }
            finally
            {
                Workers.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            Log.Write($"Preview of {source}: {ex.Message}");
            return null;
        }
        finally
        {
            Pending.TryRemove(target, out _);
        }
    }

    /// <summary>Null when GDI+ can't read the format (WebP, AVIF, SVG); Windows' own thumbnailer gets a try then.</summary>
    private static Bitmap? Scale(string path, int width, bool alpha)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            if (source.PropertyIdList.Contains(0x0112) && source.GetPropertyItem(0x0112)?.Value is [var turn, ..])
            {
                source.RotateFlip(turn switch
                {
                    2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone, 4 => RotateFlipType.Rotate180FlipX,
                    5 => RotateFlipType.Rotate90FlipX, 6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                    8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone,
                });
            }
            width = Math.Min(width, source.Width);
            var height = Math.Max(1, (int)Math.Round((double)source.Height * width / source.Width));
            var small = new Bitmap(width, height, alpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(small);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var edges = new ImageAttributes();
            edges.SetWrapMode(WrapMode.TileFlipXY); // no faded outline
            g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, edges);
            return small;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException)
        {
            return null;
        }
    }

    private static byte[] Encode(Bitmap picture, bool png)
    {
        using var stream = new MemoryStream();
        if (png)
        {
            picture.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        using var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 86L);
        picture.Save(stream, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), quality);
        return stream.ToArray();
    }

    /// <summary>The picture File Explorer would show, which is how videos get a still frame without decoding them here.</summary>
    private static Bitmap? FromShell(string path, int width)
    {
        Bitmap? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                var id = typeof(IShellItemImageFactory).GUID;
                SHCreateItemFromParsingName(Path.GetFullPath(path), IntPtr.Zero, ref id, out var factory);
                const int biggerIsFine = 0x1, thumbnailOnly = 0x8;
                var error = factory.GetImage(new Size(width, width), biggerIsFine | thumbnailOnly, out var handle);
                if (error != 0)
                {
                    Log.Write($"No Explorer thumbnail for {path}: 0x{error:X8}");
                    return;
                }
                try
                {
                    result = Image.FromHbitmap(handle);
                }
                finally
                {
                    DeleteObject(handle);
                }
            }
            catch (Exception ex)
            {
                // Runs on its own thread, so anything escaping here would end the app.
                Log.Write($"No Explorer thumbnail for {path}: {ex.Message}");
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); // thumbnail handlers expect it
        thread.Start();
        thread.Join();
        return result;
    }

    /// <summary>Deletes the previews of wallpapers that left the library.</summary>
    public static void Prune(Library library)
    {
        try
        {
            if (!Directory.Exists(ThumbRoot))
                return;
            foreach (var folder in Directory.EnumerateDirectories(ThumbRoot))
            {
                var id = Path.GetFileName(folder);
                if (id != Library.SystemItemId && library.Find(id) is null)
                    Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not tidy the previews: {ex.Message}");
        }
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(Size size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
