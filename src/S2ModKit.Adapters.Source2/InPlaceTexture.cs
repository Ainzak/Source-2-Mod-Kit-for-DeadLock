using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using System.Diagnostics.Tracing;
using S2ModKit.Domain;
using SkiaSharp;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;

namespace S2ModKit.Adapters.Source2;

/// <summary>
/// Writes new pixels into a compiled texture without the Source 2 compiler. The header and every block stay as
/// they are; only the pixel data after them is replaced: each mip level is re-encoded in the texture's own format from
/// box-downsampled RGBA (BCnEncoder.NET generates the levels) and stored smallest level first, as the game reads it. Every
/// level must have exactly its original size, so the file keeps its size and layout. Layouts this cannot rebuild exactly are
/// refused: compressed mip data, cube maps and volumes, padded non-power-of-two canvases, HDR and uncommon formats.
/// </summary>
public static class InPlaceTexture
{
    private static readonly Lazy<NativeBc7Encoder?> NativeBc7 = new(() => NativeBc7Encoder.Load(AppContext.BaseDirectory));

    /// <param name="logicalPath">The texture's path in the game (<c>..._c</c>), which tells VRF the resource type.</param>
    public static byte[] Write(byte[] compiled, string logicalPath, int width, int height, byte[] rgba) => Write(compiled, logicalPath, width, height, rgba, fastCopy: false);

    /// <param name="fastCopy">For a BC7 texture written as a new file of the mod: encode it as BC3 (DXT5) instead, whose blocks have the same
    /// size, and mark the format so: about twenty times faster (2 s instead of 50 s for 4096 x 4096) at a slightly lower colour quality.</param>
    public static byte[] Write(byte[] compiled, string logicalPath, int width, int height, byte[] rgba, bool fastCopy, bool fastBc7 = false)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        return WritePixels(compiled, logicalPath, width, height, rgba, fastCopy, fastBc7);
    }

    /// <summary>Fills every mip of a template with white using one encoded tile for the entire glow mask.</summary>
    public static byte[] WhiteMask(byte[] compiled, string logicalPath) => WritePixels(compiled, logicalPath, 0, 0, null, false);

    /// <summary>Keep the original BC7 blocks outside the edited rectangles at every mip.</summary>
    public static byte[] WriteRegions(byte[] compiled, string logicalPath, int width, int height, byte[] rgba,
        IReadOnlyList<(int X, int Y, int Width, int Height)> regions)
    {
        using var resource = new Resource { FileName = logicalPath };
        resource.Read(new MemoryStream(compiled));
        if (resource.DataBlock is not Texture { Format: VTexFormat.BC7 } texture || regions.Count == 0 ||
            regions.Any(r => r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.X > width - r.Width || r.Y > height - r.Height))
        {
            throw new InvalidDataException("Unsupported atlas or invalid picture bounds.");
        }

        var encoded = Write(compiled, logicalPath, width, height, rgba, fastCopy: false, fastBc7: true);
        var output = (byte[])compiled.Clone();
        var start = output.Length;
        for (var level = 0; level < texture.NumMipLevels; level++)
        {
            var columns = (Math.Max(1, width >> level) + 3) / 4;
            var rows = (Math.Max(1, height >> level) + 3) / 4;
            var size = columns * rows * 16;
            if (size != texture.CalculateBufferSizeForMipLevel((uint)level))
            {
                throw new InvalidDataException("Unexpected BC7 mip layout.");
            }

            start -= size;
            var block = 4 << level;
            foreach (var r in regions)
            {
                var left = r.X / block;
                var right = (r.X + r.Width - 1) / block;
                for (var y = r.Y / block; y <= (r.Y + r.Height - 1) / block; y++)
                {
                    var offset = start + (y * columns + left) * 16;
                    Array.Copy(encoded, offset, output, offset, (right - left + 1) * 16);
                }
            }
        }

        return output;
    }

    private static byte[] WritePixels(byte[] compiled, string logicalPath, int width, int height, byte[]? rgba, bool fastCopy, bool fastBc7 = false)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        using var resource = new Resource { FileName = logicalPath };
        resource.Read(new MemoryStream(compiled));
        var texture = resource.DataBlock as Texture ?? throw Errors.Verification("RECOLOR_OUTPUT_NOT_TEXTURE", "The file is not a texture.", "Report the texture.");
        var asBc3 = fastCopy && texture.Format == VTexFormat.BC7;
        var format = asBc3 ? CompressionFormat.Bc3 : Format(texture.Format);
        if (rgba is not null && (width <= 0 || height <= 0 || texture.Width != width || texture.Height != height || rgba.Length != (long)width * height * 4))
        {
            throw Errors.Verification("RECOLOR_PIXELS_SIZE", $"The pixels are {width}x{height}; the texture is {texture.Width}x{texture.Height}.", "Report the texture.");
        }

        // a picture smaller than its storage is only rewritten as one level (a 1x1 colour in one 4x4 block): the encoder fills the same block
        var paddedSingle = texture.NumMipLevels == 1 && texture.ActualWidth <= texture.Width && texture.ActualHeight <= texture.Height;
        if (texture.Depth != 1 || (texture.Flags & VTexFlags.CUBE_TEXTURE) != 0 || texture.ExtraData.ContainsKey(VTexExtraData.COMPRESSED_MIP_SIZE)
            || ((texture.ActualWidth != texture.Width || texture.ActualHeight != texture.Height) && !paddedSingle))
        {
            throw Errors.Unsupported("RECOLOR_TEXTURE_LAYOUT", $"'{texture.Format}' {texture.Width}x{texture.Height} with this layout (cube, volume, compressed or padded mips) cannot be rewritten in place.",
                "Recolor it with the SDK compiler (--resourcecompiler and --sdk-game).");
        }

        var levels = (int)texture.NumMipLevels;
        var sizes = Enumerable.Range(0, levels).Select(level => texture.CalculateBufferSizeForMipLevel((uint)level)).ToArray();   // bytes per level, largest first
        var pixelBytes = sizes.Sum();
        var start = compiled.Length - pixelBytes;
        if (pixelBytes <= 0 || start < texture.Offset + texture.Size)
        {
            throw Errors.Unsupported("RECOLOR_TEXTURE_LAYOUT", "The pixel data does not follow the texture's blocks.", "Recolor it with the SDK compiler.");
        }

        var encoder = new BcEncoder(format);
        if (rgba is null)
        {
            var white = new byte[4 * 4 * 4];
            Array.Fill(white, byte.MaxValue);
            encoder.OutputOptions.GenerateMipMaps = false;
            encoder.Options.IsParallel = false;
            var tile = encoder.EncodeToRawBytes(white, 4, 4, PixelFormat.Rgba32)[0];
            var mask = (byte[])compiled.Clone();
            var pixels = mask.AsSpan(start);
            var filled = Math.Min(tile.Length, pixels.Length);
            tile.AsSpan(0, filled).CopyTo(pixels);
            while (filled < pixels.Length)
            {
                var count = Math.Min(filled, pixels.Length - filled);
                pixels[..count].CopyTo(pixels[filled..]);
                filled += count;
            }

            return mask;
        }

        encoder.OutputOptions.GenerateMipMaps = levels > 1;
        encoder.OutputOptions.MaxMipMapLevel = levels;
        var useFastBc7 = fastBc7 && format == CompressionFormat.Bc7;
        encoder.OutputOptions.Quality = asBc3 || useFastBc7 ? CompressionQuality.Fast : CompressionQuality.Balanced;
        encoder.Options.TaskCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        encoder.Options.IsParallel = encoder.Options.TaskCount > 1;
        var native = useFastBc7 ? NativeBc7.Value : null;
        var encoded = native is null
            ? encoder.EncodeToRawBytes(rgba, width, height, PixelFormat.Rgba32)
            : native.EncodeMipChain(rgba, width, height, levels);
        if (encoded.Length < levels || Enumerable.Range(0, levels).Any(level => encoded[level].Length != sizes[level]))
        {
            throw Errors.Verification("RECOLOR_MIP_SIZE", $"The re-encoded levels ({string.Join(", ", encoded.Select(level => level.Length))}) do not match the texture's ({string.Join(", ", sizes)}).",
                "Report the texture; recolor it with the SDK compiler meanwhile.");
        }

        var output = (byte[])compiled.Clone();
        if (asBc3)
        {
            // the texture header's format byte (version, flags, reflectivity, width, height, depth come first: 26 bytes)
            var formatAt = (int)texture.Offset + 26;
            if (output[formatAt] != (byte)VTexFormat.BC7)
            {
                throw Errors.Verification("RECOLOR_TEXTURE_LAYOUT", "The texture header has an unknown layout.", "Report the texture.");
            }

            output[formatAt] = (byte)VTexFormat.DXT5;
        }

        var at = start;
        for (var level = levels - 1; level >= 0; level--)                   // smallest level first
        {
            encoded[level].CopyTo(output, at);
            at += sizes[level];
        }

        if (useFastBc7)
        {
            Bc7Events.Log.Encoded(native is null ? "managed-fast" : "ispc-avx2", levels);
        }

        return output;
    }

    /// <summary>
    /// The stored pixels of the top level (RGBA, without VRF's normal or colour decoding: what <see cref="Write"/> stores back) and the
    /// texture's codec flags, which say how its channels are used (<c>HemiOctRB</c>: normal in red and green, roughness in blue). A
    /// picture smaller than its storage (1x1 in a 4x4 block) is repeated to the storage size.
    /// </summary>
    public static (byte[] Rgba, int Width, int Height, ValveResourceFormat.TextureDecoders.TextureCodec Codec) ReadStored(byte[] compiled, string logicalPath)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        using var resource = new Resource { FileName = logicalPath };
        resource.Read(new MemoryStream(compiled));
        var texture = resource.DataBlock as Texture ?? throw Errors.Input("RECOLOR_NOT_A_TEXTURE", $"'{logicalPath}' is not a texture.", "Pass a texture (.vtex).");
        using var bitmap = texture.GenerateBitmap(0, Texture.CubemapFace.PositiveX, 0, ValveResourceFormat.TextureDecoders.TextureCodec.None);
        var rgba = new byte[texture.Width * texture.Height * 4];
        if (bitmap.Width == texture.Width && bitmap.Height == texture.Height)
        {
            var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var pixels = bitmap.PeekPixels();
            unsafe
            {
                fixed (byte* target = rgba)
                {
                    if (pixels.ReadPixels(info, (IntPtr)target, info.RowBytes, 0, 0))
                    {
                        return (rgba, texture.Width, texture.Height, texture.RetrieveCodecFromResourceEditInfo());
                    }
                }
            }
        }

        for (var y = 0; y < texture.Height; y++)
        {
            for (var x = 0; x < texture.Width; x++)
            {
                var colour = bitmap.GetPixel(x * bitmap.Width / texture.Width, y * bitmap.Height / texture.Height);
                var at = ((y * texture.Width) + x) * 4;
                (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = (colour.Red, colour.Green, colour.Blue, colour.Alpha);
            }
        }

        return (rgba, texture.Width, texture.Height, texture.RetrieveCodecFromResourceEditInfo());
    }

    private static CompressionFormat Format(VTexFormat format) => format switch
    {
        VTexFormat.BC7 => CompressionFormat.Bc7,
        VTexFormat.DXT1 => CompressionFormat.Bc1,
        VTexFormat.DXT5 => CompressionFormat.Bc3,
        VTexFormat.ATI1N => CompressionFormat.Bc4,
        VTexFormat.ATI2N => CompressionFormat.Bc5,
        VTexFormat.RGBA8888 => CompressionFormat.Rgba,
        VTexFormat.BGRA8888 => CompressionFormat.Bgra,
        _ => throw Errors.Unsupported("RECOLOR_TEXTURE_FORMAT", $"'{format}' textures cannot be rewritten in place.", "Recolor it with the SDK compiler (--resourcecompiler and --sdk-game)."),
    };

    [EventSource(Name = "S2ModKit-BC7")]
    private sealed class Bc7Events : EventSource
    {
        internal static readonly Bc7Events Log = new();

        [Event(1)]
        public void Encoded(string backend, int mips) => WriteEvent(1, backend, mips);
    }
}
