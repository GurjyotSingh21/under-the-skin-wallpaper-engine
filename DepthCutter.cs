using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace UnderTheSkin;

/// <summary>
/// Cuts a picture's main subject out into a transparent PNG, which the player draws in front of the clock.
/// The best model briefly needs about 5 GB of memory, so cutting runs in a short-lived, low-priority second process
/// (<c>underTheSkin.exe --cut-out</c>) and everything is handed back to Windows when that exits. The quick model is
/// built in and takes a second or two, but misses many subjects, so it looks at the picture several ways and declines
/// unless they agree.
/// A video gets one cut-out for its whole loop, made from a handful of its frames (see <see cref="VideoFrames"/>), so it
/// only works while the subject stays more or less where it is. The player uses it to hide the clock where the subject
/// is, which leaves the subject itself moving.
/// </summary>
internal static partial class DepthCutter
{
    public enum Result { Made, NoSubject, TooRough, Moving }

    public const string Switch = "--cut-out";
    public const long ModelBytes = 224_005_088;

    // BiRefNet lite (MIT licence), pinned to one revision and checked after download.
    private const string ModelUrl =
        "https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/de15b22ba131738a16dff04aab8bdf8dc32e3ac1/onnx/model.onnx";
    private const string ModelSha256 = "5600024376f572a557870a5eb0afb1e5961636bef4e1e22132025467d0f03333";
    private const int ModelSize = 1024;
    private const int MaxOutputEdge = 3840; // sharp enough for a 4K display without a huge file
    private const ulong MemoryNeeded = 4_500_000_000;

    private const int ExitOk = 0, ExitFailed = 1, ExitNoSubject = 3, ExitTooRough = 4, ExitUnreadable = 5, ExitMemory = 6, ExitDisk = 7, ExitMoving = 8;

    // U2-Net P (Apache 2.0 licence), embedded in the app.
    private const string QuickModel = "quick";
    private const int QuickSize = 320;

    /// <summary>
    /// Where the second process notes the model run of a video it has started and how many there may be. A file, not
    /// its output stream: a pipe can be inherited by another process started at the same moment, and then never closes.
    /// </summary>
    private static string StepFile(string output) => output + ".step";

    private static string ModelPath => Path.Combine(Library.DataRoot, "models", "birefnet_lite.onnx");

    public static bool ModelReady => File.Exists(ModelPath);

    // ---- called by the app ------------------------------------------------------------------------------------

    public static async Task DownloadModelAsync(Action<int> percent, CancellationToken cancel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ModelPath)!);
        var temp = ModelPath + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(cancel))
            await using (var target = File.Create(temp))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                var last = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, cancel)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                    done += read;
                    var now = (int)(done * 100 / ModelBytes);
                    if (now != last)
                        percent(last = now);
                }
            }
            await using (var check = File.OpenRead(temp))
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancel));
                if (hash != ModelSha256)
                    throw new InvalidDataException("The downloaded model didn't match its checksum.");
            }
            File.Move(temp, ModelPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Where the frame a video's cut-out was made from is written, beside the cut-out.</summary>
    public static string StillFor(string output) => Path.ChangeExtension(output, ".jpg");

    /// <summary>Writes the cut-out unless the result says otherwise.</summary>
    /// <param name="picture">A picture, or for a video the folder its frames were written to.</param>
    /// <param name="progress">For a video: the model run that has started, and how many there may be.</param>
    public static async Task<Result> CutAsync(string picture, string output, bool quick, CancellationToken cancel, Action<int, int>? progress = null)
    {
        var memory = new Native.MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        if (!quick && Native.GlobalMemoryStatusEx(ref memory) && memory.AvailablePhysical < MemoryNeeded)
            throw new CutException("memory", (memory.AvailablePhysical / 1e9).ToString("0.0", CultureInfo.InvariantCulture));
        if (!File.Exists(picture) && !Directory.Exists(picture))
            throw new CutException("missing");

        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { Switch, picture, output, quick ? QuickModel : ModelPath })
            start.ArgumentList.Add(argument);
        using var process = Launch(start);
        try
        {
            var exited = process.WaitForExitAsync(cancel);
            var told = "";
            while (await Task.WhenAny(exited, Task.Delay(400, CancellationToken.None)) != exited)
            {
                if (progress is not null && ReadStep(output) is { } step && step != told && step.Split(' ') is [var number, var count] &&
                    int.TryParse(number, out var n) && int.TryParse(count, out var of))
                {
                    told = step;
                    progress(n, of);
                }
            }
            await exited;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
                // It finished at that very moment.
            }
            throw;
        }
        finally
        {
            try
            {
                File.Delete(StepFile(output));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a temp file.
            }
        }
        return process.ExitCode switch
        {
            ExitOk => Result.Made,
            ExitNoSubject => Result.NoSubject,
            ExitTooRough => Result.TooRough,
            ExitMoving => Result.Moving,
            ExitUnreadable => throw new CutException("unreadable"),
            ExitMemory => throw new CutException("memory"),
            ExitDisk => throw new CutException("disk"),
            var code => throw new CutException("failed", $"exit code {code}"),
        };
    }

    private static string? ReadStep(string output)
    {
        try
        {
            return File.Exists(StepFile(output)) ? File.ReadAllText(StepFile(output)) : null;
        }
        catch (IOException)
        {
            return null; // being written at this moment
        }
    }

    private static Process Launch(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new CutException("failed", "no process");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new CutException("blocked", ex.Message); // e.g. security software
        }
    }

    // ---- the second process -----------------------------------------------------------------------------------

    public static int Run(string[] args)
    {
        try
        {
            using (var self = Process.GetCurrentProcess())
                self.PriorityClass = ProcessPriorityClass.BelowNormal;
            var (picture, output, model) = (args[1], args[2], args[3]);
            if (Directory.Exists(picture))
                return RunVideo(picture, output, model);

            Bitmap loaded;
            try
            {
                loaded = Load(picture);
            }
            catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException)
            {
                // Damaged, or WebP, AVIF or SVG, which the desktop can show but GDI+ can't open.
                Log.Write($"Cut-out: can't read {Path.GetFileName(picture)}: {ex.Message}");
                return ExitUnreadable;
            }
            using var source = loaded;
            float[]? mask;
            if (model == QuickModel)
            {
                using var quick = new Quick();
                mask = quick.Cut(source);
            }
            else
            {
                using var refined = new Refined(model);
                mask = refined.Infer(source);
            }
            return mask is null ? ExitTooRough : Finish(source, mask, output, Path.GetFileName(picture));
        }
        catch (Exception ex)
        {
            Log.Write($"Cut-out failed: {ex}");
            return ex is OutOfMemoryException || (ex is OnnxRuntimeException && ex.Message.Contains("alloc", StringComparison.OrdinalIgnoreCase)) ? ExitMemory
                : Problems.IsDiskFull(ex) ? ExitDisk : ExitFailed;
        }
    }

    /// <summary>Writes the cut-out, unless the mask covers next to nothing or next to everything.</summary>
    private static int Finish(Bitmap source, float[] mask, string output, string name)
    {
        var coverage = mask.Average();
        Log.Write(string.Create(CultureInfo.InvariantCulture, $"Cut-out of {name}: subject covers {coverage * 100:0.0}%."));
        if (coverage is < 0.004f or > 0.92f)
            return ExitNoSubject;

        using var cut = Compose(source, mask);
        cut.Save(output + ".tmp", ImageFormat.Png);
        File.Move(output + ".tmp", output, overwrite: true);
        return ExitOk;
    }

    /// <summary>The picture as the browser shows it: upright, and no larger than we need.</summary>
    private static Bitmap Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = Image.FromStream(stream);
        const int orientation = 0x0112;
        if (image.PropertyIdList.Contains(orientation))
        {
            image.RotateFlip(image.GetPropertyItem(orientation)?.Value?[0] switch
            {
                2 => RotateFlipType.RotateNoneFlipX,
                3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.Rotate180FlipX,
                5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone,
                7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            });
        }
        var scale = Math.Min(1.0, (double)MaxOutputEdge / Math.Max(image.Width, image.Height));
        return Resize(image, Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)));
    }

    private static Bitmap Resize(Image image, int width, int height) => Resize(image, width, height, new RectangleF(0, 0, image.Width, image.Height));

    private static Bitmap Resize(Image image, int width, int height, RectangleF part)
    {
        var result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        using var edges = new ImageAttributes();
        edges.SetWrapMode(WrapMode.TileFlipXY); // otherwise the borders blend with transparent black
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(image, new Rectangle(0, 0, width, height), part.X, part.Y, part.Width, part.Height, GraphicsUnit.Pixel, edges);
        return result;
    }

    /// <summary>The downloaded model. Loading it takes a few seconds, so a video's frames share one.</summary>
    private sealed class Refined(string model) : IDisposable
    {
        private readonly SessionOptions _options = Options();
        private InferenceSession? _session;

        public float[] Infer(Bitmap source)
        {
            _session ??= new InferenceSession(model, _options);
            float[] mask;
            using (var results = _session.Run([Input(_session, source, new RectangleF(0, 0, source.Width, source.Height), ModelSize, flip: false, _ => 255f)]))
                mask = results[0].AsEnumerable<float>().ToArray();
            // Some exports end in a sigmoid and some don't.
            if (mask.Min() < -0.01f || mask.Max() > 1.01f)
            {
                for (var i = 0; i < mask.Length; i++)
                    mask[i] = 1 / (1 + MathF.Exp(-mask[i]));
            }
            return mask;
        }

        public void Dispose()
        {
            _session?.Dispose();
            _options.Dispose();
        }
    }

    /// <summary>A rough mask is blurred at desktop size, so its edges are pulled onto the picture's own edges.</summary>
    /// <param name="rough">Mask at <see cref="ModelSize"/>.</param>
    private static float[] Sharpen(Bitmap source, float[] rough)
    {
        using var picture = Resize(source, ModelSize, ModelSize);
        var guide = Pixels(picture);
        var p = new double[ModelSize * ModelSize];
        var light = new double[p.Length];
        for (var i = 0; i < p.Length; i++)
        {
            p[i] = rough[i];
            light[i] = (0.299 * guide[i * 4 + 2] + 0.587 * guide[i * 4 + 1] + 0.114 * guide[i * 4]) / 255.0;
        }
        var refined = GuidedFilter(light, p, ModelSize, radius: 6, epsilon: 1e-3);
        return Array.ConvertAll(refined, v =>
        {
            var t = Math.Clamp((v - 0.15) / 0.7, 0, 1);
            return (float)(t * t * (3 - 2 * t));
        });
    }

    private static double[] GuidedFilter(double[] guide, double[] p, int size, int radius, double epsilon)
    {
        double[] Mean(Func<int, double> value) => BoxMean(value, size, radius);
        var meanGuide = Mean(i => guide[i]);
        var meanP = Mean(i => p[i]);
        var corrGuide = Mean(i => guide[i] * guide[i]);
        var corrP = Mean(i => guide[i] * p[i]);
        var a = new double[p.Length];
        var b = new double[p.Length];
        for (var i = 0; i < p.Length; i++)
        {
            a[i] = (corrP[i] - meanGuide[i] * meanP[i]) / (corrGuide[i] - meanGuide[i] * meanGuide[i] + epsilon);
            b[i] = meanP[i] - a[i] * meanGuide[i];
        }
        var meanA = Mean(i => a[i]);
        var meanB = Mean(i => b[i]);
        return [.. p.Select((_, i) => meanA[i] * guide[i] + meanB[i])];
    }

    /// <summary>Average over a square around each pixel, using a summed-area table.</summary>
    private static double[] BoxMean(Func<int, double> value, int size, int radius)
    {
        var sums = new double[(size + 1) * (size + 1)];
        for (var y = 0; y < size; y++)
        {
            double row = 0;
            for (var x = 0; x < size; x++)
            {
                row += value(y * size + x);
                sums[(y + 1) * (size + 1) + x + 1] = sums[y * (size + 1) + x + 1] + row;
            }
        }
        var means = new double[size * size];
        for (var y = 0; y < size; y++)
        {
            int top = Math.Max(0, y - radius), bottom = Math.Min(size, y + radius + 1);
            for (var x = 0; x < size; x++)
            {
                int left = Math.Max(0, x - radius), right = Math.Min(size, x + radius + 1);
                means[y * size + x] = (sums[bottom * (size + 1) + right] - sums[top * (size + 1) + right]
                                       - sums[bottom * (size + 1) + left] + sums[top * (size + 1) + left])
                                      / ((bottom - top) * (right - left));
            }
        }
        return means;
    }

    private static SessionOptions Options() => new()
    {
        EnableCpuMemArena = false, // keeps the peak down
        EnableMemoryPattern = false,
        IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6),
        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
    };

    /// <param name="part">The part of the picture the model looks at, in the picture's pixels.</param>
    /// <param name="flip">Show it mirrored.</param>
    private static NamedOnnxValue Input(InferenceSession session, Bitmap source, RectangleF part, int size, bool flip, Func<byte[], float> white)
    {
        var input = new DenseTensor<float>([1, 3, size, size]);
        using var small = Resize(source, size, size, part);
        var pixels = Pixels(small);
        var scale = white(pixels);
        var values = input.Buffer.Span;
        var plane = size * size;
        for (var i = 0; i < plane; i++)
        {
            var from = flip ? i - i % size + (size - 1 - i % size) : i;
            values[i] = (pixels[from * 4 + 2] / scale - 0.485f) / 0.229f;
            values[plane + i] = (pixels[from * 4 + 1] / scale - 0.456f) / 0.224f;
            values[2 * plane + i] = (pixels[from * 4] / scale - 0.406f) / 0.225f;
        }
        return NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), input);
    }

    private static Bitmap Gray(float[] mask, int size)
    {
        var bytes = new byte[size * size * 4];
        for (var i = 0; i < mask.Length; i++)
        {
            bytes[i * 4] = bytes[i * 4 + 1] = bytes[i * 4 + 2] = (byte)(Math.Clamp(mask[i], 0, 1) * 255);
            bytes[i * 4 + 3] = 255;
        }
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        SetPixels(bitmap, bytes);
        return bitmap;
    }

    /// <param name="mask">At <see cref="ModelSize"/>, squeezed to a square as the models see pictures.</param>
    private static Bitmap Compose(Bitmap source, float[] mask)
    {
        using var small = Gray(mask, ModelSize);
        using var large = Resize(small, source.Width, source.Height);
        var alpha = Pixels(large);
        var pixels = Pixels(source);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = alpha[i] < 4 ? (byte)0 : alpha[i];
            pixels[i + 3] = a;
            if (a == 0)
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 0; // compresses to almost nothing
        }
        var result = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        SetPixels(result, pixels);
        return result;
    }

    private static byte[] Pixels(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var bytes = new byte[data.Stride * bitmap.Height];
        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        bitmap.UnlockBits(data);
        return bytes;
    }

    private static void SetPixels(Bitmap bitmap, byte[] bytes)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        bitmap.UnlockBits(data);
    }
}
