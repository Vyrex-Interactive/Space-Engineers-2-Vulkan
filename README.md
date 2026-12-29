# Space Engineers 2 — Native Vulkan RHI

A native Vulkan Rendering Hardware Interface (RHI) plugin for *Space Engineers 2*, powered by **Vyrex Engine 2** technology and developed by **Vyrex Interactive LLC**.

---

## Requirements

* **Linux.** The native renderer runs on Linux only for now. On Windows the plugin does nothing and the game's own renderer stays in use.
* The [SE2 Plugin Loader](https://se2pl.dev) for Linux, version 1.0.17 or newer.
* A current graphics driver with Vulkan 1.3 and ray tracing. Tested on an NVIDIA RTX 5090. AMD and Intel cards are untested.
* glibc 2.38 or newer, such as Ubuntu 24.04, Fedora 39 or a current Arch.

---

## Installation & Building

To ensure security, integrity, and license compliance, this plugin must **only** be obtained directly from this official GitHub repository or through the SE2 Plugin Loader catalog at [se2pl.dev](https://se2pl.dev/plugins/se2vk):

1. **Automated Plugin Loaders:** Supported plugin launchers may fetch releases or trigger local source builds directly from this GitHub repository URL.
2. **Manual Installation:** Download the latest archive from the [Releases](../../releases) tab and unpack it anywhere. In the SE2 Plugin Loader press **ADD PLUGIN** and pick `SE2VK.dll` in the unpacked folder. Keep all files of that folder together.
3. **Building from Source:** Clone this repository locally and compile it for your own personal use. You need the .NET 9 SDK, git, cmake, a C++ compiler and wine. `SE2Bin` is the `Game2` folder of your game:

   ```sh
   SE2Bin="$HOME/.local/share/Steam/steamapps/common/SpaceEngineers2/Game2" ./package.sh
   ```

   The finished plugin is in `bin/package/SE2VK`.

### First start

* **DLSS:** On NVIDIA cards the plugin downloads NVIDIA's DLSS library (57 MB) once from [NVIDIA's own repository](https://github.com/NVIDIA/DLSS) and checks it. Without internet the game starts without DLSS, and the plugin tries again at the next start.
* **Shaders:** The first start takes longer, because the plugin compiles the game's shaders for Vulkan.
* **Problems:** The log is `SE2VK.log` next to `SE2VK.dll`. Please attach it when you open an issue.

> **Warning:** Do not download pre-compiled binaries or mirrors of this plugin from third-party websites, Discord servers, or unofficial forks.

---

## License & Intellectual Property

Copyright © 2026 **Vyrex Interactive LLC**. All rights reserved.

This project is **Source-Available**, **not** Open Source. The source code is provided publicly for transparency, educational inspection, and local compilation only, as it incorporates proprietary core RHI technology from **Vyrex Engine 2**.

Under the terms of the [LICENSE.md](LICENSE.md) file:
* **You MAY:** View the code, compile it locally for personal use with *Space Engineers 2*, and use automated plugin loaders that pull directly from this official GitHub repository.
* **You MAY NOT:** Redistribute, re-host, mirror, sell, modify, create derivative works from, or extract Vyrex Engine 2 code from this repository.

### Third-Party Software
The release contains Harmony, Vortice.Vulkan and AMD FidelityFX (MIT), Microsoft's DirectX Shader Compiler, and parts of the NVIDIA DLSS SDK. Their licenses are in the `licenses` and `dxc-linux` folders. This software contains source code provided by NVIDIA Corporation. NVIDIA's DLSS library is subject to the [NVIDIA DLSS SDK license](https://github.com/NVIDIA/DLSS/blob/main/LICENSE.txt).

### Legal Disclaimer
This plugin is an independent community project by **Vyrex Interactive LLC** and is not affiliated with, endorsed by, or supported by **Keen Software House s.r.o.** *Space Engineers 2* and *VRAGE* are trademarks of Keen Software House s.r.o.
