using System;
using System.Collections.Generic;
using Keen.VRage.Render12.Resources.BindableBuffers;
using Keen.VRage.Render12.Resources.Utilities;
using Keen.VRage.Render12.Utils;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace SE2VK;

internal sealed unsafe class VulkanResourceBindings(Vkd3dInterop interop, VkDeviceApi api, VkDevice device,
    VkPhysicalDeviceLimits limits)
{
    internal bool TryUniform(TransientUploadMemory upload, TransientConstantBuffer frame, out VkDescriptorBufferInfo info)
    {
        info = default;
        var resource = upload.D3DResource;
        ulong address = resource.GPUVirtualAddress;
        if (frame.Stride <= 0 || frame.D3DGPUAddress < address || frame.ElementCount != 1)
            return false;
        ulong relative = frame.D3DGPUAddress - address;
        ulong range = (ulong)frame.Stride;
        ulong capacity = upload.D3DResourceDescription.Width;
        VkBuffer buffer = interop.GetBuffer(resource, out ulong baseOffset);
        ulong offset = checked(baseOffset + relative);
        if (range > limits.maxUniformBufferRange || relative > capacity || range > capacity - relative || offset % limits.minUniformBufferOffsetAlignment != 0 || buffer.Handle == 0)
            return false;
        info = new VkDescriptorBufferInfo { buffer = buffer, offset = offset, range = range };
        return true;
    }

    internal bool TryUniform(PersistentConstantBuffer constant, out VkDescriptorBufferInfo info)
    {
        info = default;
        // Material global data is created from a byte span: stride 1, one element per byte.
        ulong size = (ulong)constant.Stride * (ulong)constant.ElementCount;
        if (size == 0 || size > limits.maxUniformBufferRange)
            return false;
        var buffer = interop.GetBuffer(constant.D3DResource, out ulong offset);
        if (buffer.Handle == 0 || offset % limits.minUniformBufferOffsetAlignment != 0)
            return false;
        info = new VkDescriptorBufferInfo { buffer = buffer, offset = offset, range = size };
        return true;
    }

    internal bool TrySample(ViewLifetime views, ID3D12Resource resource, ShaderResourceViewDescription srv,
        ResourceStates state, out VkDescriptorImageInfo info)
    {
        info = default;
        if (srv.Shader4ComponentMapping != ShaderComponentMapping.Default)
            return false;
        // One slice of an array texture reads like a 2D texture (Texture2DSlice).
        if (srv.ViewDimension == ShaderResourceViewDimension.Texture2DArray && srv.Texture2DArray.ArraySize == 1 &&
            srv.Texture2DArray.PlaneSlice == 0 && srv.Texture2DArray.ResourceMinLODClamp == 0)
            return TryImage(views, resource, srv.Format, state, srv.Texture2DArray.MostDetailedMip, srv.Texture2DArray.MipLevels,
                VkImageUsageFlags.Sampled, out info, layer: srv.Texture2DArray.FirstArraySlice);
        bool stencil = srv.Format is Format.X32_Typeless_G8X24_UInt or Format.X24_Typeless_G8_UInt;
        return srv.ViewDimension == ShaderResourceViewDimension.Texture2D && srv.Texture2D.PlaneSlice == (stencil ? 1u : 0u) &&
            srv.Texture2D.ResourceMinLODClamp == 0 &&
            TryImage(views, resource, srv.Format, state, srv.Texture2D.MostDetailedMip,
                srv.Texture2D.MipLevels, VkImageUsageFlags.Sampled, out info);
    }

    /// <param name="layers">Layers of an array view from <paramref name="layer"/> on; 0 takes all of them.</param>
    internal bool TryImage(ViewLifetime views, ID3D12Resource resource, Format format, ResourceStates state, uint mip,
        uint levels, VkImageUsageFlags usage, out VkDescriptorImageInfo info, bool cube = false, uint layer = 0, bool array = false,
        uint layers = 0)
    {
        info = default;
        if (resource == null || resource.NativePointer == 0)
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        if (layers == 0)
            layers = cube ? 6u : array ? desc.DepthOrArraySize - layer : 1u;
        if (desc.Dimension != ResourceDimension.Texture2D || (cube ? desc.DepthOrArraySize != 6 : layer >= desc.DepthOrArraySize || layers > desc.DepthOrArraySize - layer) ||
            desc.SampleDescription.Count != 1 || mip >= desc.MipLevels || levels == 0)
            return false;
        var image = interop.GetImage(resource, state, out var layout, out var nativeFormat);
        VkFormat viewFormat = FormatForView(format, nativeFormat);
        if (image.Handle == 0 || !SupportsView(usage, layout))
            return false;
        VkImageAspectFlags aspect = VkImageAspectFlags.Color;
        if (usage == VkImageUsageFlags.Sampled && IsDepthView(format, nativeFormat))
        {
            aspect = VkImageAspectFlags.Depth;
            viewFormat = nativeFormat;
        }
        else if (usage == VkImageUsageFlags.Sampled && format is Format.X32_Typeless_G8X24_UInt or Format.X24_Typeless_G8_UInt &&
            nativeFormat is VkFormat.D32SfloatS8Uint or VkFormat.D24UnormS8Uint)
        {
            aspect = VkImageAspectFlags.Stencil;
            viewFormat = nativeFormat;
        }
        if (viewFormat == VkFormat.Undefined)
            return false;

        var create = new VkImageViewCreateInfo
        {
            image = image, viewType = cube ? VkImageViewType.ImageCube : array ? VkImageViewType.Image2DArray : VkImageViewType.Image2D,
            format = viewFormat,
            subresourceRange = new VkImageSubresourceRange(aspect, mip,
                Math.Min(levels, (uint)desc.MipLevels - mip), layer, layers),
        };
        info = new VkDescriptorImageInfo { imageView = views.Get(create, usage, resource), imageLayout = layout };
        return true;
    }

    private static bool IsDepthView(Format format, VkFormat nativeFormat) => format switch
    {
        Format.R32_Float or Format.R32_Float_X8X24_Typeless =>
            nativeFormat is VkFormat.D32Sfloat or VkFormat.D32SfloatS8Uint,
        Format.R24_UNorm_X8_Typeless =>
            nativeFormat is VkFormat.X8D24UnormPack32 or VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint,
        Format.R16_UNorm => nativeFormat == VkFormat.D16Unorm,
        _ => false,
    };

    private static bool SupportsView(VkImageUsageFlags usage, VkImageLayout layout) => usage switch
    {
        VkImageUsageFlags.Storage => layout == VkImageLayout.General,
        VkImageUsageFlags.ColorAttachment => layout is VkImageLayout.ColorAttachmentOptimal or VkImageLayout.General,
        VkImageUsageFlags.Sampled => layout is VkImageLayout.ShaderReadOnlyOptimal or VkImageLayout.General or
            VkImageLayout.DepthStencilReadOnlyOptimal or VkImageLayout.DepthReadOnlyOptimal,
        _ => false,
    };

    internal static VkFormat FormatForView(Format format, VkFormat nativeFormat) =>
        VkFormats.ForView(format, nativeFormat);

    internal bool TryStorage(ID3D12Resource resource, ulong offset, ulong size, out VkDescriptorBufferInfo info)
    {
        info = default;
        if (resource == null || resource.NativePointer == 0)
            return false;
        var desc = Vkd3dInterop.GetDescription(resource);
        if (desc.Dimension != ResourceDimension.Buffer || size == 0 || offset > desc.Width ||
            size > desc.Width - offset || size > limits.maxStorageBufferRange)
            return false;
        VkBuffer buffer = interop.GetBuffer(resource, out ulong baseOffset);
        ulong absolute = checked(baseOffset + offset);
        if (buffer.Handle == 0 || absolute % limits.minStorageBufferOffsetAlignment != 0)
            return false;
        info = new VkDescriptorBufferInfo { buffer = buffer, offset = absolute, range = size };
        return true;
    }

    private static void Check(VkResult status, string operation)
    {
        if (status != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {status}.");
    }

    internal sealed class ViewLifetime(VkDeviceApi api, VkDevice device) : INonpooledGPUResource
    {
        private readonly List<(VkImageView View, nint Resource, GameVulkanFinalImage Owner)> _views = new(4);

        internal int Count => _views.Count;

        /// <summary>An image in the resource table keeps its views. Others get a view for this recording only.</summary>
        internal VkImageView Get(VkImageViewCreateInfo create, VkImageUsageFlags usage, ID3D12Resource resource)
        {
            if (VkResourceTable.Shared.TryImage(resource.NativePointer, out var owned, out _))
                return owned.View(create, usage);
            var viewUsage = new VkImageViewUsageCreateInfo { usage = usage };
            create.pNext = &viewUsage;
            Check(api.vkCreateImageView(device, &create, null, out var view), "create a render pass image view");
            Retain(view, resource);
            return view;
        }

        internal void Retain(VkImageView view, ID3D12Resource resource)
        {
            Vendor.FrameCounters.Live(1);
            if (NativeFinalImagePatch.TryGet(resource, out var owner))
            {
                owner.RetainView();
                _views.Add((view, 0, owner));
                return;
            }
            nint pointer = resource.NativePointer;
            nint* vtable = *(nint**)pointer;
            ((delegate* unmanaged<nint, uint>)vtable[1])(pointer);
            _views.Add((view, pointer, null));
        }

        public void GPUDispose()
        {
            Vendor.FrameCounters.Live(-_views.Count);
            foreach (var (view, pointer, owner) in _views)
            {
                api.vkDestroyImageView(device, view, null);
                if (owner != null)
                    owner.ReleaseView();
                else
                {
                    nint* vtable = *(nint**)pointer;
                    ((delegate* unmanaged<nint, uint>)vtable[2])(pointer);
                }
            }
            _views.Clear();
        }
    }
}
