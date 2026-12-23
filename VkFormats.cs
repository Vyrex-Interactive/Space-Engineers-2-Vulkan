using System;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>DXGI formats in Vulkan terms.</summary>
internal static class VkFormats
{
    /// <summary>Format of a view; Unknown means the image's own format. Undefined when there is no match.</summary>
    internal static VkFormat ForView(Format format, VkFormat nativeFormat) => format switch
    {
        Format.Unknown => nativeFormat,
        Format.R8G8B8A8_UNorm => VkFormat.R8G8B8A8Unorm,
        Format.R8G8B8A8_UNorm_SRgb => VkFormat.R8G8B8A8Srgb,
        Format.B8G8R8A8_UNorm => VkFormat.B8G8R8A8Unorm,
        Format.B8G8R8A8_UNorm_SRgb => VkFormat.B8G8R8A8Srgb,
        Format.R8_UNorm => VkFormat.R8Unorm,
        Format.R32_Float => VkFormat.R32Sfloat,
        Format.R16G16_UNorm => VkFormat.R16G16Unorm,
        Format.R16_Float => VkFormat.R16Sfloat,
        Format.R16_UNorm => VkFormat.R16Unorm,
        Format.R16G16_Float => VkFormat.R16G16Sfloat,
        Format.R16G16_UInt => VkFormat.R16G16Uint,
        Format.R32G32_Float => VkFormat.R32G32Sfloat,
        Format.R16G16B16A16_Float => VkFormat.R16G16B16A16Sfloat,
        Format.R11G11B10_Float => VkFormat.B10G11R11UfloatPack32,
        Format.BC1_UNorm => VkFormat.Bc1RgbaUnormBlock,
        Format.BC1_UNorm_SRgb => VkFormat.Bc1RgbaSrgbBlock,
        Format.BC2_UNorm => VkFormat.Bc2UnormBlock,
        Format.BC2_UNorm_SRgb => VkFormat.Bc2SrgbBlock,
        Format.BC3_UNorm => VkFormat.Bc3UnormBlock,
        Format.BC3_UNorm_SRgb => VkFormat.Bc3SrgbBlock,
        Format.BC4_UNorm => VkFormat.Bc4UnormBlock,
        Format.BC4_SNorm => VkFormat.Bc4SnormBlock,
        Format.BC5_UNorm => VkFormat.Bc5UnormBlock,
        Format.BC5_SNorm => VkFormat.Bc5SnormBlock,
        Format.BC6H_Uf16 => VkFormat.Bc6hUfloatBlock,
        Format.BC6H_Sf16 => VkFormat.Bc6hSfloatBlock,
        Format.BC7_UNorm => VkFormat.Bc7UnormBlock,
        Format.BC7_UNorm_SRgb => VkFormat.Bc7SrgbBlock,
        Format.R8G8_UNorm => VkFormat.R8G8Unorm,
        Format.R8G8_SNorm => VkFormat.R8G8Snorm,
        Format.R8_SNorm => VkFormat.R8Snorm,
        Format.R8_UInt => VkFormat.R8Uint,
        Format.R8G8B8A8_SNorm => VkFormat.R8G8B8A8Snorm,
        Format.R8G8B8A8_UInt => VkFormat.R8G8B8A8Uint,
        Format.R10G10B10A2_UNorm => VkFormat.A2B10G10R10UnormPack32,
        Format.R10G10B10A2_UInt => VkFormat.A2B10G10R10UintPack32,
        Format.R9G9B9E5_SharedExp => VkFormat.E5B9G9R9UfloatPack32,
        Format.B5G6R5_UNorm => VkFormat.R5G6B5UnormPack16,
        Format.R16_UInt => VkFormat.R16Uint,
        Format.R16_SNorm => VkFormat.R16Snorm,
        Format.R16G16_SNorm => VkFormat.R16G16Snorm,
        Format.R16G16B16A16_UNorm => VkFormat.R16G16B16A16Unorm,
        Format.R16G16B16A16_SNorm => VkFormat.R16G16B16A16Snorm,
        Format.R16G16B16A16_UInt => VkFormat.R16G16B16A16Uint,
        Format.R32_UInt => VkFormat.R32Uint,
        Format.R32_SInt => VkFormat.R32Sint,
        Format.R32G32_UInt => VkFormat.R32G32Uint,
        Format.R32G32B32_Float => VkFormat.R32G32B32Sfloat,
        Format.R32G32B32A32_Float => VkFormat.R32G32B32A32Sfloat,
        Format.R32G32B32A32_UInt => VkFormat.R32G32B32A32Uint,
        Format.R8_SInt => VkFormat.R8Sint,
        Format.R8G8_UInt => VkFormat.R8G8Uint,
        Format.R8G8_SInt => VkFormat.R8G8Sint,
        Format.R8G8B8A8_SInt => VkFormat.R8G8B8A8Sint,
        Format.R16_SInt => VkFormat.R16Sint,
        Format.R16G16_SInt => VkFormat.R16G16Sint,
        Format.R16G16B16A16_SInt => VkFormat.R16G16B16A16Sint,
        Format.R32G32_SInt => VkFormat.R32G32Sint,
        Format.R32G32B32A32_SInt => VkFormat.R32G32B32A32Sint,
        Format.D16_UNorm => VkFormat.D16Unorm,
        Format.D32_Float => VkFormat.D32Sfloat,
        Format.D32_Float_S8X24_UInt => VkFormat.D32SfloatS8Uint,
        Format.D24_UNorm_S8_UInt => VkFormat.D24UnormS8Uint,
        _ => VkFormat.Undefined,
    };

    /// <summary>Format to create an image in. Typeless ones take the family's plain member; views choose their own.</summary>
    internal static VkFormat ForImage(Format format, ResourceFlags flags) => (format, (flags & ResourceFlags.AllowDepthStencil) != 0) switch
    {
        (Format.R16_Typeless, true) => VkFormat.D16Unorm,
        (Format.R32_Typeless, true) => VkFormat.D32Sfloat,
        (Format.R24G8_Typeless, _) => VkFormat.D24UnormS8Uint,
        (Format.R32G8X24_Typeless, _) => VkFormat.D32SfloatS8Uint,
        (Format.R8_Typeless, _) => VkFormat.R8Unorm,
        (Format.R8G8_Typeless, _) => VkFormat.R8G8Unorm,
        (Format.R8G8B8A8_Typeless, _) => VkFormat.R8G8B8A8Unorm,
        (Format.B8G8R8A8_Typeless, _) => VkFormat.B8G8R8A8Unorm,
        (Format.R10G10B10A2_Typeless, _) => VkFormat.A2B10G10R10UnormPack32,
        (Format.R16_Typeless, _) => VkFormat.R16Sfloat,
        (Format.R16G16_Typeless, _) => VkFormat.R16G16Sfloat,
        (Format.R16G16B16A16_Typeless, _) => VkFormat.R16G16B16A16Sfloat,
        (Format.R32_Typeless, _) => VkFormat.R32Sfloat,
        (Format.R32G32_Typeless, _) => VkFormat.R32G32Sfloat,
        (Format.R32G32B32A32_Typeless, _) => VkFormat.R32G32B32A32Sfloat,
        (Format.BC1_Typeless, _) => VkFormat.Bc1RgbaUnormBlock,
        (Format.BC2_Typeless, _) => VkFormat.Bc2UnormBlock,
        (Format.BC3_Typeless, _) => VkFormat.Bc3UnormBlock,
        (Format.BC4_Typeless, _) => VkFormat.Bc4UnormBlock,
        (Format.BC5_Typeless, _) => VkFormat.Bc5UnormBlock,
        (Format.BC6H_Typeless, _) => VkFormat.Bc6hUfloatBlock,
        (Format.BC7_Typeless, _) => VkFormat.Bc7UnormBlock,
        _ => ForView(format, VkFormat.Undefined),
    };

    /// <summary>Two planes: 32-bit depth and 8-bit stencil, copied separately.</summary>
    internal static bool HasStencil(Format format) =>
        format is Format.R24G8_Typeless or Format.D24_UNorm_S8_UInt or Format.R32G8X24_Typeless or Format.D32_Float_S8X24_UInt;

    /// <summary>Channels of a 32-bit packed texel. Byte differences are wrong here: one step can carry across a byte.</summary>
    internal static int Unpack(VkFormat format, uint texel, Span<float> values)
    {
        if (format == VkFormat.A2B10G10R10UnormPack32)
        {
            for (int c = 0; c < 3; c++)
                values[c] = (texel >> c * 10 & 1023) / 1023f;
            values[3] = (texel >> 30) / 3f;
            return 4;
        }
        values[0] = SmallFloat(texel & 0x7FF, 6);
        values[1] = SmallFloat((texel >> 11) & 0x7FF, 6);
        values[2] = SmallFloat(texel >> 22, 5);
        return 3;
    }

    // Unsigned 11- and 10-bit floats: 5-bit exponent with bias 15 and a 6- or 5-bit mantissa.
    private static float SmallFloat(uint bits, int mantissaBits)
    {
        uint exponent = bits >> mantissaBits, mantissa = bits & ((1u << mantissaBits) - 1);
        if (exponent == 31)
            return mantissa == 0 ? float.PositiveInfinity : float.NaN;
        return exponent == 0
            ? mantissa / (float)(1 << mantissaBits) * MathF.Pow(2, -14)
            : (1 + mantissa / (float)(1 << mantissaBits)) * MathF.Pow(2, exponent - 15f);
    }
}
