#!/usr/bin/env bash
# Builds libSE2VKFfx.so: the FSR 3.1 upscaler from FidelityFX SDK v1.1.4 (MIT) on its Vulkan backend.
# The SDK's shader compiler only ships as FidelityFX_SC.exe, so the SPIR-V permutation headers are made with it
# under Wine (it runs the bundled glslangValidator.exe). Needs: git, cmake, a C++17 compiler, Vulkan headers, wine.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
build="$here/build"
sdk="$build/sdk"
commit=c6efa6bf7f2027b3ec94f28578bb5965eabb9e55   # tag v1.1.4
out="${1:-$here/../../bin/Release}"

if [ "$(git -C "$sdk" rev-parse HEAD 2>/dev/null)" != "$commit" ]; then
    rm -rf "$sdk"
    mkdir -p "$sdk"
    git -C "$sdk" init -q
    git -C "$sdk" fetch -q --depth 1 --filter=blob:limit=5m https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK.git "$commit"
    git -C "$sdk" checkout -q FETCH_HEAD
fi

# Linux and vkd3d-proton fixes to the SDK checkout (ffx-sdk-linux.patch), reapplied to clean files on every build:
# - wchar_t is 4 bytes on Linux, so the private FSR3 upscaler context outgrows the 128 KiB public one.
# - The VK backend packs its scratch arrays at 4-byte alignment, which GCC's aligned vector stores fault on
#   (movaps in CreateBackendContextVK); every block, and the first one, is aligned to 64 bytes.
# - Barriers on a depth/stencil input name both aspects (VUID-VkImageMemoryBarrier-image-03320).
# - Descriptors are pushed on descriptor-buffer-compatible layouts, so recording leaves vkd3d-proton's descriptor
#   buffers bound (VUID-vkCmdSetDescriptorBufferOffsetsEXT-pBufferIndices-08065).
git -C "$sdk" checkout -q -- .
git -C "$sdk" apply "$here/ffx-sdk-linux.patch"

perm="$build/permutations"
gpu="$sdk/sdk/include/FidelityFX/gpu"
shaders="$sdk/sdk/src/backends/vk/shaders/fsr3upscaler"
export WINEPREFIX="$build/wineprefix" WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d"
mkdir -p "$perm"
# Arguments from sdk/include/FidelityFX/gpu/fsr3upscaler/CMakeCompileFSR3UpscalerShaders.txt and
# sdk/src/backends/vk/CMakeShadersFSR3Upscaler.txt. GLSL has no wave64 or 16-bit compiler switches, so the
# four header sets differ only in name and FFX_HALF, as in the SDK's own build.
args=(-reflection -deps=gcc -DFFX_GPU=1
    -DFFX_FSR3UPSCALER_OPTION_UPSAMPLE_SAMPLERS_USE_DATA_HALF=0
    -DFFX_FSR3UPSCALER_OPTION_ACCUMULATE_SAMPLERS_USE_DATA_HALF=0
    -DFFX_FSR3UPSCALER_OPTION_REPROJECT_SAMPLERS_USE_DATA_HALF=1
    -DFFX_FSR3UPSCALER_OPTION_POSTPROCESSLOCKSTATUS_SAMPLERS_USE_DATA_HALF=0
    -DFFX_FSR3UPSCALER_OPTION_UPSAMPLE_USE_LANCZOS_TYPE=2
    -compiler=glslang -e CS --target-env vulkan1.2 -S comp -Os -DFFX_GLSL=1
    "-DFFX_FSR3UPSCALER_OPTION_REPROJECT_USE_LANCZOS_TYPE={0,1}"
    "-DFFX_FSR3UPSCALER_OPTION_HDR_COLOR_INPUT={0,1}"
    "-DFFX_FSR3UPSCALER_OPTION_LOW_RESOLUTION_MOTION_VECTORS={0,1}"
    "-DFFX_FSR3UPSCALER_OPTION_JITTERED_MOTION_VECTORS={0,1}"
    "-DFFX_FSR3UPSCALER_OPTION_INVERTED_DEPTH={0,1}"
    "-DFFX_FSR3UPSCALER_OPTION_APPLY_SHARPENING={0,1}"
    "-I$gpu" "-I$gpu/fsr3upscaler" "-output=$perm")
jobs=()
for shader in "$shaders"/*.glsl; do
    name="$(basename "$shader" .glsl)"
    for variant in ":0" "_wave64:0" "_16bit:1" "_wave64_16bit:1"; do
        suffix="${variant%%:*}"
        half="${variant##*:}"
        [ -f "$perm/${name}${suffix}_permutations.h" ] && continue
        wine "$sdk/sdk/tools/binary_store/FidelityFX_SC.exe" "${args[@]}" "-name=${name}${suffix}" "-DFFX_HALF=$half" "$shader" \
            > "$perm/${name}${suffix}.log" 2>&1 &
        jobs+=($!)
        if [ ${#jobs[@]} -ge 8 ]; then wait "${jobs[0]}"; jobs=("${jobs[@]:1}"); fi
    done
done
for job in "${jobs[@]}"; do wait "$job"; done
expected=$(( $(ls "$shaders"/*.glsl | wc -l) * 4 ))
made=$(ls "$perm"/*_permutations.h | wc -l)
if [ "$made" -ne "$expected" ]; then
    echo "FidelityFX_SC made $made of $expected permutation headers; see $perm/*.log" >&2
    exit 1
fi

cmake -S "$here" -B "$build/cmake" -DCMAKE_BUILD_TYPE=Release -DFFX_SDK="$sdk" -DFFX_PERMUTATIONS="$perm" > /dev/null
cmake --build "$build/cmake" -j 4
mkdir -p "$out"
cp "$build/cmake/libSE2VKFfx.so" "$out/"
echo "Built $out/libSE2VKFfx.so"

# Shared copy for other engines on this machine: the C API header, the .so and the SDK's MIT license.
sdkout="${FFX_INSTALL:-/mnt/crucialp3/SDKs/fidelityfx}"
mkdir -p "$sdkout/include" "$sdkout/lib"
cp "$here/se2vk_ffx.h" "$sdkout/include/"
cp "$build/cmake/libSE2VKFfx.so" "$sdkout/lib/"
cp "$sdk/LICENSE.txt" "$sdkout/LICENSE-FidelityFX.txt" 2>/dev/null || cp "$sdk"/LICENSE* "$sdkout/" 2>/dev/null || true
echo "FidelityFX SDK v1.1.4 ($commit), FSR 3.1 upscaler, Vulkan backend" > "$sdkout/VERSION"
echo "Installed $sdkout"
