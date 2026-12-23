// Creates an FSR upscaler on a test-owned Vulkan device, upscales a flat colour and checks the output.
// Exit 77: no Vulkan device (skip).
// With a number: that many context changes between two sizes, 12 frames each and 3 in flight, on a device with
// descriptor buffers like the game's. Exit 1 when the device is lost.
#include "../se2vk_ffx.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>

#define CHECK(x) do { VkResult r_ = (x); if (r_ != VK_SUCCESS) { std::printf("%s failed: %d\n", #x, r_); return 1; } } while (0)

static VkDevice dev;
static VkPhysicalDeviceMemoryProperties memProps;

static uint32_t MemoryType(uint32_t bits, VkMemoryPropertyFlags flags)
{
    for (uint32_t i = 0; i < memProps.memoryTypeCount; i++)
        if ((bits & (1u << i)) && (memProps.memoryTypes[i].propertyFlags & flags) == flags)
            return i;
    return 0;
}

struct Image { VkImage image; VkDeviceMemory memory; VkFormat format; uint32_t w, h; };

static Image MakeImage(VkFormat format, uint32_t w, uint32_t h, VkImageUsageFlags usage)
{
    Image out{ VK_NULL_HANDLE, VK_NULL_HANDLE, format, w, h };
    VkImageCreateInfo info{ VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
    info.imageType = VK_IMAGE_TYPE_2D; info.format = format; info.extent = { w, h, 1 }; info.mipLevels = 1; info.arrayLayers = 1;
    info.samples = VK_SAMPLE_COUNT_1_BIT; info.tiling = VK_IMAGE_TILING_OPTIMAL; info.usage = usage;
    vkCreateImage(dev, &info, nullptr, &out.image);
    VkMemoryRequirements req; vkGetImageMemoryRequirements(dev, out.image, &req);
    VkMemoryAllocateInfo alloc{ VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, req.size, MemoryType(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) };
    vkAllocateMemory(dev, &alloc, nullptr, &out.memory);
    vkBindImageMemory(dev, out.image, out.memory, 0);
    return out;
}

static void FreeImage(Image& i) { vkDestroyImage(dev, i.image, nullptr); vkFreeMemory(dev, i.memory, nullptr); }

struct Upscaler { void* fsr; uint32_t w, h; Image images[5]; bool cleared; };

static int Resizes(int changes, VkInstance instance, VkPhysicalDevice phys, VkQueue queue)
{
    const int InFlight = 3, FramesPerSize = 12, RetireFrames = 8;
    VkCommandPoolCreateInfo pci{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, nullptr, VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT };
    VkCommandPool pool; CHECK(vkCreateCommandPool(dev, &pci, nullptr, &pool));
    VkCommandBufferAllocateInfo cai{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, nullptr, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, InFlight };
    VkCommandBuffer cmds[InFlight]; CHECK(vkAllocateCommandBuffers(dev, &cai, cmds));
    VkFence fences[InFlight];
    VkFenceCreateInfo fci{ VK_STRUCTURE_TYPE_FENCE_CREATE_INFO, nullptr, VK_FENCE_CREATE_SIGNALED_BIT };
    for (VkFence& f : fences) CHECK(vkCreateFence(dev, &fci, nullptr, &f));
    Upscaler now{}, old{};
    for (int frame = 0; frame < changes * FramesPerSize; frame++)
    {
        VkCommandBuffer cmd = cmds[frame % InFlight];
        CHECK(vkWaitForFences(dev, 1, &fences[frame % InFlight], VK_TRUE, UINT64_MAX));
        CHECK(vkResetFences(dev, 1, &fences[frame % InFlight]));
        if (frame % FramesPerSize == RetireFrames && old.fsr)
        {
            SE2VKFfx_Destroy(old.fsr);
            for (Image& i : old.images) FreeImage(i);
            old = {};
        }
        if (frame % FramesPerSize == 0)
        {
            old = now;
            bool small = frame / FramesPerSize % 2 == 0;
            now = { nullptr, small ? 1600u : 1920u, small ? 900u : 1080u };
            uint32_t result = SE2VKFfx_Create(instance, phys, dev, 1, 0x59, now.w, now.h, now.w, now.h, &now.fsr);
            if (result) { std::printf("create %d: %u\n", frame, result); return 1; }
            auto sampled = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
            now.images[0] = MakeImage(VK_FORMAT_B10G11R11_UFLOAT_PACK32, now.w, now.h, sampled | VK_IMAGE_USAGE_STORAGE_BIT);
            now.images[1] = MakeImage(VK_FORMAT_D32_SFLOAT_S8_UINT, now.w, now.h, sampled | VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT);
            now.images[2] = MakeImage(VK_FORMAT_R16G16_SFLOAT, now.w, now.h, sampled);
            now.images[3] = MakeImage(VK_FORMAT_R32_SFLOAT, 1, 1, sampled);
            now.images[4] = MakeImage(VK_FORMAT_B10G11R11_UFLOAT_PACK32, now.w, now.h, sampled | VK_IMAGE_USAGE_STORAGE_BIT);
        }
        VkCommandBufferBeginInfo begin{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
        CHECK(vkBeginCommandBuffer(cmd, &begin));
        if (!now.cleared)
        {
            now.cleared = true;
            VkImageMemoryBarrier barriers[5];
            for (int i = 0; i < 5; i++)
            {
                VkImageAspectFlags aspect = i == 1 ? VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
                barriers[i] = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER, nullptr, 0, VK_ACCESS_TRANSFER_WRITE_BIT, VK_IMAGE_LAYOUT_UNDEFINED,
                    VK_IMAGE_LAYOUT_GENERAL, VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, now.images[i].image, { aspect, 0, 1, 0, 1 } };
            }
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 5, barriers);
            VkImageSubresourceRange color{ VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 }, ds{ VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, 1 };
            VkClearColorValue grey{ { 0.25f, 0.5f, 0.75f, 1 } }, zero{}, one{ { 1, 1, 1, 1 } };
            VkClearDepthStencilValue far{ 0, 0 };
            vkCmdClearColorImage(cmd, now.images[0].image, VK_IMAGE_LAYOUT_GENERAL, &grey, 1, &color);
            vkCmdClearDepthStencilImage(cmd, now.images[1].image, VK_IMAGE_LAYOUT_GENERAL, &far, 1, &ds);
            vkCmdClearColorImage(cmd, now.images[2].image, VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &color);
            vkCmdClearColorImage(cmd, now.images[3].image, VK_IMAGE_LAYOUT_GENERAL, &one, 1, &color);
        }
        VkMemoryBarrier all{ VK_STRUCTURE_TYPE_MEMORY_BARRIER, nullptr, VK_ACCESS_MEMORY_WRITE_BIT, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT };
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 1, &all, 0, nullptr, 0, nullptr);
        auto img = [](const Image& i) { return SE2VKFfx_Image{ i.image, i.format, i.w, i.h, 1, VK_IMAGE_LAYOUT_GENERAL }; };
        SE2VKFfx_DispatchParams p{};
        p.color = img(now.images[0]); p.depth = img(now.images[1]); p.motionVectors = img(now.images[2]);
        p.exposure = img(now.images[3]); p.output = img(now.images[4]);
        p.motionVectorScaleX = p.motionVectorScaleY = 1;
        p.renderWidth = p.upscaleWidth = now.w; p.renderHeight = p.upscaleHeight = now.h;
        p.frameTimeDeltaMs = 16.6f; p.preExposure = 1; p.cameraNear = 1e9f; p.cameraFar = 0.1f; p.cameraFovAngleVertical = 1.2f;
        p.viewSpaceToMetersFactor = 1; p.reset = frame % FramesPerSize == 0; p.enableSharpening = 1; p.sharpness = 0.5f;
        uint32_t result = SE2VKFfx_Dispatch(now.fsr, cmd, &p);
        if (result) { std::printf("dispatch %d: %u\n", frame, result); return 1; }
        CHECK(vkEndCommandBuffer(cmd));
        VkSubmitInfo submit{ VK_STRUCTURE_TYPE_SUBMIT_INFO }; submit.commandBufferCount = 1; submit.pCommandBuffers = &cmd;
        VkResult r = vkQueueSubmit(queue, 1, &submit, fences[frame % InFlight]);
        if (r != VK_SUCCESS) { std::printf("frame %d, size change %d: submit %d\n", frame, frame / FramesPerSize, r); return 1; }
    }
    CHECK(vkDeviceWaitIdle(dev));
    std::printf("%d size changes, device fine\n", changes);
    return 0;
}

int main(int argc, char** argv)
{
    VkApplicationInfo app{ VK_STRUCTURE_TYPE_APPLICATION_INFO }; app.apiVersion = VK_API_VERSION_1_3;
    VkInstanceCreateInfo ici{ VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO }; ici.pApplicationInfo = &app;
    VkInstance instance;
    if (vkCreateInstance(&ici, nullptr, &instance) != VK_SUCCESS) return 77;
    uint32_t count = 1; VkPhysicalDevice phys;
    if (vkEnumeratePhysicalDevices(instance, &count, &phys) < 0 || count == 0) return 77;
    vkGetPhysicalDeviceMemoryProperties(phys, &memProps);
    float priority = 1;
    VkDeviceQueueCreateInfo qci{ VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO }; qci.queueCount = 1; qci.pQueuePriorities = &priority;
    VkPhysicalDeviceVulkan12Features f12{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES };
    f12.shaderFloat16 = VK_TRUE; f12.storageBuffer8BitAccess = VK_TRUE;
    VkPhysicalDeviceVulkan11Features f11{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES, &f12 };
    f11.storageBuffer16BitAccess = VK_TRUE;
    VkPhysicalDeviceVulkan13Features f13{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES, &f11 };
    f13.subgroupSizeControl = VK_TRUE; f13.computeFullSubgroups = VK_TRUE;
    VkPhysicalDeviceFeatures2 features{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &f13 };
    features.features.shaderInt16 = VK_TRUE; features.features.shaderImageGatherExtended = VK_TRUE;
    features.features.shaderStorageImageWriteWithoutFormat = VK_TRUE;
    const char* extensions[] = { VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME, VK_EXT_DESCRIPTOR_BUFFER_EXTENSION_NAME };
    VkPhysicalDeviceDescriptorBufferFeaturesEXT descriptorBuffer{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_BUFFER_FEATURES_EXT };
    descriptorBuffer.descriptorBuffer = descriptorBuffer.descriptorBufferPushDescriptors = VK_TRUE;
    if (argc > 1) { f12.bufferDeviceAddress = VK_TRUE; f12.pNext = &descriptorBuffer; }
    VkDeviceCreateInfo dci{ VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, &features }; dci.queueCreateInfoCount = 1; dci.pQueueCreateInfos = &qci;
    dci.enabledExtensionCount = argc > 1 ? 2 : 1; dci.ppEnabledExtensionNames = extensions;
    CHECK(vkCreateDevice(phys, &dci, nullptr, &dev));
    VkQueue queue; vkGetDeviceQueue(dev, 0, 0, &queue);
    if (argc > 1) return Resizes(std::atoi(argv[1]), instance, phys, queue);

    const uint32_t rw = 960, rh = 540, ow = 1920, oh = 1080;
    void* fsr = nullptr;
    uint32_t result = SE2VKFfx_Create(instance, phys, dev, 0, 1 | 8 | 16 | 64, rw, rh, ow, oh, &fsr);
    std::printf("create: %u\n", result);
    if (result) return 1;

    auto sampled = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    Image color = MakeImage(VK_FORMAT_B10G11R11_UFLOAT_PACK32, rw, rh, sampled | VK_IMAGE_USAGE_STORAGE_BIT);
    Image depth = MakeImage(VK_FORMAT_D32_SFLOAT_S8_UINT, rw, rh, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT);
    Image motion = MakeImage(VK_FORMAT_R16G16_SFLOAT, rw, rh, sampled);
    Image exposure = MakeImage(VK_FORMAT_R32_SFLOAT, 1, 1, sampled);
    Image output = MakeImage(VK_FORMAT_B10G11R11_UFLOAT_PACK32, ow, oh, VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT);
    VkBufferCreateInfo bci{ VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO }; bci.size = (VkDeviceSize)ow * oh * 4; bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    VkBuffer readback; vkCreateBuffer(dev, &bci, nullptr, &readback);
    VkMemoryRequirements req; vkGetBufferMemoryRequirements(dev, readback, &req);
    VkMemoryAllocateInfo alloc{ VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, req.size,
        MemoryType(req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) };
    VkDeviceMemory readbackMemory; vkAllocateMemory(dev, &alloc, nullptr, &readbackMemory); vkBindBufferMemory(dev, readback, readbackMemory, 0);

    VkCommandPoolCreateInfo pci{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO }; VkCommandPool pool; vkCreateCommandPool(dev, &pci, nullptr, &pool);
    VkCommandBufferAllocateInfo cai{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, nullptr, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1 };
    VkCommandBuffer cmd; vkAllocateCommandBuffers(dev, &cai, &cmd);
    VkCommandBufferBeginInfo begin{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };

    // Inputs to GENERAL with known contents; the output stays UNDEFINED-cleared to GENERAL.
    vkBeginCommandBuffer(cmd, &begin);
    Image* all[] = { &color, &depth, &motion, &exposure, &output };
    std::vector<VkImageMemoryBarrier> barriers;
    for (Image* i : all)
    {
        VkImageMemoryBarrier b{ VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER }; b.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        b.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED; b.newLayout = VK_IMAGE_LAYOUT_GENERAL; b.image = i->image;
        b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        b.subresourceRange = { (VkImageAspectFlags)(i == &depth ? VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT : VK_IMAGE_ASPECT_COLOR_BIT), 0, 1, 0, 1 };
        barriers.push_back(b);
    }
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, (uint32_t)barriers.size(), barriers.data());
    VkImageSubresourceRange color0{ VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
    VkClearColorValue grey{ { 0.25f, 0.5f, 0.75f, 1 } }, zero{}, one{ { 1, 1, 1, 1 } };
    vkCmdClearColorImage(cmd, color.image, VK_IMAGE_LAYOUT_GENERAL, &grey, 1, &color0);
    vkCmdClearColorImage(cmd, motion.image, VK_IMAGE_LAYOUT_GENERAL, &zero, 1, &color0);
    vkCmdClearColorImage(cmd, exposure.image, VK_IMAGE_LAYOUT_GENERAL, &one, 1, &color0);
    VkClearDepthStencilValue far{ 0, 0 }; VkImageSubresourceRange ds{ VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, 0, 1, 0, 1 };
    vkCmdClearDepthStencilImage(cmd, depth.image, VK_IMAGE_LAYOUT_GENERAL, &far, 1, &ds);
    VkMemoryBarrier mb{ VK_STRUCTURE_TYPE_MEMORY_BARRIER, nullptr, VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_SHADER_READ_BIT };
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, 1, &mb, 0, nullptr, 0, nullptr);

    auto img = [](const Image& i) { return SE2VKFfx_Image{ i.image, i.format, i.w, i.h, 1, VK_IMAGE_LAYOUT_GENERAL }; };
    SE2VKFfx_DispatchParams p{};
    p.color = img(color); p.depth = img(depth); p.motionVectors = img(motion); p.exposure = img(exposure); p.output = img(output);
    p.motionVectorScaleX = p.motionVectorScaleY = 1; p.renderWidth = rw; p.renderHeight = rh; p.upscaleWidth = ow; p.upscaleHeight = oh;
    p.frameTimeDeltaMs = 16.6f; p.preExposure = 1; p.cameraNear = 1e9f; p.cameraFar = 0.1f; p.cameraFovAngleVertical = 1.2f;
    p.viewSpaceToMetersFactor = 1; p.reset = 1;
    // The backend recycles per-frame views after FFX_MAX_QUEUED_FRAMES (4) dispatches: stay below that in one command buffer.
    const int frames = 3;
    for (int f = 0; f < frames; f++)
    {
        result = SE2VKFfx_Dispatch(fsr, cmd, &p);
        p.reset = 0;
        if (result) { std::printf("dispatch %d: %u\n", f, result); return 1; }
    }
    VkMemoryBarrier mb2{ VK_STRUCTURE_TYPE_MEMORY_BARRIER, nullptr, VK_ACCESS_SHADER_WRITE_BIT, VK_ACCESS_TRANSFER_READ_BIT };
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &mb2, 0, nullptr, 0, nullptr);
    VkBufferImageCopy copy{}; copy.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 }; copy.imageExtent = { ow, oh, 1 };
    vkCmdCopyImageToBuffer(cmd, output.image, VK_IMAGE_LAYOUT_GENERAL, readback, 1, &copy);
    vkEndCommandBuffer(cmd);
    VkSubmitInfo submit{ VK_STRUCTURE_TYPE_SUBMIT_INFO }; submit.commandBufferCount = 1; submit.pCommandBuffers = &cmd;
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE));
    CHECK(vkQueueWaitIdle(queue));

    uint32_t* pixels; vkMapMemory(dev, readbackMemory, 0, VK_WHOLE_SIZE, 0, (void**)&pixels);
    auto unpack = [](uint32_t bits, int mantissa) { int e = (bits >> mantissa) & 31, m = bits & ((1 << mantissa) - 1);
        return e == 0 ? m / float(1 << mantissa) / 16384.f : (1 + m / float(1 << mantissa)) * (e >= 15 ? float(1 << (e - 15)) : 1.f / float(1 << (15 - e))); };
    int bad = 0;
    for (uint32_t i : { 0u, ow * oh / 2 + ow / 2, ow * oh - 1 })
    {
        uint32_t v = pixels[i];
        float r = unpack(v & 2047, 6), g = unpack((v >> 11) & 2047, 6), b = unpack(v >> 22, 5);
        std::printf("pixel %u: %.3f %.3f %.3f\n", i, r, g, b);
        if (r < 0.2f || r > 0.3f || g < 0.45f || g > 0.55f || b < 0.7f || b > 0.8f) bad++;
    }
    std::printf("release: %u\n", SE2VKFfx_Destroy(fsr));
    return bad ? 1 : 0;
}
