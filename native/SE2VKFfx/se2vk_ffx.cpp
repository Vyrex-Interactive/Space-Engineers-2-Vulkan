#include "se2vk_ffx.h"

#include <FidelityFX/host/ffx_fsr3upscaler.h>
#include <FidelityFX/host/backends/vk/ffx_vk.h>
#include <ffx_api/ffx_upscale.h>

#include <cstdlib>
#include <cstring>
#include <new>

namespace {

// ffx-api return codes, which the game's FSR code reports.
constexpr uint32_t ReturnOk = 0, ReturnError = 1, ReturnRuntimeError = 3, ReturnMemory = 5, ReturnParameter = 6;

struct Context {
    FfxInterface backend{};
    void* scratch = nullptr;
    FfxFsr3UpscalerContext fsr{};
    // dilatedDepth, dilatedMotionVectors, reconstructedPrevNearestDepth: inputs the FSR 3.1 dispatch needs,
    // owned by the caller of the effect (the ffx-api upscale provider creates them the same way).
    FfxResourceInternal shared[3]{};
    int sharedCount = 0;
    PFN_vkCmdPipelineBarrier cmdPipelineBarrier = nullptr;
};

PFN_vkGetDeviceProcAddr g_getDeviceProcAddr;

// The backend asks for KHR aliases of entry points that are core since Vulkan 1.1 (vkGetBufferMemoryRequirements2KHR).
// vkd3d-proton's device does not enable those extensions, so the alias resolves to null: fall back to the core name.
PFN_vkVoidFunction VKAPI_CALL GetDeviceProcAddr(VkDevice device, const char* name)
{
    PFN_vkVoidFunction function = g_getDeviceProcAddr(device, name);
    size_t length = std::strlen(name);
    if (!function && length > 3 && length < 128 && std::strcmp(name + length - 3, "KHR") == 0)
    {
        char core[128];
        std::memcpy(core, name, length - 3);
        core[length - 3] = 0;
        function = g_getDeviceProcAddr(device, core);
    }
    return function;
}

uint32_t ConvertCreateFlags(uint32_t apiFlags)
{
    uint32_t flags = 0;
    if (apiFlags & FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE) flags |= FFX_FSR3UPSCALER_ENABLE_HIGH_DYNAMIC_RANGE;
    if (apiFlags & FFX_UPSCALE_ENABLE_DISPLAY_RESOLUTION_MOTION_VECTORS) flags |= FFX_FSR3UPSCALER_ENABLE_DISPLAY_RESOLUTION_MOTION_VECTORS;
    if (apiFlags & FFX_UPSCALE_ENABLE_MOTION_VECTORS_JITTER_CANCELLATION) flags |= FFX_FSR3UPSCALER_ENABLE_MOTION_VECTORS_JITTER_CANCELLATION;
    if (apiFlags & FFX_UPSCALE_ENABLE_DEPTH_INVERTED) flags |= FFX_FSR3UPSCALER_ENABLE_DEPTH_INVERTED;
    if (apiFlags & FFX_UPSCALE_ENABLE_DEPTH_INFINITE) flags |= FFX_FSR3UPSCALER_ENABLE_DEPTH_INFINITE;
    if (apiFlags & FFX_UPSCALE_ENABLE_AUTO_EXPOSURE) flags |= FFX_FSR3UPSCALER_ENABLE_AUTO_EXPOSURE;
    if (apiFlags & FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION) flags |= FFX_FSR3UPSCALER_ENABLE_DYNAMIC_RESOLUTION;
    if (apiFlags & FFX_UPSCALE_ENABLE_DEBUG_CHECKING) flags |= FFX_FSR3UPSCALER_ENABLE_DEBUG_CHECKING;
    return flags;
}

uint32_t FromFfx(FfxErrorCode code)
{
    if (code == FFX_OK) return ReturnOk;
    if (code == FFX_ERROR_INVALID_POINTER || code == FFX_ERROR_INVALID_ARGUMENT || code == FFX_ERROR_INVALID_SIZE) return ReturnParameter;
    if (code == FFX_ERROR_OUT_OF_MEMORY) return ReturnMemory;
    if (code == FFX_ERROR_BACKEND_API_ERROR) return ReturnRuntimeError;
    return ReturnError;
}

bool IsDepth(VkFormat format)
{
    return format == VK_FORMAT_D16_UNORM || format == VK_FORMAT_X8_D24_UNORM_PACK32 || format == VK_FORMAT_D32_SFLOAT ||
        format == VK_FORMAT_D16_UNORM_S8_UINT || format == VK_FORMAT_D24_UNORM_S8_UINT || format == VK_FORMAT_D32_SFLOAT_S8_UINT;
}

bool HasStencil(VkFormat format)
{
    return format == VK_FORMAT_D16_UNORM_S8_UINT || format == VK_FORMAT_D24_UNORM_S8_UINT || format == VK_FORMAT_D32_SFLOAT_S8_UINT;
}

// Every input is handed to the backend in GENERAL, which it declares as UNORDERED_ACCESS. The backend moves it to
// what each pass needs and back to GENERAL when the dispatch ends; the caller's layout is restored around that.
FfxResource Wrap(const SE2VKFfx_Image& image, bool output)
{
    if (image.image == VK_NULL_HANDLE)
        return {};
    FfxResourceDescription description{};
    description.type = FFX_RESOURCE_TYPE_TEXTURE2D;
    description.format = ffxGetSurfaceFormatVK(image.format);
    description.width = image.width;
    description.height = image.height;
    description.depth = 1;
    description.mipCount = image.mipCount ? image.mipCount : 1;
    description.flags = FFX_RESOURCE_FLAGS_NONE;
    // The backend picks a depth view format from usage: D32_SFLOAT_S8_UINT needs the stencil flag as well.
    description.usage = output ? (FfxResourceUsage)(FFX_RESOURCE_USAGE_READ_ONLY | FFX_RESOURCE_USAGE_UAV)
        : HasStencil(image.format) ? (FfxResourceUsage)(FFX_RESOURCE_USAGE_DEPTHTARGET | FFX_RESOURCE_USAGE_STENCILTARGET)
        : IsDepth(image.format) ? FFX_RESOURCE_USAGE_DEPTHTARGET : FFX_RESOURCE_USAGE_READ_ONLY;
    return ffxGetResourceVK((void*)image.image, description, L"SE2VK FSR input", FFX_RESOURCE_STATE_UNORDERED_ACCESS);
}

void Transition(Context& context, VkCommandBuffer commands, const SE2VKFfx_DispatchParams& params, bool toGeneral)
{
    const SE2VKFfx_Image* images[] = { &params.color, &params.depth, &params.motionVectors, &params.exposure,
        &params.reactive, &params.transparencyAndComposition, &params.output };
    VkImageMemoryBarrier barriers[7];
    uint32_t count = 0;
    for (const SE2VKFfx_Image* image : images)
    {
        if (image->image == VK_NULL_HANDLE || image->layout == VK_IMAGE_LAYOUT_GENERAL)
            continue;
        VkImageMemoryBarrier& barrier = barriers[count++];
        barrier = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
        barrier.srcAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
        barrier.dstAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
        barrier.oldLayout = toGeneral ? image->layout : VK_IMAGE_LAYOUT_GENERAL;
        barrier.newLayout = toGeneral ? VK_IMAGE_LAYOUT_GENERAL : image->layout;
        barrier.srcQueueFamilyIndex = barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        barrier.image = image->image;
        barrier.subresourceRange.aspectMask = HasStencil(image->format) ? VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT
            : IsDepth(image->format) ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
        barrier.subresourceRange.levelCount = VK_REMAINING_MIP_LEVELS;
        barrier.subresourceRange.layerCount = VK_REMAINING_ARRAY_LAYERS;
    }
    if (count)
        context.cmdPipelineBarrier(commands, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0,
            0, nullptr, 0, nullptr, count, barriers);
}

void Release(Context* context, bool fsrCreated)
{
    for (int i = 0; i < context->sharedCount; i++)
        context->backend.fpDestroyResource(&context->backend, context->shared[i], 0);
    if (fsrCreated)
        ffxFsr3UpscalerContextDestroy(&context->fsr);
    std::free(context->scratch);
    delete context;
}

} // namespace

bool se2vkFfxDescriptorBuffers;

// The VK backend's interface table points at the frame generation swapchain, which this upscaler-only build leaves out.
FfxErrorCode ffxSetFrameGenerationConfigToSwapchainVK(FfxFrameGenerationConfig const*)
{
    return FFX_ERROR_INVALID_ARGUMENT;
}

extern "C" {

SE2VKFFX_API uint32_t SE2VKFfx_DispatchParamsSize(void) { return sizeof(SE2VKFfx_DispatchParams); }

SE2VKFFX_API const char* SE2VKFfx_Version(void) { return "FSR 3.1.4 upscaler (FidelityFX SDK 1.1.4, Vulkan)"; }

SE2VKFFX_API uint32_t SE2VKFfx_Create(VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device, uint32_t descriptorBuffers, uint32_t flags,
    uint32_t maxRenderWidth, uint32_t maxRenderHeight, uint32_t maxUpscaleWidth, uint32_t maxUpscaleHeight, void** out)
{
    if (!instance || !physicalDevice || !device || !out)
        return ReturnParameter;
    *out = nullptr;
    auto getDeviceProcAddr = (PFN_vkGetDeviceProcAddr)vkGetInstanceProcAddr(instance, "vkGetDeviceProcAddr");
    if (!getDeviceProcAddr)
        return ReturnRuntimeError;
    Context* context = new (std::nothrow) Context();
    if (!context)
        return ReturnMemory;
    context->cmdPipelineBarrier = (PFN_vkCmdPipelineBarrier)getDeviceProcAddr(device, "vkCmdPipelineBarrier");

    g_getDeviceProcAddr = getDeviceProcAddr;
    se2vkFfxDescriptorBuffers = descriptorBuffers != 0;
    VkDeviceContext deviceContext = { device, physicalDevice, GetDeviceProcAddr };
    size_t scratchSize = ffxGetScratchMemorySizeVK(physicalDevice, 1);
    // The backend's scratch layout assumes 64-byte alignment (see build-linux.sh).
    scratchSize = (scratchSize + 63) & ~size_t(63);
    context->scratch = std::aligned_alloc(64, scratchSize);
    if (context->scratch)
        std::memset(context->scratch, 0, scratchSize);
    if (!context->scratch || !context->cmdPipelineBarrier)
    {
        uint32_t result = context->scratch ? ReturnRuntimeError : ReturnMemory;
        Release(context, false);
        return result;
    }
    FfxErrorCode code = ffxGetInterfaceVK(&context->backend, ffxGetDeviceVK(&deviceContext), context->scratch, scratchSize, 1);
    if (code != FFX_OK)
    {
        Release(context, false);
        return FromFfx(code);
    }

    FfxFsr3UpscalerContextDescription description{};
    description.flags = ConvertCreateFlags(flags);
    description.maxRenderSize = { maxRenderWidth, maxRenderHeight };
    description.maxUpscaleSize = { maxUpscaleWidth, maxUpscaleHeight };
    description.backendInterface = context->backend;
    code = ffxFsr3UpscalerContextCreate(&context->fsr, &description);
    if (code != FFX_OK)
    {
        Release(context, false);
        return FromFfx(code);
    }

    FfxFsr3UpscalerSharedResourceDescriptions shared{};
    code = ffxFsr3UpscalerGetSharedResourceDescriptions(&context->fsr, &shared);
    const FfxCreateResourceDescription* descriptions[] = { &shared.dilatedDepth, &shared.dilatedMotionVectors, &shared.reconstructedPrevNearestDepth };
    for (int i = 0; code == FFX_OK && i < 3; i++)
    {
        code = context->backend.fpCreateResource(&context->backend, descriptions[i], 0, &context->shared[i]);
        if (code == FFX_OK)
            context->sharedCount++;
    }
    if (code != FFX_OK)
    {
        Release(context, true);
        return FromFfx(code);
    }
    *out = context;
    return ReturnOk;
}

SE2VKFFX_API uint32_t SE2VKFfx_Dispatch(void* handle, VkCommandBuffer commands, const SE2VKFfx_DispatchParams* params)
{
    if (!handle || !commands || !params || params->color.image == VK_NULL_HANDLE || params->output.image == VK_NULL_HANDLE)
        return ReturnParameter;
    Context& context = *static_cast<Context*>(handle);

    FfxFsr3UpscalerDispatchDescription dispatch{};
    dispatch.commandList = ffxGetCommandListVK(commands);
    dispatch.color = Wrap(params->color, false);
    dispatch.depth = Wrap(params->depth, false);
    dispatch.motionVectors = Wrap(params->motionVectors, false);
    dispatch.exposure = Wrap(params->exposure, false);
    dispatch.reactive = Wrap(params->reactive, false);
    dispatch.transparencyAndComposition = Wrap(params->transparencyAndComposition, false);
    dispatch.output = Wrap(params->output, true);
    dispatch.jitterOffset = { params->jitterX, params->jitterY };
    dispatch.motionVectorScale = { params->motionVectorScaleX, params->motionVectorScaleY };
    dispatch.renderSize = { params->renderWidth, params->renderHeight };
    dispatch.upscaleSize = { params->upscaleWidth, params->upscaleHeight };
    dispatch.enableSharpening = params->enableSharpening != 0;
    dispatch.sharpness = params->sharpness;
    dispatch.frameTimeDelta = params->frameTimeDeltaMs;
    dispatch.preExposure = params->preExposure;
    dispatch.reset = params->reset != 0;
    dispatch.cameraNear = params->cameraNear;
    dispatch.cameraFar = params->cameraFar;
    dispatch.cameraFovAngleVertical = params->cameraFovAngleVertical;
    dispatch.viewSpaceToMetersFactor = params->viewSpaceToMetersFactor;
    dispatch.flags = (params->flags & FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW) ? FFX_FSR3UPSCALER_DISPATCH_DRAW_DEBUG_VIEW : 0;
    dispatch.dilatedDepth = context.backend.fpGetResource(&context.backend, context.shared[0]);
    dispatch.dilatedMotionVectors = context.backend.fpGetResource(&context.backend, context.shared[1]);
    dispatch.reconstructedPrevNearestDepth = context.backend.fpGetResource(&context.backend, context.shared[2]);

    Transition(context, commands, *params, true);
    FfxErrorCode code = ffxFsr3UpscalerContextDispatch(&context.fsr, &dispatch);
    Transition(context, commands, *params, false);
    return FromFfx(code);
}

SE2VKFFX_API uint32_t SE2VKFfx_Destroy(void* handle)
{
    if (!handle)
        return ReturnParameter;
    Release(static_cast<Context*>(handle), true);
    return ReturnOk;
}

} // extern "C"
