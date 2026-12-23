#!/usr/bin/env bash
# Builds bin/<config>/libSE2VKNgx.so and the standalone smoke test.
# The Linux NGX static library is fetched at the same pinned DLSS commit and hash as SE2.NgxLinux's build.sh,
# into the ignored native/SE2VKNgx/build/ folder (the SDK license forbids committing it).
set -euo pipefail

source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
config="${1:-Release}"
work="$source_dir/build"

dlss_commit=9981c6350dc58c0ce21f024fd65e31e851c31689 # DLSS 310.9.16 SDK
ngx_lib_sha256=d3c50bb0d9624fc35e502a8e929b8fc1e2b505017ebdb84c0d5b627e11a235df

mkdir -p -- "$work"
if [[ ! -f "$work/DLSS/.fetched-$dlss_commit" ]]; then
    rm -rf -- "$work/DLSS"
    git init -q "$work/DLSS"
    git -C "$work/DLSS" remote add origin https://github.com/NVIDIA/DLSS.git
    git -C "$work/DLSS" sparse-checkout set --no-cone '/include/*' '/lib/Linux_x86_64/libnvsdk_ngx.a' '/lib/Linux_x86_64/rel/libnvidia-ngx-dlss.so.*' '/LICENSE.txt'
    git -C "$work/DLSS" fetch -q --depth 1 --filter=blob:none origin "$dlss_commit"
    git -C "$work/DLSS" checkout -q FETCH_HEAD
    touch "$work/DLSS/.fetched-$dlss_commit"
fi
printf '%s  %s\n' "$ngx_lib_sha256" "$work/DLSS/lib/Linux_x86_64/libnvsdk_ngx.a" | sha256sum --check --status

cmake -S "$source_dir" -B "$work/cmake-$config" -DCMAKE_BUILD_TYPE="$config" -DDLSS_SDK="$work/DLSS" >/dev/null
cmake --build "$work/cmake-$config" --parallel 4
# NGX loads the DLSS snippet from the folder of the library that initialized it (the PathListInfo above).
install -m 755 "$work"/DLSS/lib/Linux_x86_64/rel/libnvidia-ngx-dlss.so.* "$source_dir/../../bin/$config/"
