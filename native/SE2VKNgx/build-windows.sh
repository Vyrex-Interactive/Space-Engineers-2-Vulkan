#!/usr/bin/env bash
# Cross-builds bin/Release/SE2VKNgx.dll on Linux with clang-cl + lld-link against the xwin Windows SDK/CRT (~/.xwin).
# The Windows NGX import library is fetched at the same pinned DLSS commit as build-linux.sh, into the ignored build/ folder.
set -euo pipefail

source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
work="$source_dir/build"
xwin="${XWIN:-$HOME/.xwin}"
out="$source_dir/../../bin/Release"

dlss_commit=9981c6350dc58c0ce21f024fd65e31e851c31689 # DLSS 310.9.16 SDK
dlss="$work/DLSS-win"
if [[ ! -f "$dlss/.fetched-$dlss_commit" ]]; then
    rm -rf -- "$dlss"
    git init -q "$dlss"
    git -C "$dlss" remote add origin https://github.com/NVIDIA/DLSS.git
    git -C "$dlss" sparse-checkout set --no-cone '/include/*' '/lib/Windows_x86_64/x64/nvsdk_ngx_d.lib' '/LICENSE.txt'
    git -C "$dlss" fetch -q --depth 1 --filter=blob:none origin "$dlss_commit"
    git -C "$dlss" checkout -q FETCH_HEAD
    touch "$dlss/.fetched-$dlss_commit"
fi

obj="$work/win-x64"
mkdir -p -- "$obj" "$out"
clang-cl --target=x86_64-pc-windows-msvc /nologo /std:c++17 /O2 /MD /EHsc /W4 /permissive- \
    /DSE2VKNGX_BUILD /DVK_USE_PLATFORM_WIN32_KHR /DNOMINMAX /DWIN32_LEAN_AND_MEAN \
    /imsvc "$xwin/crt/include" /imsvc "$xwin/sdk/include/ucrt" /imsvc "$xwin/sdk/include/um" /imsvc "$xwin/sdk/include/shared" \
    /I "$dlss/include" /I "$source_dir/../../third_party/Vulkan-Headers/include" \
    /c "$source_dir/se2vk_ngx.cpp" /Fo"$obj/se2vk_ngx.obj"
lld-link /nologo /dll /machine:x64 /out:"$out/SE2VKNgx.dll" /implib:"$obj/SE2VKNgx.lib" \
    /libpath:"$xwin/crt/lib/x86_64" /libpath:"$xwin/sdk/lib/um/x86_64" /libpath:"$xwin/sdk/lib/ucrt/x86_64" \
    "$obj/se2vk_ngx.obj" "$dlss/lib/Windows_x86_64/x64/nvsdk_ngx_d.lib" advapi32.lib user32.lib
echo "Built $out/SE2VKNgx.dll"
