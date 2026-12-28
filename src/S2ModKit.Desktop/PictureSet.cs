using System.Text.Json;
using System.Text.Json.Serialization;
using S2ModKit.Adapters.Source2;
using S2ModKit.Application;
using SteamDatabase.ValvePak;

namespace S2ModKit.Desktop;

internal sealed record PictureRegion(string Id, string Name, int X, int Y, int Width, int Height)
{
    public void Copy(PreviewImage atlas, PreviewImage tile, bool insert)
    {
        if (Width != tile.Width || Height != tile.Height || X < 0 || Y < 0 || Width <= 0 || Height <= 0 ||
            X > atlas.Width - Width || Y > atlas.Height - Height)
        {
            throw new InvalidDataException($"Invalid picture area for {Name}.");
        }

        for (var y = 0; y < Height; y++)
        {
            var row = atlas.Rgba.AsSpan(((Y + y) * atlas.Width + X) * 4, Width * 4);
            var pixels = tile.Rgba.AsSpan(y * Width * 4, Width * 4);
            if (insert)
            {
                pixels.CopyTo(row);
            }
            else
            {
                row.CopyTo(pixels);
            }
        }
    }
}

internal sealed record PictureAtlas(string Path, string Sha256, List<PictureRegion> Regions);
internal sealed record PictureSlot(string Id, string Name, PreviewImage Original, bool Animated = false);
internal sealed record PictureChoice(string Id, PictureSource[] Sources, PictureFit Fit = PictureFit.Fill, bool Enabled = true,
    bool Shared = false, float Glow = 0.5f, float Speed = 1f);
internal sealed record PictureSet(string Name, string? Hero, PictureChoice[] Choices)
{
    public string Schema { get; } = "picture-recipe@2";

    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<PictureFit>() },
    };

    internal PictureChoice[] Selected()
    {
        var selected = Choices.Where(c => c.Enabled).ToArray();
        if (selected.Length == 0 || Choices.DistinctBy(c => c.Id).Count() != Choices.Length ||
            selected.Any(c => c.Sources.Length is < 1 or > 2 || !Enum.IsDefined(c.Fit)))
        {
            throw new InvalidDataException("Choose at least one destination and assign one or two images to each selected row.");
        }

        return selected;
    }

    internal static PictureSet Load(string folder, IReadOnlyList<string> available)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "recipe.json")));
        var root = doc.RootElement;
        string Local(string file)
        {
            if (string.IsNullOrWhiteSpace(file) || Path.GetFileName(file) != file || file.Contains(':') || file is "." or "..")
            {
                throw new InvalidDataException("Invalid picture filename.");
            }

            return Path.Combine(folder, file);
        }

        if (root.GetProperty("schema").GetString() == "picture-recipe@1")
        {
            var sources = root.GetProperty("sources").EnumerateArray().Select(s => new PictureSource(
                Local(s.GetProperty("file").GetString()!), s.GetProperty("brightness").GetSingle(),
                s.TryGetProperty("sha256", out var hash) ? hash.GetString() : null,
                s.TryGetProperty("original", out var original) ? original.GetString() : null)).ToArray();
            var ids = root.GetProperty("painting").GetString() is string painting ? [painting] :
                root.GetProperty("heroKinds").EnumerateArray().Select(k => k.GetString()!).ToArray();
            return new PictureSet(root.GetProperty("name").GetString()!, root.GetProperty("hero").GetString(),
                [.. (ids.Length == 0 ? available : ids).Select(id => new PictureChoice(id, sources,
                    root.GetProperty("fit").GetString() == "Fill" ? PictureFit.Fill : PictureFit.Whole,
                    Shared: true, Glow: root.GetProperty("glow").GetSingle(), Speed: root.GetProperty("speed").GetSingle()))]);
        }

        var set = root.Deserialize<PictureSet>(Options);
        if (set?.Choices is null || root.GetProperty("schema").GetString() != set.Schema ||
            set.Choices.Any(c => c?.Sources is null || c.Id is null || c.Sources.Any(s => s?.File is null)))
        {
            throw new InvalidDataException("Unknown or incomplete picture recipe.");
        }

        return set with
        {
            Choices = [.. set.Choices.Select(c => c with
        {
            Sources = [.. c.Sources.Select(s => s with { File = Local(s.File) })],
        })]
        };
    }
}

internal sealed partial class PictureModBuilder
{
    private static PreviewImage Original(byte[] data, string path)
    {
        var image = InPlaceTexture.ReadStored(data, path);
        return new PreviewImage(image.Width, image.Height, image.Rgba);
    }

    private static PreviewImage AtlasImage(byte[] bytes, PictureAtlas atlas)
    {
        if (!Hash(bytes).Equals(atlas.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("This painting layout changed. Update the picture catalogue.");
        }

        return Original(bytes, atlas.Path);
    }

    public List<PictureSlot> Slots(Hero? hero)
    {
        using var package = new Package();
        package.Read(Game);
        var slots = new List<PictureSlot>();
        if (hero is not null)
        {
            foreach (var (kind, path) in FindHeroPictures(package, hero).DistinctBy(x => x.Kind.Id))
            {
                slots.Add(new(kind.Id, kind.Name, Original(Read(package, path), path)));
            }

            return slots;
        }

        foreach (var painting in targets.Paintings)
        {
            var image = Original(Read(package, painting.ColorTexture), painting.ColorTexture);
            slots.Add(new(painting.Id, painting.Name, PictureComposer.Resize(image, (int)(460 * painting.Aspect), 460), true));
        }

        foreach (var atlas in targets.Atlases)
        {
            if (package.FindEntry(atlas.Path) is null)
            {
                continue;
            }

            var bytes = Read(package, atlas.Path);
            if (!Hash(bytes).Equals(atlas.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var original = Original(bytes, atlas.Path);
            foreach (var region in atlas.Regions)
            {
                var tile = new PreviewImage(region.Width, region.Height, new byte[region.Width * region.Height * 4]);
                region.Copy(original, tile, false);
                slots.Add(new(region.Id, region.Name, tile));
            }
        }

        return slots;
    }

    public async Task<PictureBuild> BuildSetAsync(PictureSet set, CancellationToken token = default)
    {
        var selected = set.Selected();
        var folder = Path.Combine(settings.Data, "picture-mods", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Slug(set.Name)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var copies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>();
        foreach (var source in set.Choices.SelectMany(c => c.Sources).DistinctBy(s => s.File, StringComparer.OrdinalIgnoreCase))
        {
            var bytes = await File.ReadAllBytesAsync(source.File, token).ConfigureAwait(false);
            var hash = Hash(bytes);
            var file = hashes.FirstOrDefault(pair => pair.Value == hash).Key ??
                $"image-{hashes.Count + 1}{Path.GetExtension(source.File).ToLowerInvariant()}";
            if (hashes.TryAdd(file, hash))
            {
                await File.WriteAllBytesAsync(Path.Combine(folder, file), bytes, token).ConfigureAwait(false);
            }

            copies.Add(source.File, file);
        }

        PictureSource Snapshot(PictureSource source)
        {
            var file = copies[source.File];
            var hash = hashes[file];
            if (source.Sha256 is not null && !string.Equals(hash, source.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Saved image '{source.Label}' changed. Replace it to confirm the new image.");
            }

            return source with { File = file, Sha256 = hash, OriginalName = source.Label };
        }

        var saved = set with
        {
            Choices = [.. set.Choices.Select(c => c with { Sources = [.. c.Sources.Select(Snapshot)] })]
        };
        var cache = new Dictionary<(string, bool), IReadOnlyList<PictureFrame>>();
        IReadOnlyList<PictureLayer> Decode(PictureChoice choice, bool animated = false) => [.. choice.Sources.Select(s =>
        {
            var key = (copies[s.File], animated);
            if (!cache.TryGetValue(key, out var frames))
            {
                cache[key] = frames = PictureFrames.Read(Path.Combine(folder, key.Item1), !animated);
            }

            return new PictureLayer(frames, s.Brightness);
        })];

        var entries = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
        var inputs = new Dictionary<string, string>();
        var labels = new List<string>();
        using var game = new Package();
        game.Read(Game);
        byte[] Input(string path)
        {
            var bytes = Read(game, path);
            inputs[path] = Hash(bytes);
            return bytes;
        }

        if (set.Hero is string heroName)
        {
            var hero = Hero.Catalogue.FirstOrDefault(h => h.Name == heroName) ?? throw new InvalidDataException("Unknown hero.");
            var files = FindHeroPictures(game, hero);
            foreach (var choice in selected)
            {
                var matches = files.Where(f => f.Kind.Id == choice.Id).ToArray();
                if (matches.Length == 0)
                {
                    throw new InvalidDataException($"Missing hero picture: {choice.Id}.");
                }

                labels.Add(matches[0].Kind.Name);
                foreach (var (_, path) in matches)
                {
                    var bytes = Input(path);
                    var size = Original(bytes, path);
                    var image = PictureComposer.Compose(Decode(choice), size.Width, size.Height, choice.Fit, 1).Frames[0];
                    entries.Add(path, InPlaceTexture.Write(bytes, path, size.Width, size.Height, image.Rgba));
                }
            }
        }
        else
        {
            foreach (var painting in targets.Paintings)
            {
                if (selected.FirstOrDefault(c => c.Id == painting.Id) is not { } choice)
                {
                    continue;
                }

                var layers = Decode(choice, true);
                var count = PictureComposer.FrameCount(layers, MaxFrames);
                Input(painting.Material);
                Input(count == 1 ? painting.ColorTexture : targets.TemplateFor(count)?.Path ?? throw new InvalidDataException("Too many frames."));
                labels.Add(BuildPainting(game, painting, layers, new PictureRequest(set.Name, painting.Id, null, choice.Sources,
                    choice.Fit, choice.Glow, choice.Speed, []), entries));
            }

            foreach (var atlas in targets.Atlases)
            {
                var changes = atlas.Regions.Join(selected, r => r.Id, c => c.Id, (r, c) => (Region: r, Choice: c)).ToArray();
                if (changes.Length == 0)
                {
                    continue;
                }

                var bytes = Input(atlas.Path);
                var image = AtlasImage(bytes, atlas);
                foreach (var (region, choice) in changes)
                {
                    var tile = PictureComposer.Compose(Decode(choice), region.Width, region.Height, choice.Fit, 1).Frames[0];
                    region.Copy(image, tile, true);
                    labels.Add(region.Name);
                }

                entries.Add(atlas.Path, InPlaceTexture.WriteRegions(bytes, atlas.Path, image.Width, image.Height, image.Rgba,
                    [.. changes.Select(x => (x.Region.X, x.Region.Y, x.Region.Width, x.Region.Height))]));
            }

            if (labels.Count != selected.Length)
            {
                throw new InvalidDataException("One or more painting targets are unavailable.");
            }
        }

        var picture = Path.Combine(folder, "picture.png");
        var first = PictureComposer.Compose(Decode(selected[0]), 512, 512, PictureFit.Fill, 1).Frames[0];
        await File.WriteAllBytesAsync(picture, new S2ModKit.Infrastructure.PngPreviewImageEncoder().EncodePng(first), token).ConfigureAwait(false);
        var output = Path.Combine(folder, Slug(set.Name) + "_dir.vpk");
        await S2ModKit.Adapters.Vpk.CompactVpkArchiveIO.WriteAsync(output, entries, token).ConfigureAwait(false);
        using var check = new Package();
        check.Read(output);
        if (check.Entries!.Values.Sum(v => v.Count) != entries.Count || entries.Any(e => !Read(check, e.Key).AsSpan().SequenceEqual(e.Value.Span)))
        {
            throw new InvalidDataException("The saved package does not match the requested pictures.");
        }

        var edit = new
        {
            operation = "set_pictures@2",
            built = DateTime.UtcNow,
            sources = hashes,
            inputs,
            outputs = entries.Select(e => new { path = e.Key, size = e.Value.Length, sha256 = Hash(e.Value.Span) })
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "edit.json"), JsonSerializer.Serialize(edit, Indented), token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, "recipe.json"), JsonSerializer.Serialize(saved, PictureSet.Options), token).ConfigureAwait(false);
        return new PictureBuild(output, picture, [.. entries.Keys.Order(StringComparer.Ordinal)], $"{labels.Count} pictures ({string.Join(", ", labels)}), {entries.Count} files");
    }
}
