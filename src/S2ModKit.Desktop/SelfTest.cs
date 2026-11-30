using System.Text.Json;
using S2ModKit.Adapters.Preview;
using S2ModKit.Application;
using S2ModKit.Infrastructure;

namespace S2ModKit.Desktop;

/// <summary>
/// Preview measurements: frame rate per second of live rendering in the window, the open time,
/// and two captures of the same pose (plain, then the largest part highlighted) to show that a part can be highlighted.
/// Writes &lt;prefix&gt;.json, &lt;prefix&gt;-plain.png and &lt;prefix&gt;-highlight.png, then asks the window to close.
/// </summary>
internal sealed class SelfTest(string prefix, PreviewControl preview, Action close)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly List<double> fps = [];
    private readonly List<string> sizes = [];
    private readonly List<double> longest = [];
    private double previous, longestNow;
    private int frames;
    private double second = 1;
    private int stage;
    private int hiddenPart = -1;
    private int? pickedAtCentre, pickedAfterHide;
    private string? sampleInfo;
    private string? shapeInfo;
    private double openSeconds;
    private readonly List<double> materialRecolorMs = [];
    private object? sharedTexturePaint;
    private string? error;
    public IReadOnlyList<string>? SwitchSequence { get; set; }
    public Action<string, bool>? SwitchModel { get; set; }
    private readonly List<object> switches = [];
    private readonly List<WeakReference<PreviewSession>> switchSessions = [];
    private byte[]? firstSwitchPixels;
    private long switchStarted;
    private bool switchReady;

    // S2MODKIT_SELFTEST_EFFECTS: effects (.vpcf paths, ';'-separated) to play one after another after the model captures
    private readonly string[] effects = (Environment.GetEnvironmentVariable("S2MODKIT_SELFTEST_EFFECTS") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private readonly List<string> effectInfo = [];

    /// <summary>The preview archive for an effect (as the Effects tab builds it).</summary>
    public Func<string, byte[]?>? Overlay { get; set; }
    private int effectIndex = -1;
    private double effectAt;

    /// <summary>The ability buttons of the preview, for the record.</summary>
    public Func<IReadOnlyList<(int Slot, string Name, IReadOnlyList<string> Clips)>>? Abilities { get; set; }

    public void Opened(PreviewSession? session, TimeSpan elapsed, string? failure)
    {
        openSeconds = elapsed.TotalSeconds;
        switchReady = true;
        error = failure;
        if (session is null)
        {
            Write(null, 0, 0);
        }
    }

    public void Step(PreviewSession session, PreviewView view, int width, int height, double now)
    {
        if (SwitchSequence is { } models)
        {
            if (switchReady)
            {
                switchReady = false;
                var index = switches.Count;
                var reused = switchSessions.FindIndex(reference => reference.TryGetTarget(out var old) && old == session);
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                var untilFrame = System.Diagnostics.Stopwatch.GetElapsedTime(switchStarted).TotalMilliseconds;
                double? difference = null;
                if (index == 0 || models[index - 1] == models[^1])
                {
                    session.SetTime(0);
                    var pixels = session.Capture(view, 320, 320).Rgba;
                    if (firstSwitchPixels is null)
                    {
                        firstSwitchPixels = pixels;
                    }
                    else
                    {
                        difference = MeanRgbDifference(firstSwitchPixels, pixels);
                    }
                }
                switches.Add(new
                {
                    openSeconds,
                    firstFrameMs = index == 0 ? (double?)null : untilFrame,
                    reused,
                    privateMiB = process.PrivateMemorySize64 / 1048576,
                    parts = session.Parts.Count,
                    hidden = session.HiddenParts.Count,
                    restoredRgbDifference = difference
                });
                switchSessions.Add(new(session));
                if (index == 0)
                {
                    session.SetPartHidden(0, true);
                    session.SetPartColor(0, new ColorAdjustment(Brightness: 0.3f));
                }
                if (index < models.Count)
                {
                    switchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    SwitchModel!(models[index], index == models.Count - 1);
                }
                else
                {
                    Write(session, width, height);
                }
            }

            return;
        }
        frames++;
        longestNow = Math.Max(longestNow, now - previous);
        previous = now;
        if (now >= second)
        {
            fps.Add(frames);
            longest.Add(Math.Round(longestNow * 1000));
            longestNow = 0;
            sizes.Add($"{width}x{height}");
            frames = 0;
            second += 1;
        }

        if (stage == 0 && now > 3)
        {
            preview.Playing = false;                               // same pose for both captures
            if (Environment.GetEnvironmentVariable("S2MODKIT_SELFTEST_SHARED_PAINT") == "1")
            {
                stage = 3;
                MeasureSharedPaint(session, view, width, height);
                Write(session, width, height);
                return;
            }

            File.WriteAllBytes(prefix + "-plain.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
            hiddenPart = session.Parts.Select((part, index) => (part.Indices, index)).Max().index;
            preview.Highlight = hiddenPart;
            stage = 1;
        }
        else if (stage == 1 && now > 4)
        {
            File.WriteAllBytes(prefix + "-highlight.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
            session.HighlightPart = -1;                                          // the control clears it only at the next frame: the captures below need it off
            pickedAtCentre = session.PickPart(width / 2f, height / 2f, width, height);   // the frame just drawn at this size
            session.SetPartHidden(hiddenPart, true);
            File.WriteAllBytes(prefix + "-hidden.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
            pickedAfterHide = session.PickPart(width / 2f, height / 2f, width, height);
            session.SetPartHidden(hiddenPart, false);
            session.SetPartColor(hiddenPart, new S2ModKit.Application.ColorAdjustment(Colorize: new S2ModKit.Application.RgbColor(0.8f, 0.1f, 0.15f), Brightness: 1.4f));
            File.WriteAllBytes(prefix + "-recolor.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
            if (session.SamplePartColor(width * 0.54f, height * 0.40f, width, height) is { } sampled)   // clothes painted on the same mesh: limit to one colour
            {
                session.SetPartColorRange(sampled.Part, sampled.Color, 0.12f);
                sampleInfo = $"part {sampled.Part} colour {sampled.Color}; mask {(session.PartColorMask(sampled.Part) is { } m ? $"{m.Mask.Count(v => v > 0.99f)} full, {m.Mask.Count(v => v > 0 && v <= 0.99f)} partial of {m.Mask.Length}" : "none")}";
                session.SetPartColor(sampled.Part, new S2ModKit.Application.ColorAdjustment(Colorize: new S2ModKit.Application.RgbColor(0.8f, 0.1f, 0.15f), Brightness: 1.4f));
                File.WriteAllBytes(prefix + "-range.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                session.SetPartColorRange(sampled.Part, null, 0);
                session.SetPartColor(sampled.Part, null);
            }

            session.SetPartColor(hiddenPart, null);
            if (Environment.GetEnvironmentVariable("S2MODKIT_SELFTEST_MATERIAL") is { Length: > 0 } wanted
                && Enumerable.Range(0, session.Parts.Count).FirstOrDefault(part => session.Parts[part].Material.Contains(wanted, StringComparison.OrdinalIgnoreCase), -1) is var materialPart and >= 0)
            {
                // a part found by its material, painted yellow: its material colours (glow, outline) follow
                session.SetPartColor(materialPart, new S2ModKit.Application.ColorAdjustment(Colorize: new S2ModKit.Application.RgbColor(0.95f, 0.8f, 0.2f)));
                File.WriteAllBytes(prefix + "-material.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                for (var step = 1; step <= 5; step++)
                {
                    var start = System.Diagnostics.Stopwatch.GetTimestamp();
                    session.SetPartColor(materialPart, new S2ModKit.Application.ColorAdjustment(HueShiftDegrees: step * 20));
                    materialRecolorMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                session.SetPartColor(materialPart, null);
                File.WriteAllBytes(prefix + "-material-reset.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
            }

            if (Environment.GetEnvironmentVariable("S2MODKIT_SELFTEST_SHINE") is { Length: > 0 } shiny)
            {
                // parts found by their material at full shine (roughness lowered): they should reflect like latex or metal
                var shineParts = Enumerable.Range(0, session.Parts.Count).Where(part => session.Parts[part].Material.Contains(shiny, StringComparison.OrdinalIgnoreCase)).ToArray();
                File.WriteAllBytes(prefix + "-shine-before.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                foreach (var part in shineParts)
                {
                    session.PrepareShine(part);
                    session.SetPartShine(part, 1f);
                }

                File.WriteAllBytes(prefix + "-shine.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                foreach (var part in shineParts)
                {
                    session.SetPartShine(part, null);
                }

                shapeInfo = $"shine on parts {string.Join(", ", shineParts)} ({string.Join(", ", shineParts.Select(part => session.PartNormalTexture(part)).Distinct())}); ";
            }

            var shaped = Enumerable.Range(0, session.Parts.Count).Where(part => session.PartShapeRefusal(part) is null)
                .OrderByDescending(part => session.Parts[part].Indices).Cast<int?>().FirstOrDefault();
            if (shaped is { } shapedPart)                                   // a whole-part shape change: bigger, raised and turned
            {
                var refusal = session.SetPartShape(shapedPart, new S2ModKit.Application.PartShape(new System.Numerics.Vector3(1.6f, 1.6f, 1.6f),
                    new System.Numerics.Vector3(0, 0, 25), new System.Numerics.Vector3(0, 0, 6)));
                File.WriteAllBytes(prefix + "-shape.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                session.SetPartShape(shapedPart, null);
                File.WriteAllBytes(prefix + "-shape-reset.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                shapeInfo += $"part {shapedPart} ({session.Parts[shapedPart].Material}): {refusal ?? "reshaped"}";
            }
            else
            {
                shapeInfo += "no part can be reshaped in the preview: " + string.Join("; ", Enumerable.Range(0, session.Parts.Count).Select(part => session.PartShapeRefusal(part)).Distinct());
            }

            preview.Highlight = -1;
            preview.Playing = true;
            preview.ForcedSize = (1920, 1080);                     // the pass criterion's size, whatever the window
            if (effects.Length > 0)
            {
                effectIndex = 0;
                effectAt = now;
                session.SetOverlay(Overlay?.Invoke(effects[0]));
                if (session.ShowEffect(effects[0]) is { } refusal)
                {
                    effectInfo.Add($"{effects[0]}: {refusal}");
                }
            }

            stage = 2;
        }
        else if (stage == 2 && effectIndex >= 0 && effectIndex < effects.Length && now - effectAt > 1.3)
        {
            if (session.Effect is not null)
            {
                File.WriteAllBytes($"{prefix}-effect{effectIndex}.png", new PngPreviewImageEncoder().EncodePng(session.Capture(view, width, height)));
                effectInfo.Add($"{effects[effectIndex]}: {session.EffectError ?? "drawn"}");
            }
            else if (session.EffectError is { } stopped)
            {
                effectInfo.Add($"{effects[effectIndex]}: {stopped}");
            }

            effectIndex++;
            effectAt = now;
            if (effectIndex < effects.Length)
            {
                session.SetOverlay(Overlay?.Invoke(effects[effectIndex]));
            }

            if (effectIndex < effects.Length && session.ShowEffect(effects[effectIndex]) is { } refusal)
            {
                effectInfo.Add($"{effects[effectIndex]}: {refusal}");
            }
            else if (effectIndex >= effects.Length)
            {
                session.ShowEffect(null);
            }
        }
        else if (stage == 2 && now > 9 + (effects.Length * 1.4))
        {
            stage = 3;
            Write(session, width, height);
        }
    }

    private void MeasureSharedPaint(PreviewSession session, PreviewView view, int width, int height)
    {
        var group = Enumerable.Range(0, session.Parts.Count).Where(i => session.PartColorTexture(i) is not null)
            .GroupBy(session.PartColorTexture, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 2)
            .OrderByDescending(g => g.Count()).FirstOrDefault();
        if (group is null)
        {
            return;
        }

        var parts = group.Take(8).ToArray();
        var reset = parts.Select(i => new KeyValuePair<int, ColorAdjustment?>(i, null)).ToArray();
        var singleMs = new List<double>();
        var batchMs = new List<double>();
        session.HighlightPart = -1;
        var equal = true;
        var resetEqual = true;
        double paintDifference = 0, resetDifference = 0, repeatDifference = 0, paintSignal = 0;
        var visible = false;
        var original = session.Capture(view, width, height).Rgba;
        for (var step = 0; step <= 5; step++)
        {
            var edits = parts.Select((i, n) => new KeyValuePair<int, ColorAdjustment?>(i,
                new ColorAdjustment(HueShiftDegrees: (step + n + 1) * 23, Brightness: 0.6f))).ToArray();
            byte[]? first = null;
            byte[]? firstReset = null;
            for (var pass = 0; pass < 2; pass++)
            {
                var batch = (step + pass) % 2 == 0;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                if (batch)
                {
                    session.SetPartColors(edits);
                }
                else
                {
                    foreach (var (part, change) in edits)
                    {
                        session.SetPartColor(part, change);
                    }
                }

                if (step > 0)
                {
                    (batch ? batchMs : singleMs).Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }

                var pixels = session.Capture(view, width, height).Rgba;
                repeatDifference = Math.Max(repeatDifference, MeanRgbDifference(pixels, session.Capture(view, width, height).Rgba));
                paintSignal = Math.Max(paintSignal, MeanRgbDifference(pixels, original));
                visible |= !pixels.AsSpan().SequenceEqual(original);
                if (first is not null)
                {
                    equal &= first.AsSpan().SequenceEqual(pixels);
                    paintDifference = Math.Max(paintDifference, MeanRgbDifference(first, pixels));
                }

                first = pixels;
                if (batch)
                {
                    session.SetPartColors(reset);
                }
                else
                {
                    foreach (var (part, change) in reset)
                    {
                        session.SetPartColor(part, change);
                    }
                }

                var restored = session.Capture(view, width, height).Rgba;
                if (firstReset is not null)
                {
                    resetEqual &= firstReset.AsSpan().SequenceEqual(restored);
                    resetDifference = Math.Max(resetDifference, MeanRgbDifference(firstReset, restored));
                }
                firstReset = restored;
            }
        }

        sharedTexturePaint = new
        {
            texture = group.Key,
            parts,
            singleMs,
            batchMs,
            pixelsMatch = equal,
            resetPixelsMatch = resetEqual,
            visible,
            paintDifference,
            resetDifference,
            repeatDifference,
            paintSignal
        };
    }

    private static double MeanRgbDifference(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
        }

        return sum / (a.Length * 0.75);
    }

    private void Write(PreviewSession? session, int width, int height)
    {
        var record = new
        {
            operation = "desktop_renderer_spike@1",
            gl = preview.GlInfo,
            rendersOnUiThread = preview.RendersOnUiThread,
            renderer = session is null ? null : PreviewSession.RendererName,
            openSeconds,
            error,
            width,
            height,
            framesPerSecond = fps,
            materialRecolorMs,
            sharedTexturePaint,
            switches,
            frameSizes = sizes,
            longestFrameMs = longest,
            parts = session?.Parts.Count,
            hiddenPart,
            pickedAtCentre,
            pickedAfterHide,
            sampleInfo,
            shapeInfo,
            effects = effectInfo,
            animations = session?.Animations.Count,
            animationNames = session?.Animations.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            abilities = Abilities?.Invoke().Select(item => new { item.Slot, item.Name, item.Clips }).ToArray(),
        };
        File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(record, Indented));
        close();
    }
}
