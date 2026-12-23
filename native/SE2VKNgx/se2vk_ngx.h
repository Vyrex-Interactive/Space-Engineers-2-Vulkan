#pragma once
#include <stddef.h>
#include <stdint.h>
#include <vulkan/vulkan.h>

#ifdef __cplusplus
#define SE2VKNGX_EXTERN extern "C"
#else
#define SE2VKNGX_EXTERN
#endif
#if defined(_WIN32)
#ifdef SE2VKNGX_BUILD
#define SE2VKNGX_API SE2VKNGX_EXTERN __declspec(dllexport)
#else
#define SE2VKNGX_API SE2VKNGX_EXTERN __declspec(dllimport)
#endif
#else
#define SE2VKNGX_API SE2VKNGX_EXTERN __attribute__((visibility("default")))
#endif

// Every function returns an NVSDK_NGX_Result. Failed when (result & 0xFFF00000) == 0xBAD00000.
// NGX is not thread safe: call everything from the render thread.
// One NGX instance per process: while the game's own NvNgxWrapper path (vkd3d-proton) is live, do not call SE2VKNgx_Init.
// appDataPath is UTF-8; null or "" means the platform default (Linux: $XDG_CACHE_HOME/SpaceEngineers2/NGX).

typedef struct SE2VKNgx_Image
{
    VkImage image;          // VK_NULL_HANDLE = input not provided
    VkImageView view;
    VkFormat format;
    uint32_t width;
    uint32_t height;
    uint32_t readWrite;     // 1 for the output image
    VkImageLayout layout;   // current layout; evaluate moves it to GENERAL for NGX and back
} SE2VKNgx_Image;

typedef struct SE2VKNgx_DlssEval
{
    SE2VKNgx_Image color;
    SE2VKNgx_Image output;
    SE2VKNgx_Image depth;
    SE2VKNgx_Image motionVectors;
    SE2VKNgx_Image exposure;
    float jitterOffsetX;
    float jitterOffsetY;
    float motionVectorScaleX;
    float motionVectorScaleY;
    uint32_t renderWidth;
    uint32_t renderHeight;
    float preExposure;
    float sharpness;
    float frameTimeDeltaMs;
    int32_t reset;
} SE2VKNgx_DlssEval;

SE2VKNGX_API size_t SE2VKNgx_SizeOfDlssEval(void);

// Call before vkCreateInstance / vkCreateDevice. The arrays stay owned by NGX.
SE2VKNGX_API uint32_t SE2VKNgx_GetInstanceExtensions(const char* projectId, const char* engineVersion, const char* appDataPath,
    uint32_t* count, const VkExtensionProperties** extensions);
SE2VKNGX_API uint32_t SE2VKNgx_GetDeviceExtensions(VkInstance instance, VkPhysicalDevice physicalDevice,
    const char* projectId, const char* engineVersion, const char* appDataPath,
    uint32_t* count, const VkExtensionProperties** extensions);

SE2VKNGX_API uint32_t SE2VKNgx_Init(const char* projectId, const char* engineVersion, const char* appDataPath,
    VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device);
SE2VKNGX_API uint32_t SE2VKNgx_IsDlssAvailable(int32_t* available, int32_t* needsUpdatedDriver);
SE2VKNGX_API uint32_t SE2VKNgx_GetOptimalSettings(uint32_t displayWidth, uint32_t displayHeight, int32_t perfQuality,
    uint32_t* optimalWidth, uint32_t* optimalHeight, uint32_t* maxWidth, uint32_t* maxHeight,
    uint32_t* minWidth, uint32_t* minHeight, float* sharpness);

// The feature owns its NGX parameter map. Release it with SE2VKNgx_ReleaseDlss once the GPU is done with it.
SE2VKNGX_API uint32_t SE2VKNgx_CreateDlss(VkCommandBuffer commandBuffer, uint32_t renderWidth, uint32_t renderHeight,
    uint32_t displayWidth, uint32_t displayHeight, int32_t perfQuality, int32_t createFlags, void** feature);
SE2VKNGX_API uint32_t SE2VKNgx_EvaluateDlss(VkCommandBuffer commandBuffer, void* feature, const SE2VKNgx_DlssEval* eval);
SE2VKNGX_API uint32_t SE2VKNgx_ReleaseDlss(void* feature);
SE2VKNGX_API uint32_t SE2VKNgx_Shutdown(void);
