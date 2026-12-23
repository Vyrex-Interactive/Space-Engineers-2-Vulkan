// SE2VKFfx: AMD FidelityFX FSR 3.1 upscaler on Vulkan images, for SE2VK.
// Built on the FidelityFX SDK v1.1.4 VK backend (MIT). See docs/vendor-upscalers.md.
#pragma once

#include <stdint.h>
#include <vulkan/vulkan.h>

#if defined(_WIN32)
#define SE2VKFFX_API __declspec(dllexport)
#else
#define SE2VKFFX_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Return codes are ffx-api codes: 0 is success.
typedef struct SE2VKFfx_Image {
    VkImage image;          // VK_NULL_HANDLE for an absent optional input
    VkFormat format;
    uint32_t width;
    uint32_t height;
    uint32_t mipCount;
    VkImageLayout layout;   // current layout; the image is returned in it
} SE2VKFfx_Image;

typedef struct SE2VKFfx_DispatchParams {
    SE2VKFfx_Image color, depth, motionVectors, exposure, reactive, transparencyAndComposition, output;
    float jitterX, jitterY;
    float motionVectorScaleX, motionVectorScaleY;
    uint32_t renderWidth, renderHeight;
    uint32_t upscaleWidth, upscaleHeight;
    int32_t enableSharpening;
    float sharpness;
    float frameTimeDeltaMs;
    float preExposure;
    int32_t reset;
    float cameraNear, cameraFar, cameraFovAngleVertical;
    float viewSpaceToMetersFactor;
    uint32_t flags;         // ffx-api FFX_UPSCALE_FLAG_* (dispatch)
} SE2VKFfx_DispatchParams;

SE2VKFFX_API uint32_t SE2VKFfx_DispatchParamsSize(void);
SE2VKFFX_API const char* SE2VKFfx_Version(void);
// flags are ffx-api FFX_UPSCALE_ENABLE_* values, as passed to ffxCreateContext. descriptorBuffers: the device has
// VK_EXT_descriptor_buffer enabled (vkd3d-proton). The device needs push descriptors either way.
SE2VKFFX_API uint32_t SE2VKFfx_Create(VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device, uint32_t descriptorBuffers, uint32_t flags,
    uint32_t maxRenderWidth, uint32_t maxRenderHeight, uint32_t maxUpscaleWidth, uint32_t maxUpscaleHeight, void** context);
SE2VKFFX_API uint32_t SE2VKFfx_Dispatch(void* context, VkCommandBuffer commandBuffer, const SE2VKFfx_DispatchParams* params);
SE2VKFFX_API uint32_t SE2VKFfx_Destroy(void* context);

#ifdef __cplusplus
}
#endif
