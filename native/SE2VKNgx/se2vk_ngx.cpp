// NGX DLSS Super Resolution on Vulkan images SE2VK owns. The Vulkan side follows the Linux NvNgxWrapper that already runs DLSS
// on vkd3d-proton's device (SE2.NgxLinux, CometWorks/linux-native-wrappers): GENERAL layout around evaluate, the feature
// snippet searched next to this library, NGX data in the user's cache directory, SE2_NGX_LOG echoing NGX's log to stderr.
#include "se2vk_ngx.h"
#include <nvsdk_ngx_vk.h>
#include <nvsdk_ngx_helpers.h>
#include <nvsdk_ngx_helpers_vk.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#include <sys/stat.h>
#endif

namespace
{
    struct DlssFeature
    {
        NVSDK_NGX_Handle* handle;
        NVSDK_NGX_Parameter* parameters;
    };

    constexpr uint32_t NotInitialized = static_cast<uint32_t>(NVSDK_NGX_Result_FAIL_NotInitialized);
    constexpr uint32_t InvalidParameter = static_cast<uint32_t>(NVSDK_NGX_Result_FAIL_InvalidParameter);
    constexpr uint32_t PlatformError = static_cast<uint32_t>(NVSDK_NGX_Result_FAIL_PlatformError);

    VkDevice g_device = VK_NULL_HANDLE;
    NVSDK_NGX_Parameter* g_capabilities = nullptr;
    PFN_vkCmdPipelineBarrier g_cmdPipelineBarrier = nullptr;
    // NGX keeps pointers into the common info, so the strings live for the process.
    std::wstring g_dataPath;
    std::wstring g_featureDirectory;
    const wchar_t* g_featurePaths[1];
    NVSDK_NGX_FeatureCommonInfo g_common = {};

    std::wstring Widen(const char* utf8)
    {
        std::wstring wide;
#ifdef _WIN32
        int length = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
        if (length > 1)
        {
            wide.resize(length - 1);
            MultiByteToWideChar(CP_UTF8, 0, utf8, -1, wide.data(), length);
        }
#else
        for (const unsigned char* p = reinterpret_cast<const unsigned char*>(utf8); *p;)
        {
            uint32_t c = *p++;
            int extra = c >= 0xF0 ? 3 : c >= 0xE0 ? 2 : c >= 0xC0 ? 1 : 0;
            c &= extra ? 0x3Fu >> extra : 0x7Fu;
            for (; extra && (*p & 0xC0) == 0x80; extra--)
                c = c << 6 | (*p++ & 0x3F);
            wide.push_back(static_cast<wchar_t>(c));
        }
#endif
        return wide;
    }

    std::wstring LibraryDirectory()
    {
#ifdef _WIN32
        HMODULE module = nullptr;
        wchar_t path[MAX_PATH] = {};
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&LibraryDirectory), &module) || !GetModuleFileNameW(module, path, MAX_PATH))
            return L".";
        std::wstring directory = path;
        size_t slash = directory.find_last_of(L"\\/");
#else
        Dl_info info = {};
        if (!dladdr(reinterpret_cast<void*>(&LibraryDirectory), &info) || !info.dli_fname)
            return L".";
        std::wstring directory = Widen(info.dli_fname);
        size_t slash = directory.rfind(L'/');
#endif
        return slash == std::wstring::npos ? L"." : directory.substr(0, slash);
    }

    std::wstring DataPath(const char* requested)
    {
        if (requested && *requested)
            return Widen(requested);
#ifdef _WIN32
        return L".";
#else
        const char* cache = getenv("XDG_CACHE_HOME");
        const char* home = getenv("HOME");
        std::string path = cache && *cache ? cache : home && *home ? std::string(home) + "/.cache" : ".";
        path += "/SpaceEngineers2";
        mkdir(path.c_str(), 0700);
        path += "/NGX";
        mkdir(path.c_str(), 0700);
        return Widen(path.c_str());
#endif
    }

    void NgxLog(const char* message, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature)
    {
        size_t length = strlen(message);
        fprintf(stderr, "[NGX] %s%s", message, length && message[length - 1] == '\n' ? "" : "\n");
    }

    NVSDK_NGX_FeatureDiscoveryInfo DiscoveryInfo(const char* projectId, const char* engineVersion, const char* appDataPath)
    {
        if (!g_device)
        {
            g_dataPath = DataPath(appDataPath);
            g_featureDirectory = LibraryDirectory();
            g_featurePaths[0] = g_featureDirectory.c_str();
            g_common = {};
            g_common.PathListInfo.Path = g_featurePaths;
            g_common.PathListInfo.Length = 1;
            // NGX logs to files in the data path either way; SE2_NGX_LOG=1 (or verbose) also echoes it to stderr.
            const char* logging = getenv("SE2_NGX_LOG");
            if (logging && *logging && strcmp(logging, "0"))
            {
                g_common.LoggingInfo.LoggingCallback = NgxLog;
                g_common.LoggingInfo.MinimumLoggingLevel = strcmp(logging, "verbose") ? NVSDK_NGX_LOGGING_LEVEL_ON : NVSDK_NGX_LOGGING_LEVEL_VERBOSE;
            }
        }

        NVSDK_NGX_FeatureDiscoveryInfo info = {};
        info.SDKVersion = NVSDK_NGX_Version_API;
        info.FeatureID = NVSDK_NGX_Feature_SuperSampling;
        info.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Project_Id;
        info.Identifier.v.ProjectDesc.ProjectId = projectId;
        info.Identifier.v.ProjectDesc.EngineType = NVSDK_NGX_ENGINE_TYPE_CUSTOM;
        info.Identifier.v.ProjectDesc.EngineVersion = engineVersion;
        info.ApplicationDataPath = g_dataPath.c_str();
        info.FeatureInfo = &g_common;
        return info;
    }

    PFN_vkGetInstanceProcAddr LoadVulkanLoader()
    {
#ifdef _WIN32
        HMODULE vulkan = LoadLibraryA("vulkan-1.dll");
        return vulkan ? reinterpret_cast<PFN_vkGetInstanceProcAddr>(GetProcAddress(vulkan, "vkGetInstanceProcAddr")) : nullptr;
#else
        void* vulkan = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
        return vulkan ? reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(vulkan, "vkGetInstanceProcAddr")) : nullptr;
#endif
    }

    bool IsDepthFormat(VkFormat format)
    {
        switch (format)
        {
        case VK_FORMAT_D16_UNORM:
        case VK_FORMAT_X8_D24_UNORM_PACK32:
        case VK_FORMAT_D32_SFLOAT:
        case VK_FORMAT_D16_UNORM_S8_UINT:
        case VK_FORMAT_D24_UNORM_S8_UINT:
        case VK_FORMAT_D32_SFLOAT_S8_UINT:
            return true;
        default:
            return false;
        }
    }

    bool HasStencil(VkFormat format)
    {
        return format == VK_FORMAT_D16_UNORM_S8_UINT || format == VK_FORMAT_D24_UNORM_S8_UINT || format == VK_FORMAT_D32_SFLOAT_S8_UINT;
    }

    VkImageSubresourceRange Range(const SE2VKNgx_Image& image)
    {
        VkImageSubresourceRange range = {};
        range.aspectMask = IsDepthFormat(image.format) ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
        range.levelCount = 1;
        range.layerCount = 1;
        return range;
    }

    NVSDK_NGX_Resource_VK ToResource(const SE2VKNgx_Image& image)
    {
        return NVSDK_NGX_Create_ImageView_Resource_VK(image.view, image.image, Range(image), image.format, image.width, image.height, image.readWrite != 0);
    }

    // NGX reads and writes its resources in GENERAL. A full memory barrier also orders the caller's writes before DLSS and its output after.
    void Transition(VkCommandBuffer commandBuffer, const SE2VKNgx_Image* const* images, int count, bool toGeneral)
    {
        VkImageMemoryBarrier barriers[8];
        uint32_t used = 0;
        for (int i = 0; i < count; i++)
        {
            const SE2VKNgx_Image& image = *images[i];
            if (!image.image || image.layout == VK_IMAGE_LAYOUT_GENERAL)
                continue;
            VkImageMemoryBarrier& barrier = barriers[used++];
            barrier = {VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            barrier.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
            barrier.dstAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
            barrier.oldLayout = toGeneral ? image.layout : VK_IMAGE_LAYOUT_GENERAL;
            barrier.newLayout = toGeneral ? VK_IMAGE_LAYOUT_GENERAL : image.layout;
            barrier.srcQueueFamilyIndex = barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            barrier.image = image.image;
            barrier.subresourceRange = Range(image);
            if (HasStencil(image.format))
                barrier.subresourceRange.aspectMask |= VK_IMAGE_ASPECT_STENCIL_BIT;
        }
        VkMemoryBarrier memory = {VK_STRUCTURE_TYPE_MEMORY_BARRIER, nullptr, VK_ACCESS_MEMORY_WRITE_BIT,
            VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT};
        g_cmdPipelineBarrier(commandBuffer, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 1, &memory, 0, nullptr,
            used, used ? barriers : nullptr);
    }
}

SE2VKNGX_API size_t SE2VKNgx_SizeOfDlssEval(void)
{
    return sizeof(SE2VKNgx_DlssEval);
}

SE2VKNGX_API uint32_t SE2VKNgx_GetInstanceExtensions(const char* projectId, const char* engineVersion, const char* appDataPath,
    uint32_t* count, const VkExtensionProperties** extensions)
{
    NVSDK_NGX_FeatureDiscoveryInfo info = DiscoveryInfo(projectId, engineVersion, appDataPath);
    VkExtensionProperties* list = nullptr;
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_GetFeatureInstanceExtensionRequirements(&info, count, &list);
    *extensions = list;
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_GetDeviceExtensions(VkInstance instance, VkPhysicalDevice physicalDevice,
    const char* projectId, const char* engineVersion, const char* appDataPath,
    uint32_t* count, const VkExtensionProperties** extensions)
{
    NVSDK_NGX_FeatureDiscoveryInfo info = DiscoveryInfo(projectId, engineVersion, appDataPath);
    VkExtensionProperties* list = nullptr;
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_GetFeatureDeviceExtensionRequirements(instance, physicalDevice, &info, count, &list);
    *extensions = list;
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_Init(const char* projectId, const char* engineVersion, const char* appDataPath,
    VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device)
{
    if (g_device)
        return static_cast<uint32_t>(NVSDK_NGX_Result_FAIL_FeatureAlreadyExists);
    PFN_vkGetInstanceProcAddr getInstanceProcAddr = LoadVulkanLoader();
    PFN_vkGetDeviceProcAddr getDeviceProcAddr = getInstanceProcAddr
        ? reinterpret_cast<PFN_vkGetDeviceProcAddr>(getInstanceProcAddr(instance, "vkGetDeviceProcAddr")) : nullptr;
    g_cmdPipelineBarrier = getDeviceProcAddr
        ? reinterpret_cast<PFN_vkCmdPipelineBarrier>(getDeviceProcAddr(device, "vkCmdPipelineBarrier")) : nullptr;
    if (!g_cmdPipelineBarrier)
        return PlatformError;

    NVSDK_NGX_FeatureDiscoveryInfo info = DiscoveryInfo(projectId, engineVersion, appDataPath);
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_Init_with_ProjectID(projectId, NVSDK_NGX_ENGINE_TYPE_CUSTOM, engineVersion,
        info.ApplicationDataPath, instance, physicalDevice, device, getInstanceProcAddr, getDeviceProcAddr, &g_common);
    if (NVSDK_NGX_FAILED(result))
        return result;

    // Optimal-settings queries need this map: its callback is missing from a map made by AllocateParameters.
    result = NVSDK_NGX_VULKAN_GetCapabilityParameters(&g_capabilities);
    if (NVSDK_NGX_FAILED(result))
    {
        NVSDK_NGX_VULKAN_Shutdown1(device);
        return result;
    }
    g_device = device;
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_IsDlssAvailable(int32_t* available, int32_t* needsUpdatedDriver)
{
    if (!g_capabilities)
        return NotInitialized;
    *needsUpdatedDriver = 0;
    NVSDK_NGX_Parameter_GetI(g_capabilities, NVSDK_NGX_Parameter_SuperSampling_NeedsUpdatedDriver, needsUpdatedDriver);
    return NVSDK_NGX_Parameter_GetI(g_capabilities, NVSDK_NGX_Parameter_SuperSampling_Available, available);
}

SE2VKNGX_API uint32_t SE2VKNgx_GetOptimalSettings(uint32_t displayWidth, uint32_t displayHeight, int32_t perfQuality,
    uint32_t* optimalWidth, uint32_t* optimalHeight, uint32_t* maxWidth, uint32_t* maxHeight,
    uint32_t* minWidth, uint32_t* minHeight, float* sharpness)
{
    if (!g_capabilities)
        return NotInitialized;
    return NGX_DLSS_GET_OPTIMAL_SETTINGS(g_capabilities, displayWidth, displayHeight, (NVSDK_NGX_PerfQuality_Value)perfQuality,
        optimalWidth, optimalHeight, maxWidth, maxHeight, minWidth, minHeight, sharpness);
}

SE2VKNGX_API uint32_t SE2VKNgx_CreateDlss(VkCommandBuffer commandBuffer, uint32_t renderWidth, uint32_t renderHeight,
    uint32_t displayWidth, uint32_t displayHeight, int32_t perfQuality, int32_t createFlags, void** feature)
{
    *feature = nullptr;
    if (!g_device)
        return NotInitialized;

    DlssFeature* created = new DlssFeature{};
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_AllocateParameters(&created->parameters);
    if (NVSDK_NGX_FAILED(result))
    {
        delete created;
        return result;
    }

    NVSDK_NGX_DLSS_Create_Params create = {};
    create.Feature.InWidth = renderWidth;
    create.Feature.InHeight = renderHeight;
    create.Feature.InTargetWidth = displayWidth;
    create.Feature.InTargetHeight = displayHeight;
    create.Feature.InPerfQualityValue = (NVSDK_NGX_PerfQuality_Value)perfQuality;
    create.InFeatureCreateFlags = createFlags;

    result = NGX_VULKAN_CREATE_DLSS_EXT1(g_device, commandBuffer, 1, 1, &created->handle, created->parameters, &create);
    if (NVSDK_NGX_FAILED(result))
    {
        NVSDK_NGX_VULKAN_DestroyParameters(created->parameters);
        delete created;
        return result;
    }
    *feature = created;
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_EvaluateDlss(VkCommandBuffer commandBuffer, void* feature, const SE2VKNgx_DlssEval* eval)
{
    DlssFeature* dlss = static_cast<DlssFeature*>(feature);
    if (!g_device)
        return NotInitialized;
    if (!dlss || !eval || !eval->color.image || !eval->output.image)
        return InvalidParameter;

    NVSDK_NGX_Resource_VK color = ToResource(eval->color);
    NVSDK_NGX_Resource_VK output = ToResource(eval->output);
    NVSDK_NGX_Resource_VK depth = ToResource(eval->depth);
    NVSDK_NGX_Resource_VK motionVectors = ToResource(eval->motionVectors);
    NVSDK_NGX_Resource_VK exposure = ToResource(eval->exposure);

    NVSDK_NGX_VK_DLSS_Eval_Params params = {};
    params.Feature.pInColor = &color;
    params.Feature.pInOutput = &output;
    params.Feature.InSharpness = eval->sharpness;
    params.pInDepth = eval->depth.image ? &depth : nullptr;
    params.pInMotionVectors = eval->motionVectors.image ? &motionVectors : nullptr;
    params.pInExposureTexture = eval->exposure.image ? &exposure : nullptr;
    params.InJitterOffsetX = eval->jitterOffsetX;
    params.InJitterOffsetY = eval->jitterOffsetY;
    params.InMVScaleX = eval->motionVectorScaleX;
    params.InMVScaleY = eval->motionVectorScaleY;
    params.InRenderSubrectDimensions.Width = eval->renderWidth;
    params.InRenderSubrectDimensions.Height = eval->renderHeight;
    params.InPreExposure = eval->preExposure;
    params.InFrameTimeDeltaInMsec = eval->frameTimeDeltaMs;
    params.InReset = eval->reset;

    const SE2VKNgx_Image* images[] = {&eval->color, &eval->output, &eval->depth, &eval->motionVectors, &eval->exposure};
    Transition(commandBuffer, images, 5, true);
    NVSDK_NGX_Result result = NGX_VULKAN_EVALUATE_DLSS_EXT(commandBuffer, dlss->handle, dlss->parameters, &params);
    Transition(commandBuffer, images, 5, false);
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_ReleaseDlss(void* feature)
{
    DlssFeature* dlss = static_cast<DlssFeature*>(feature);
    if (!dlss)
        return NVSDK_NGX_Result_Success;
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_ReleaseFeature(dlss->handle);
    NVSDK_NGX_VULKAN_DestroyParameters(dlss->parameters);
    delete dlss;
    return result;
}

SE2VKNGX_API uint32_t SE2VKNgx_Shutdown(void)
{
    if (!g_device)
        return NVSDK_NGX_Result_Success;
    NVSDK_NGX_VULKAN_DestroyParameters(g_capabilities);
    g_capabilities = nullptr;
    NVSDK_NGX_Result result = NVSDK_NGX_VULKAN_Shutdown1(g_device);
    g_device = VK_NULL_HANDLE;
    return result;
}
