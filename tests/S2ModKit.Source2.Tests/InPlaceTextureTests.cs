using System.Text;
using System.Security.Cryptography;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using S2ModKit.Adapters.Source2;
using S2ModKit.Domain;
using ValveResourceFormat;

namespace S2ModKit.Source2.Tests;

public sealed class InPlaceTextureTests
{
    /// <summary>A minimal compiled texture: resource header, one DATA block (VTEX v1) and the pixel data, smallest level first.</summary>
    internal static byte[] Texture(VTexFormat format, int width, int height, int levels, Func<int, byte[]> level)
    {
        var data = new MemoryStream();
        var writer = new BinaryWriter(data);
        writer.Write((ushort)1);                                            // VTEX version
        writer.Write((ushort)0);                                            // flags
        writer.Write(new byte[16]);                                         // reflectivity
        writer.Write((ushort)width);
        writer.Write((ushort)height);
        writer.Write((ushort)1);                                            // depth
        writer.Write((byte)format);
        writer.Write((byte)levels);
        writer.Write(0u);                                                   // picmip resolution
        writer.Write(0u);                                                   // extra data offset and count
        writer.Write(0u);
        var block = data.ToArray();

        var file = new MemoryStream();
        var header = new BinaryWriter(file);
        header.Write((uint)(32 + block.Length));                            // a texture's size field covers the resource part, not the pixels
        header.Write((ushort)12);
        header.Write((ushort)1);
        header.Write(8u);                                                   // block table right after this field pair
        header.Write(1u);
        header.Write(Encoding.ASCII.GetBytes("DATA"));
        header.Write(12u);                                                  // block at 32, relative to this field (20)
        header.Write((uint)block.Length);
        header.Write(new byte[4]);
        header.Write(block);
        for (var i = levels - 1; i >= 0; i--)
        {
            header.Write(level(i));
        }

        return file.ToArray();
    }

    [Fact]
    public void NewPixelsReplaceEveryLevelSmallestFirstAndTheRestStays()
    {
        var original = Texture(VTexFormat.RGBA8888, 8, 8, 4, level => new byte[(8 >> level) * (8 >> level) * 4]);
        var red = Enumerable.Range(0, 8 * 8).SelectMany(_ => new byte[] { 200, 10, 20, 255 }).ToArray();

        var written = InPlaceTexture.Write(original, "materials/test/red.vtex_c", 8, 8, red);

        Assert.Equal(original.Length, written.Length);
        var pixels = (1 * 1 * 4) + (2 * 2 * 4) + (4 * 4 * 4) + (8 * 8 * 4);   // 1x1, 2x2, 4x4, 8x8 levels
        Assert.Equal(original[..^pixels], written[..^pixels]);             // header and block untouched
        Assert.Equal(red, written[^(8 * 8 * 4)..]);                       // the largest level is stored last, exactly as given (uncompressed)
        Assert.Equal(new byte[] { 200, 10, 20, 255 }, written[^pixels..^(pixels - 4)]);   // the 1x1 level first: the average of a flat colour
    }

    [Fact]
    public void ACompressedFormatKeepsEachLevelsSize()
    {
        var original = Texture(VTexFormat.BC7, 16, 16, 3, level => new byte[Math.Max(1, (16 >> level) / 4) * Math.Max(1, (16 >> level) / 4) * 16]);
        var pixels = Enumerable.Range(0, 16 * 16).SelectMany(i => new byte[] { (byte)i, 100, 50, 255 }).ToArray();

        var written = InPlaceTexture.Write(original, "materials/test/bc7.vtex_c", 16, 16, pixels);

        Assert.Equal(original.Length, written.Length);
        using var resource = new Resource { FileName = "materials/test/bc7.vtex_c" };
        resource.Read(new MemoryStream(written));
        using var bitmap = ((ValveResourceFormat.ResourceTypes.Texture)resource.DataBlock!).GenerateBitmap();
        Assert.InRange(bitmap.GetPixel(5, 0).Red, 0, 15);                  // decodes back close to the input gradient
        Assert.InRange(bitmap.GetPixel(5, 0).Green, 90, 110);
    }

    [Theory]
    [InlineData(VTexFormat.BC7)]
    [InlineData(VTexFormat.RGBA8888)]
    public void WhiteMaskDecodesWhiteAtEveryMipAndKeepsHeader(VTexFormat format)
    {
        var original = Texture(format, 8, 8, 4, mip =>
        {
            var side = 8 >> mip;
            var blocks = Math.Max(1, side / 4);
            return new byte[format == VTexFormat.BC7 ? blocks * blocks * 16 : side * side * 4];
        });
        var mask = InPlaceTexture.WhiteMask(original, "mask.vtex_c");
        Assert.Equal(original.Length, mask.Length);
        Assert.Equal(original[..BitConverter.ToInt32(original)], mask[..BitConverter.ToInt32(original)]);
        using var resource = new Resource { FileName = "mask.vtex_c" };
        resource.Read(new MemoryStream(mask));
        var texture = (ValveResourceFormat.ResourceTypes.Texture)resource.DataBlock!;
        for (uint mip = 0; mip < 4; mip++)
        {
            using var bitmap = texture.GenerateBitmap(0, ValveResourceFormat.ResourceTypes.Texture.CubemapFace.PositiveX, mip);
            Assert.All(bitmap.Pixels, p => Assert.Equal(SkiaSharp.SKColors.White, p));
        }
    }

    [Fact]
    public void AnUnsupportedFormatOrAWrongSizeIsRefused()
    {
        var hdr = Texture(VTexFormat.RGBA16161616F, 4, 4, 1, _ => new byte[4 * 4 * 8]);
        var plain = Texture(VTexFormat.RGBA8888, 4, 4, 1, _ => new byte[4 * 4 * 4]);

        Assert.Equal("RECOLOR_TEXTURE_FORMAT", Assert.Throws<S2ModKitException>(() => InPlaceTexture.Write(hdr, "t.vtex_c", 4, 4, new byte[64])).Error.Code);
        Assert.Equal("RECOLOR_TEXTURE_FORMAT", Assert.Throws<S2ModKitException>(() => InPlaceTexture.WhiteMask(hdr, "t.vtex_c")).Error.Code);
        Assert.Equal("RECOLOR_PIXELS_SIZE", Assert.Throws<S2ModKitException>(() => InPlaceTexture.Write(plain, "t.vtex_c", 8, 8, new byte[256])).Error.Code);
    }

    [Fact]
    public void FastBc7WithNoLibraryMatchesManagedFastAndKeepsLayoutChecks()
    {
        Assert.Null(NativeBc7Encoder.Load(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))));
        var rgba = TestPixels(8, 8, true);
        var compiled = Texture(VTexFormat.BC7, 8, 8, 4, mip => new byte[mip == 0 ? 64 : 16]);
        var cube = Texture(VTexFormat.BC7, 8, 8, 4, mip => new byte[(mip == 0 ? 64 : 16) * 6]);
        cube[34] = (byte)VTexFlags.CUBE_TEXTURE;
        Assert.Equal("RECOLOR_TEXTURE_LAYOUT", Assert.Throws<S2ModKitException>(
            () => InPlaceTexture.Write(cube, "cube.vtex_c", 8, 8, rgba, fastCopy: false, fastBc7: true)).Error.Code);

        var managed = new BcEncoder(CompressionFormat.Bc7);
        managed.OutputOptions.Quality = CompressionQuality.Fast;
        managed.OutputOptions.MaxMipMapLevel = 4;
        var expected = managed.EncodeToRawBytes(rgba, 8, 8, PixelFormat.Rgba32).Reverse().SelectMany(mip => mip);
        var written = InPlaceTexture.Write(compiled, "fast.vtex_c", 8, 8, rgba, fastCopy: false, fastBc7: true);
        var headerBytes = BitConverter.ToInt32(compiled);
        Assert.Equal(compiled[..headerBytes], written[..headerBytes]);
        Assert.Equal(expected, written[headerBytes..]);
        Assert.Equal(InPlaceTexture.Write(compiled, "fast.vtex_c", 8, 8, rgba, fastCopy: true),
            InPlaceTexture.Write(compiled, "fast.vtex_c", 8, 8, rgba, fastCopy: true, fastBc7: true));
    }

    [Theory]
    [InlineData(8, 4, false, 4)]
    [InlineData(8, 4, true, 4)]
    [InlineData(6, 5, true, 1)]
    [InlineData(2, 2, true, 2)]
    [InlineData(1, 1, false, 1)]
    public void NativeBc7MipsDecodeWithinTolerance(int width, int height, bool alpha, int levels)
    {
        var directory = Environment.GetEnvironmentVariable("S2MODKIT_TEST_NATIVE_BC7");
        if (directory is null)
        {
            return;
        }

        var dll = Path.Combine(directory, NativeBc7Encoder.FileName);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll)));
        Assert.Equal(Environment.GetEnvironmentVariable("S2MODKIT_TEST_NATIVE_BC7_SHA256"), hash, ignoreCase: true);
        var native = Assert.IsType<NativeBc7Encoder>(NativeBc7Encoder.Load(directory));
        var rgba = TestPixels(width, height, alpha);
        var raw = new BcEncoder(CompressionFormat.Rgba);
        raw.OutputOptions.GenerateMipMaps = levels > 1;
        raw.OutputOptions.MaxMipMapLevel = levels;
        var expected = raw.EncodeToRawBytes(rgba, width, height, PixelFormat.Rgba32);
        var encoded = native.EncodeMipChain(rgba, width, height, levels);

        Assert.Equal(levels, encoded.Length);
        for (var mip = 0; mip < levels; mip++)
        {
            var w = Math.Max(1, width >> mip);
            var h = Math.Max(1, height >> mip);
            var size = ((w + 3) / 4) * ((h + 3) / 4) * 16;
            Assert.Equal(size, encoded[mip].Length);
            var compiled = Texture(VTexFormat.BC7, w, h, 1, _ => encoded[mip]);
            using var resource = new Resource { FileName = "native.vtex_c" };
            resource.Read(new MemoryStream(compiled));
            using var bitmap = ((ValveResourceFormat.ResourceTypes.Texture)resource.DataBlock!).GenerateBitmap();
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    var index = ((y * w) + x) * 4;
                    Assert.InRange(Math.Abs(expected[mip][index] - pixel.Red), 0, 12);
                    Assert.InRange(Math.Abs(expected[mip][index + 1] - pixel.Green), 0, 12);
                    Assert.InRange(Math.Abs(expected[mip][index + 2] - pixel.Blue), 0, 12);
                    Assert.InRange(Math.Abs(expected[mip][index + 3] - pixel.Alpha), 0, alpha ? 12 : 0);
                }
            }
        }

        Assert.Equal("RECOLOR_PIXELS_SIZE", Assert.Throws<S2ModKitException>(() => native.EncodeMip(new byte[3], 1, 1)).Error.Code);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))));
    }

    private static byte[] TestPixels(int width, int height, bool alpha) =>
        Enumerable.Range(0, width * height).SelectMany(i => new byte[]
        {
            (byte)(80 + (i % width * 7)),
            (byte)(120 + (i / width * 9)),
            180,
            alpha ? (byte)(100 + (i % width * 12)) : byte.MaxValue,
        }).ToArray();
}
