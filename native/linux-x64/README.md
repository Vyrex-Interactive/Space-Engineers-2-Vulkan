# Prebuilt Linux libraries

The catalog's build server runs Windows and cannot build these, so they are committed here. The plugin build only copies them.

| File | Source | SHA-256 |
|---|---|---|
| `libSE2VKNgx.so` | `native/SE2VKNgx`, built with `build-linux.sh`. Links NVIDIA's NGX library from the DLSS SDK. | `18984ff48d10de7928dbdfbd7a5ef80a8b392da9dbf6d7f9ac28ffb9c77cdaec` |
| `libSE2VKFfx.so` | `native/SE2VKFfx`, built with `build-linux.sh` from AMD's FidelityFX SDK v1.1.4. | `a5859d7726be7b8fe198e45f2b286c73d2367d991c7ce34cac45e78020fe0d50` |

`third_party/dxc-linux` holds unmodified files from Microsoft's DirectX Shader Compiler release
[v1.10.2611](https://github.com/microsoft/DirectXShaderCompiler/releases/tag/v1.10.2611),
archive `linux_dxc_2026_11_25.x86_x64.tar.gz`, SHA-256 `71ee050836a94a9086dd8dfae37c7aa82e7bec55743f4601c3c38d6fb648f005`.
