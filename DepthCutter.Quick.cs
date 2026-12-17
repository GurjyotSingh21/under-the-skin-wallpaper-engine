using System.Drawing.Imaging;
using System.Globalization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace UnderTheSkin;

// The quick model, and how a video's frames become one cut-out.
internal static partial class DepthCutter
{
    private static readonly RectangleF Whole = new(0, 0, 1, 1);

    /// <summary>
    /// U2-Net P sees 320 pixels and is often confidently wrong, so one look isn't trusted. It looks at the whole picture,
    /// then closely at whatever it found (which is where the detail comes from), mirrored each time, and once more at
    /// the picture with its real proportions. The cut-out is used only when those looks agree.
    /// </summary>
    private sealed class Quick : IDisposable
    {
        private const int WorkEdge = 1600; // every look is scaled from a copy this size, not from a 4K original

        // Measured on 46 wallpapers against the Refined model's masks: every clean result passed these, and of the
        // results that were wrong only one did.
        private const float MinPeak = 0.7f;
        private const float MaxHaze = 0.25f;       // share of the subject it is unsure about
        private const float MinMirror = 0.88f;     // the close look and its mirror image
        private const float MinProportion = 0.85f; // the close look and the look with real proportions
        private const float MinSmall = 0.95f;      // for a small subject, which only the close look can see

        private readonly SessionOptions _options = Options();
        private readonly InferenceSession _session;

        public Quick()
        {
            using var resource = typeof(DepthCutter).Assembly.GetManifestResourceStream("u2netp.onnx")
                                 ?? throw new InvalidOperationException("u2netp.onnx resource missing.");
            using var model = new MemoryStream();
            resource.CopyTo(model);
            _session = new InferenceSession(model.ToArray(), _options);
        }

        public void Dispose()
        {
            _session.Dispose();
            _options.Dispose();
        }

        /// <summary>What the model makes of one part of the picture: 320 × 320 values from 0 (background) to 1 (subject).</summary>
        /// <param name="part">As fractions of the picture.</param>
        private float[] Look(Bitmap source, RectangleF part, bool mirrored = false)
        {
            var pixels = new RectangleF(part.X * source.Width, part.Y * source.Height, part.Width * source.Width, part.Height * source.Height);
            // This model was trained on pictures scaled by their own brightest value. Its first output is the final mask.
            using var results = _session.Run([Input(_session, source, pixels, QuickSize, mirrored, p => Math.Max((byte)1, Brightest(p)))]);
            var map = results[0].AsEnumerable<float>().ToArray();
            if (mirrored)
            {
                for (var y = 0; y < QuickSize; y++)
                    Array.Reverse(map, y * QuickSize, QuickSize);
            }
            return map;
        }

        private float[] LookBothWays(Bitmap source, RectangleF part, out float agreement)
        {
            var (plain, mirrored) = (Look(source, part), Look(source, part, mirrored: true));
            agreement = Overlap(plain, mirrored);
            return Mean([plain, mirrored]);
        }

        /// <summary>The picture padded to a square, so the subject keeps its real proportions; mapped back onto the picture.</summary>
        /// <param name="bothWays">Also mirrored. A video's frames make up for that.</param>
        private float[] LookInProportion(Bitmap source, bool bothWays = true)
        {
            var side = Math.Max(source.Width, source.Height);
            using var square = new Bitmap(side, side, PixelFormat.Format32bppArgb);
            using (var tiny = Resize(source, 1, 1))
            using (var g = Graphics.FromImage(square))
            {
                g.Clear(tiny.GetPixel(0, 0));
                g.DrawImage(source, (side - source.Width) / 2, (side - source.Height) / 2, source.Width, source.Height);
            }
            var map = bothWays ? LookBothWays(square, Whole, out _) : Look(square, Whole);
            var inside = new RectangleF((side - source.Width) / 2f / side, (side - source.Height) / 2f / side, (float)source.Width / side, (float)source.Height / side);
            return Stretch(map, inside, QuickSize);
        }

        /// <summary>Null when the result isn't good enough to use; otherwise the mask at <see cref="ModelSize"/>.</summary>
        public float[]? Cut(Bitmap picture)
        {
            using var source = Smaller(picture, WorkEdge);
            var far = LookBothWays(source, Whole, out _);
            if (Frame(far) is not { } box)
            {
                Log.Write(string.Create(CultureInfo.InvariantCulture, $"Quick cut-out: nothing found (peak {far.Max():0.00})."));
                return null;
            }
            var near = LookBothWays(source, box, out var mirror);
            for (var n = 0; n < 3 && Wider(near, box) is { } wider; n++)
                (box, near) = (wider, LookBothWays(source, wider, out mirror));
            var found = Place(near, box, QuickSize);
            float peak = near.Max(), haze = Haze(near), proportion = Overlap(LookInProportion(source), found), whole = Overlap(far, found);

            var good = peak >= MinPeak && haze <= MaxHaze && mirror >= MinMirror &&
                       (proportion >= MinProportion || (proportion >= 0.8f && whole >= 0.9f && haze <= 0.2f));
            var again = -1f;
            if (!good && peak >= MinPeak && haze <= 0.2f && mirror >= MinSmall && box.Width * box.Height <= 0.3f && Frame(found) is { } closer)
            {
                // Too small for the other looks to see. Frame it once more from the close look: a real subject stays put.
                again = Overlap(found, Place(LookBothWays(source, closer, out _), closer, QuickSize));
                good = again >= 0.85f;
            }
            Log.Write(string.Create(CultureInfo.InvariantCulture,
                $"Quick cut-out: peak {peak:0.00}, haze {haze:0.00}, mirror {mirror:0.00}, proportion {proportion:0.00}, whole {whole:0.00}, again {again:0.00}, area {box.Width * box.Height:0.00}: {(good ? "used" : "declined")}."));
            return good ? Sharpen(picture, Place(near, box, ModelSize)) : null;
        }

        // ---- a video -----------------------------------------------------------------------------------------

        // The same checks for a video, where the frames stand in for the mirror images, plus how much the subject moves.
        private const float MinSteady = 0.86f;   // how well each frame's subject matches the average of them all
        private const float MinSteadiest = 0.72f; // and the frame that matches worst
        private const float MaxVideoHaze = 0.3f;  // a little more doubt is fine when a dozen frames say the same
        // The look with real proportions sees a small subject poorly, so here it only has to rule out a different
        // subject. On 28 test videos the cut-outs that looked right scored 0.60 or more; a hat without its wearer 0.35.
        private const float MinVideoProportion = 0.55f;

        /// <summary>One mask for all the frames, and the frame it fits best.</summary>
        public (int Exit, float[]? Mask, int Best) CutVideo(IReadOnlyList<string> files)
        {
            var frames = files.Select(file => LoadFrame(file, WorkEdge)).ToList();
            try
            {
                return CutVideo(files, frames);
            }
            finally
            {
                frames.ForEach(frame => frame.Dispose());
            }
        }

        private (int Exit, float[]? Mask, int Best) CutVideo(IReadOnlyList<string> files, List<Bitmap> frames)
        {
            // Where the subject is, from every third frame; then each frame is looked at closely there.
            var farMean = Mean(frames.Where((_, i) => i % 3 == 0).Select(frame => Look(frame, Whole)).ToList());
            if (Frame(farMean) is not { } box)
            {
                Log.Write(string.Create(CultureInfo.InvariantCulture, $"Quick video cut-out: nothing found (peak {farMean.Max():0.00})."));
                return (ExitTooRough, null, 0);
            }

            // Every frame is looked at through the same window, so the masks can be compared and averaged.
            var near = frames.Select(frame => Look(frame, box)).ToList();
            var mean = Mean(near);
            for (var n = 0; n < 2 && Wider(mean, box) is { } wider; n++)
            {
                box = wider;
                near = frames.Select(frame => Look(frame, box)).ToList();
                mean = Mean(near);
            }
            var steady = near.Select(map => Overlap(map, mean)).ToArray();
            var best = Array.IndexOf(steady, steady.Max());
            // Judged on a single frame: the average is soft wherever the subject moves, which isn't doubt.
            float peak = mean.Max(), haze = near.Select(Haze).Order().ElementAt(near.Count / 2);
            var spread = new[] { 0, frames.Count / 2, frames.Count - 1 };
            var agree = Overlap(Mean(spread.Select(i => LookInProportion(frames[i], bothWays: false)).ToList()), Place(Mean(spread.Select(i => near[i]).ToList()), box, QuickSize));

            var still = steady.Average() >= MinSteady && steady.Min() >= MinSteadiest;
            var clean = peak >= MinPeak && haze <= MaxVideoHaze && agree >= MinVideoProportion;
            // A subject it sees well enough in each frame, but in a different place each time, is the honest reason to give.
            var moves = !still && peak >= MinPeak && haze <= 0.45f;
            Log.Write(string.Create(CultureInfo.InvariantCulture,
                $"Quick video cut-out: peak {peak:0.00}, haze {haze:0.00}, steady {steady.Average():0.00} (least {steady.Min():0.00}), proportion {agree:0.00}, area {box.Width * box.Height:0.00}: {(moves ? "moves too much" : clean ? "used" : "declined")}."));
            if (moves)
                return (ExitMoving, null, best);
            if (!clean)
                return (ExitTooRough, null, best);

            using var poster = LoadFrame(files[best], MaxOutputEdge);
            return (ExitOk, Sharpen(poster, Place(mean, box, ModelSize)), best);
        }
    }

    // ---- one cut-out for a whole video -----------------------------------------------------------------------

    // Refined takes 15 to 45 seconds a frame, so it starts with two frames far apart and only looks at more when
    // those two differ.
    private const float RefinedSame = 0.93f;    // two frames this alike: the subject is still
    private const float RefinedSteady = 0.78f;  // below this, one cut-out can't fit the whole loop

    private static int RunVideo(string folder, string output, string model)
    {
        var frames = Directory.GetFiles(folder, "frame-*.jpg").Order(StringComparer.Ordinal).ToArray();
        if (frames.Length < 3)
            return ExitUnreadable;

        float[]? mask;
        int best;
        if (model == QuickModel)
        {
            using var quick = new Quick();
            (var exit, mask, best) = quick.CutVideo(frames);
            if (mask is null)
                return exit;
        }
        else
        {
            // Early and late first, then the middle, then the ends.
            var order = new[] { frames.Length / 6, frames.Length - 1 - frames.Length / 6, frames.Length / 2, 0, frames.Length - 1 }.Distinct().ToArray();
            using var refined = new Refined(model);
            var masks = new List<float[]>();
            float[] Add(int most)
            {
                while (masks.Count < Math.Min(most, order.Length))
                {
                    File.WriteAllText(StepFile(output), $"{masks.Count + 1} {(masks.Count < 2 ? 2 : Math.Min(5, order.Length))}");
                    using var frame = LoadFrame(frames[order[masks.Count]], MaxOutputEdge);
                    masks.Add(refined.Infer(frame));
                }
                return Mean(masks);
            }

            mask = Add(2);
            var alike = Overlap(masks[0], masks[1]);
            if (alike < RefinedSame)
                mask = Add(5);
            var steady = masks.Select(m => Overlap(m, mask)).ToArray();
            Log.Write(string.Create(CultureInfo.InvariantCulture,
                $"Refined video cut-out: first two frames {alike:0.00} alike, {masks.Count} frames, steady {steady.Average():0.00} (least {steady.Min():0.00})."));
            if (steady.Average() < RefinedSteady)
                return mask.Average() < 0.004f ? ExitNoSubject : ExitMoving;
            best = order[Array.IndexOf(steady, steady.Max())];
        }

        using var poster = LoadFrame(frames[best], MaxOutputEdge);
        var result = Finish(poster, mask, output, $"video frame {best + 1} of {frames.Length}");
        if (result == ExitOk)
            File.Copy(frames[best], StillFor(output), overwrite: true);
        return result;
    }

    private static Bitmap LoadFrame(string path, int edge)
    {
        using var stream = File.OpenRead(path);
        using var image = Image.FromStream(stream);
        return Smaller(image, edge);
    }

    /// <summary>A copy no longer than this on its longer edge.</summary>
    private static Bitmap Smaller(Image image, int edge)
    {
        var scale = Math.Min(1.0, (double)edge / Math.Max(image.Width, image.Height));
        return Resize(image, Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)));
    }

    // ---- masks as numbers ------------------------------------------------------------------------------------

    private static byte Brightest(byte[] pixels)
    {
        byte brightest = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            brightest = Math.Max(brightest, Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])));
        return brightest;
    }

    private static float[] Mean(IReadOnlyList<float[]> maps)
    {
        var mean = new float[maps[0].Length];
        foreach (var map in maps)
        {
            for (var i = 0; i < mean.Length; i++)
                mean[i] += map[i] / maps.Count;
        }
        return mean;
    }

    /// <summary>How alike two masks are: 1 when identical, 0 when they share nothing.</summary>
    private static float Overlap(float[] a, float[] b)
    {
        double shared = 0, either = 0;
        for (var i = 0; i < a.Length; i++)
        {
            shared += Math.Min(a[i], b[i]);
            either += Math.Max(a[i], b[i]);
        }
        return (float)(shared / Math.Max(either, 1e-3));
    }

    /// <summary>Share of the subject the model is unsure about.</summary>
    private static float Haze(float[] map) =>
        map.Count(v => v is > 0.15f and < 0.85f) / (float)Math.Max(1, map.Count(v => v > 0.15f));

    /// <summary>
    /// A window around what was found, as fractions of the picture, with some room to spare. Small stray patches
    /// don't count: only the heaviest one and any at least a fifth as heavy.
    /// </summary>
    private static RectangleF? Frame(float[] map)
    {
        const int size = QuickSize;
        var label = new int[map.Length];
        var weights = new List<double> { 0 };
        var boxes = new List<(int Left, int Top, int Right, int Bottom, int Count)> { default };
        var queue = new Queue<int>();
        for (var start = 0; start < map.Length; start++)
        {
            if (map[start] <= 0.3f || label[start] != 0)
                continue;
            var id = weights.Count;
            double weight = 0;
            var (left, top, right, bottom, count) = (size, size, 0, 0, 0);
            label[start] = id;
            queue.Enqueue(start);
            while (queue.TryDequeue(out var at))
            {
                int x = at % size, y = at / size;
                weight += map[at];
                count++;
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x + 1), Math.Max(bottom, y + 1));
                foreach (var next in new[] { x > 0 ? at - 1 : -1, x < size - 1 ? at + 1 : -1, y > 0 ? at - size : -1, y < size - 1 ? at + size : -1 })
                {
                    if (next >= 0 && label[next] == 0 && map[next] > 0.3f)
                    {
                        label[next] = id;
                        queue.Enqueue(next);
                    }
                }
            }
            weights.Add(weight);
            boxes.Add((left, top, right, bottom, count));
        }

        var kept = boxes.Where((_, id) => id > 0 && weights[id] >= 0.2 * weights.Max()).ToList();
        if (kept.Sum(b => b.Count) < 20)
            return null;
        float x0 = kept.Min(b => b.Left) / (float)size, x1 = kept.Max(b => b.Right) / (float)size;
        float y0 = kept.Min(b => b.Top) / (float)size, y1 = kept.Max(b => b.Bottom) / (float)size;
        float roomX = (x1 - x0) * 0.12f, roomY = (y1 - y0) * 0.12f;
        (x0, x1, y0, y1) = (Math.Max(0, x0 - roomX), Math.Min(1, x1 + roomX), Math.Max(0, y0 - roomY), Math.Min(1, y1 + roomY));
        return new RectangleF(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// A wider window when the subject runs into the side of this one (and that side isn't the picture's own edge).
    /// Otherwise the cut-out would end there in a straight line, with the clock showing through the rest of the subject.
    /// </summary>
    private static RectangleF? Wider(float[] look, RectangleF window)
    {
        const int size = QuickSize, strip = 3;
        bool Touches(Func<int, int, float> at)
        {
            var subject = 0;
            for (var along = 0; along < size; along++)
            {
                for (var deep = 0; deep < strip; deep++)
                    subject += at(along, deep) > 0.5f ? 1 : 0;
            }
            return subject > size * strip / 12; // more than a twelfth of that side
        }
        float left = window.Left, top = window.Top, right = window.Right, bottom = window.Bottom;
        const float step = 0.2f, edge = 0.005f;
        if (left > edge && Touches((a, d) => look[a * size + d])) left = Math.Max(0, left - step);
        if (right < 1 - edge && Touches((a, d) => look[a * size + size - 1 - d])) right = Math.Min(1, right + step);
        if (top > edge && Touches((a, d) => look[d * size + a])) top = Math.Max(0, top - step);
        if (bottom < 1 - edge && Touches((a, d) => look[(size - 1 - d) * size + a])) bottom = Math.Min(1, bottom + step);
        var wider = RectangleF.FromLTRB(left, top, right, bottom);
        return wider == window ? null : wider;
    }

    /// <summary>A close look put back where it belongs in the whole picture; everything outside the window is background.</summary>
    private static float[] Place(float[] look, RectangleF window, int size)
    {
        var placed = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            var v = ((y + 0.5f) / size - window.Y) / window.Height;
            if (v is < 0 or > 1)
                continue;
            for (var x = 0; x < size; x++)
            {
                var u = ((x + 0.5f) / size - window.X) / window.Width;
                if (u is >= 0 and <= 1)
                    placed[y * size + x] = Sample(look, u, v);
            }
        }
        return placed;
    }

    /// <summary>The opposite of <see cref="Place"/>: one part of a map, enlarged to fill the square.</summary>
    private static float[] Stretch(float[] map, RectangleF part, int size)
    {
        var result = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
                result[y * size + x] = Sample(map, part.X + (x + 0.5f) / size * part.Width, part.Y + (y + 0.5f) / size * part.Height);
        }
        return result;
    }

    /// <summary>The value at a point of a 320 × 320 map, blended from its four neighbours.</summary>
    private static float Sample(float[] map, float u, float v)
    {
        const int size = QuickSize;
        float x = Math.Clamp(u * size - 0.5f, 0, size - 1), y = Math.Clamp(v * size - 0.5f, 0, size - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, size - 1), y1 = Math.Min(y0 + 1, size - 1);
        float fx = x - x0, fy = y - y0;
        return (map[y0 * size + x0] * (1 - fx) + map[y0 * size + x1] * fx) * (1 - fy) + (map[y1 * size + x0] * (1 - fx) + map[y1 * size + x1] * fx) * fy;
    }
}
