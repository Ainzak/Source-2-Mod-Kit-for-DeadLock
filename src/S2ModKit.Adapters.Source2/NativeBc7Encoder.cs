using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using S2ModKit.Domain;

namespace S2ModKit.Adapters.Source2;

internal sealed unsafe class NativeBc7Encoder
{
    internal const string FileName = "s2modkit-bc7.dll";
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, int, byte*, int, int, int> encode;

    private NativeBc7Encoder(nint entry) =>
        encode = (delegate* unmanaged[Cdecl]<byte*, int, int, int, int, byte*, int, int, int>)entry;

    internal static NativeBc7Encoder? Load(string directory)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !Avx2.IsSupported || !Fma.IsSupported)
        {
            return null;
        }

        var path = Path.GetFullPath(Path.Combine(directory, FileName));
        if (!NativeLibrary.TryLoad(path, typeof(NativeBc7Encoder).Assembly, DllImportSearchPath.System32, out var handle))
        {
            return null;
        }

        if (NativeLibrary.TryGetExport(handle, "s2modkit_bc7_encode_v1", out var entry))
        {
            // Held for the lifetime of the process, so concurrent texture writes can use the same entry point.
            return new NativeBc7Encoder(entry);
        }

        NativeLibrary.Free(handle);
        return null;
    }

    internal byte[][] EncodeMipChain(byte[] rgba, int width, int height, int levels)
    {
        // The raw encoder uses the same box filter and RGBA channel order as the managed BC7 encoder.
        var raw = new BcEncoder(CompressionFormat.Rgba);
        raw.OutputOptions.GenerateMipMaps = levels > 1;
        raw.OutputOptions.MaxMipMapLevel = levels;
        var mips = raw.EncodeToRawBytes(rgba, width, height, PixelFormat.Rgba32);
        for (var level = 0; level < mips.Length; level++)
        {
            mips[level] = EncodeMip(mips[level], Math.Max(1, width >> level), Math.Max(1, height >> level));
        }

        return mips;
    }

    internal byte[] EncodeMip(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height != rgba.Length / 4 || rgba.Length % 4 != 0)
        {
            throw Errors.Verification("RECOLOR_PIXELS_SIZE", "The RGBA buffer does not match the BC7 mip dimensions.", "Report the texture.");
        }

        var hasAlpha = false;
        for (var i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] != byte.MaxValue)
            {
                hasAlpha = true;
                break;
            }
        }

        var paddedWidth = (width + 3) & ~3;
        var paddedHeight = (height + 3) & ~3;
        var stride = checked(paddedWidth * 4);
        if (paddedWidth != width || paddedHeight != height)
        {
            var padded = new byte[checked(stride * paddedHeight)];
            for (var y = 0; y < paddedHeight; y++)
            {
                var source = rgba.AsSpan(Math.Min(y, height - 1) * width * 4, width * 4);
                var target = padded.AsSpan(y * stride, stride);
                source.CopyTo(target);
                for (var x = width; x < paddedWidth; x++)
                {
                    source[^4..].CopyTo(target[(x * 4)..]);
                }
            }

            rgba = padded;
        }

        var output = new byte[rgba.Length / 4];
        fixed (byte* source = rgba, target = output)
        {
            if (encode(source, paddedWidth, paddedHeight, stride, rgba.Length, target, output.Length, hasAlpha ? 1 : 0) != output.Length)
            {
                throw InvalidOutput();
            }
        }

        // Every BC7 block starts with a unary mode (bits 0 through 7). Zero cannot identify a mode.
        for (var i = 0; i < output.Length; i += 16)
        {
            if (output[i] == 0)
            {
                throw InvalidOutput();
            }
        }

        return output;
    }

    private static S2ModKitException InvalidOutput() => Errors.Verification("RECOLOR_BC7_OUTPUT",
        "The native BC7 encoder returned invalid data.", "Report the texture and the app version.");
}
