#!/usr/bin/env bash
# Builds everything a player on Linux needs into bin/package/SE2VK and SE2VK-<version>-linux-x64.tar.gz.
# Needs: .NET 9 SDK, git, cmake, a C++ compiler, wine (AMD's shader compiler) and the installed game.
# The game folder: SE2Bin=<SpaceEngineers2>/Game2 ./package.sh
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' SE2VK.csproj)
out=bin/package/SE2VK

dotnet build SE2VK.csproj -c Release -nologo -v:q
[ -f bin/Release/libSE2VKNgx.so ] || native/SE2VKNgx/build-linux.sh
[ -f bin/Release/libSE2VKFfx.so ] || FFX_INSTALL=$PWD/native/SE2VKFfx/build/install native/SE2VKFfx/build-linux.sh

dxc=third_party/dxc-linux
if [ ! -x $dxc/bin/dxc ]; then
	mkdir -p $dxc
	curl -fsSL -o bin/dxc.tar.gz https://github.com/microsoft/DirectXShaderCompiler/releases/download/v1.10.2611/linux_dxc_2026_11_25.x86_x64.tar.gz
	echo "71ee050836a94a9086dd8dfae37c7aa82e7bec55743f4601c3c38d6fb648f005  bin/dxc.tar.gz" | sha256sum --check --status
	tar -xzf bin/dxc.tar.gz -C $dxc
fi

rm -rf bin/package; mkdir -p $out/dxc-linux $out/licenses
cp bin/Release/{SE2VK.dll,SE2VK.deps.json,0Harmony.dll,Vortice.Vulkan.dll,libSE2VKNgx.so,libSE2VKFfx.so} README.md LICENSE.md $out/
cp -r $dxc/{bin,lib,LICENSE-LLVM.txt,LICENSE-MS.txt} $out/dxc-linux/
cp licenses/* $out/licenses/
tar -C bin/package -czf bin/package/SE2VK-$version-linux-x64.tar.gz SE2VK
sha256sum bin/package/*.tar.gz
