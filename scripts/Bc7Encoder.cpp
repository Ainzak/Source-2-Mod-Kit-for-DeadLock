#include "ispc_texcomp.h"
#include <limits.h>

// The managed caller checks AVX2 and FMA before loading this single-target build.
// Keep Intel's structures on the C++ side of the versioned ABI.
extern "C" __declspec(dllexport) int s2modkit_bc7_encode_v1(
    uint8_t* rgba, int width, int height, int stride, int inputSize,
    uint8_t* blocks, int outputSize, int hasAlpha)
{
    if (!rgba || !blocks || width <= 0 || height <= 0 ||
        width % 4 || height % 4 || width > INT_MAX / 4 ||
        stride != width * 4 || height > INT_MAX / stride ||
        inputSize != stride * height || outputSize != inputSize / 4 ||
        (hasAlpha != 0 && hasAlpha != 1))
    {
        return 0;
    }

    rgba_surface surface{ rgba, width, height, stride };
    bc7_enc_settings settings{};
    if (hasAlpha)
        GetProfile_alpha_fast(&settings);
    else
        GetProfile_fast(&settings);
    CompressBlocksBC7(&surface, blocks, &settings);
    return outputSize;
}
