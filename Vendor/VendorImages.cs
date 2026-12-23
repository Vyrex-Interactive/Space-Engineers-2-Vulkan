using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK.Vendor;

/// <summary>
/// Resolves a game D3D12 texture to the VkImage behind it for the vendor upscalers.
/// shortcut: goes through vkd3d-proton's interop; after phase 8 this is the one place to switch to SE2VK's own images.
/// </summary>
internal static class VendorImages
{
    internal static VkImage Resolve(Vkd3dInterop interop, ID3D12Resource resource, bool storage, out VkImageLayout layout,
        out VkFormat format, out ResourceDescription description)
    {
        var state = storage ? ResourceStates.UnorderedAccess : ResourceStates.NonPixelShaderResource;
        VkImage image = interop.GetImage(resource, state, out layout, out format);
        description = Vkd3dInterop.GetDescription(resource);
        // vkd3d-proton keeps colour R32/R16 typeless images as UINT; the game's typeless inputs hold floats.
        if (description.Format == Format.R32_Typeless && format == VkFormat.R32Uint)
            format = VkFormat.R32Sfloat;
        else if (description.Format == Format.R16_Typeless && format == VkFormat.R16Uint)
            format = VkFormat.R16Sfloat;
        return image;
    }

    internal static bool IsDepth(VkFormat format) => format is VkFormat.D16Unorm or VkFormat.X8D24UnormPack32 or VkFormat.D32Sfloat
        or VkFormat.D16UnormS8Uint or VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint;
}
