/* Drives libSE2VKNgx.so on Vulkan images this test owns, the way SE2VK will once the renderer stops using vkd3d-proton:
 * instance and device with NGX's extensions, init, capability probe, optimal settings, feature creation, 16 evaluations
 * from SHADER_READ_ONLY_OPTIMAL inputs, then checks the upscaled output against the flat input colour.
 * Usage: se2vk_ngx_smoke <libSE2VKNgx.so>
 * Exit 0 = PASS, 1 = FAIL, 77 = skipped (no NVIDIA GPU or DLSS unavailable). */
#define VK_NO_PROTOTYPES
#include "se2vk_ngx.h"

#include <dlfcn.h>
#include <math.h>
#include <stdio.h>
#include <string.h>

#define FAILED_NGX(r) (((r) & 0xFFF00000u) == 0xBAD00000u)
#define CHECK(x) do { VkResult vr_ = (x); if (vr_ != VK_SUCCESS) { printf("%s failed: %d\n", #x, (int)vr_); return 1; } } while (0)

static const char *ProjectId = "2c471ea9-be1c-4a56-9188-1abdf09ac0b8";

static size_t (*SizeOfDlssEval)(void);
static uint32_t (*GetInstanceExtensions)(const char *, const char *, const char *, uint32_t *, const VkExtensionProperties **);
static uint32_t (*GetDeviceExtensions)(VkInstance, VkPhysicalDevice, const char *, const char *, const char *, uint32_t *, const VkExtensionProperties **);
static uint32_t (*Init)(const char *, const char *, const char *, VkInstance, VkPhysicalDevice, VkDevice);
static uint32_t (*IsDlssAvailable)(int32_t *, int32_t *);
static uint32_t (*GetOptimalSettings)(uint32_t, uint32_t, int32_t, uint32_t *, uint32_t *, uint32_t *, uint32_t *, uint32_t *, uint32_t *, float *);
static uint32_t (*CreateDlss)(VkCommandBuffer, uint32_t, uint32_t, uint32_t, uint32_t, int32_t, int32_t, void **);
static uint32_t (*EvaluateDlss)(VkCommandBuffer, void *, const SE2VKNgx_DlssEval *);
static uint32_t (*ReleaseDlss)(void *);
static uint32_t (*Shutdown)(void);

static PFN_vkGetInstanceProcAddr gipa;
static VkInstance instance;
static VkPhysicalDevice physical;
static VkDevice device;
static VkQueue queue;
static VkCommandPool pool;
static VkCommandBuffer cmd;
static VkPhysicalDeviceMemoryProperties memory;

#define VKF(name) static PFN_##name name
VKF(vkCreateInstance); VKF(vkEnumeratePhysicalDevices); VKF(vkGetPhysicalDeviceProperties); VKF(vkGetPhysicalDeviceQueueFamilyProperties);
VKF(vkGetPhysicalDeviceMemoryProperties); VKF(vkCreateDevice); VKF(vkGetDeviceQueue); VKF(vkCreateCommandPool); VKF(vkAllocateCommandBuffers);
VKF(vkBeginCommandBuffer); VKF(vkEndCommandBuffer); VKF(vkQueueSubmit); VKF(vkQueueWaitIdle); VKF(vkResetCommandBuffer);
VKF(vkCreateImage); VKF(vkGetImageMemoryRequirements); VKF(vkAllocateMemory); VKF(vkBindImageMemory); VKF(vkCreateImageView);
VKF(vkCreateBuffer); VKF(vkGetBufferMemoryRequirements); VKF(vkBindBufferMemory); VKF(vkMapMemory); VKF(vkCmdPipelineBarrier);
VKF(vkCmdClearColorImage); VKF(vkCmdClearDepthStencilImage); VKF(vkCmdCopyImageToBuffer); VKF(vkDeviceWaitIdle);

static uint32_t memory_type(uint32_t bits, VkMemoryPropertyFlags flags)
{
    for (uint32_t i = 0; i < memory.memoryTypeCount; i++)
        if ((bits & (1u << i)) && (memory.memoryTypes[i].propertyFlags & flags) == flags)
            return i;
    return 0;
}

static int begin(void)
{
    vkResetCommandBuffer(cmd, 0);
    VkCommandBufferBeginInfo info = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, NULL, VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT};
    return vkBeginCommandBuffer(cmd, &info) != VK_SUCCESS;
}

static int submit(void)
{
    vkEndCommandBuffer(cmd);
    VkSubmitInfo info = {VK_STRUCTURE_TYPE_SUBMIT_INFO};
    info.commandBufferCount = 1;
    info.pCommandBuffers = &cmd;
    if (vkQueueSubmit(queue, 1, &info, VK_NULL_HANDLE) != VK_SUCCESS)
        return 1;
    return vkQueueWaitIdle(queue) != VK_SUCCESS;
}

static void transition(VkImage image, VkImageAspectFlags aspect, VkImageLayout from, VkImageLayout to)
{
    VkImageMemoryBarrier b = {VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    b.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
    b.dstAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
    b.oldLayout = from;
    b.newLayout = to;
    b.srcQueueFamilyIndex = b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    b.image = image;
    b.subresourceRange = (VkImageSubresourceRange){aspect, 0, 1, 0, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 0, NULL, 0, NULL, 1, &b);
}

static SE2VKNgx_Image image(VkFormat format, uint32_t w, uint32_t h, VkImageUsageFlags usage, uint32_t readWrite)
{
    SE2VKNgx_Image out = {VK_NULL_HANDLE, VK_NULL_HANDLE, format, w, h, readWrite, VK_IMAGE_LAYOUT_UNDEFINED};
    VkImageCreateInfo info = {VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    info.imageType = VK_IMAGE_TYPE_2D;
    info.format = format;
    info.extent = (VkExtent3D){w, h, 1};
    info.mipLevels = info.arrayLayers = 1;
    info.samples = VK_SAMPLE_COUNT_1_BIT;
    info.tiling = VK_IMAGE_TILING_OPTIMAL;
    info.usage = usage | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    if (vkCreateImage(device, &info, NULL, &out.image) != VK_SUCCESS)
        return out;
    VkMemoryRequirements req;
    vkGetImageMemoryRequirements(device, out.image, &req);
    VkMemoryAllocateInfo alloc = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, req.size, memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)};
    VkDeviceMemory mem;
    vkAllocateMemory(device, &alloc, NULL, &mem);
    vkBindImageMemory(device, out.image, mem, 0);
    VkImageAspectFlags aspect = format == VK_FORMAT_D32_SFLOAT ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
    VkImageViewCreateInfo view = {VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, NULL, 0, out.image, VK_IMAGE_VIEW_TYPE_2D, format, {0}, {aspect, 0, 1, 0, 1}};
    vkCreateImageView(device, &view, NULL, &out.view);
    return out;
}

static float half_to_float(uint16_t h)
{
    int e = (h >> 10) & 31, m = h & 1023;
    float v = e == 0 ? ldexpf(m, -24) : ldexpf(m + 1024, e - 25);
    return h & 0x8000 ? -v : v;
}

#define BIND(name, sym) if (!(*(void **)&name = dlsym(lib, sym))) { printf("missing %s\n", sym); return 1; }
#define VKI(name) *(void **)&name = (void *)gipa(instance, #name)

int main(int argc, char **argv)
{
    if (argc < 2) return 2;
    void *lib = dlopen(argv[1], RTLD_NOW), *vulkan = dlopen("libvulkan.so.1", RTLD_NOW);
    if (!lib || !vulkan) { printf("dlopen: %s\n", dlerror()); return 1; }
    BIND(SizeOfDlssEval, "SE2VKNgx_SizeOfDlssEval"); BIND(GetInstanceExtensions, "SE2VKNgx_GetInstanceExtensions");
    BIND(GetDeviceExtensions, "SE2VKNgx_GetDeviceExtensions"); BIND(Init, "SE2VKNgx_Init"); BIND(IsDlssAvailable, "SE2VKNgx_IsDlssAvailable");
    BIND(GetOptimalSettings, "SE2VKNgx_GetOptimalSettings"); BIND(CreateDlss, "SE2VKNgx_CreateDlss"); BIND(EvaluateDlss, "SE2VKNgx_EvaluateDlss");
    BIND(ReleaseDlss, "SE2VKNgx_ReleaseDlss"); BIND(Shutdown, "SE2VKNgx_Shutdown");
    printf("eval struct: library %zu, test %zu\n", SizeOfDlssEval(), sizeof(SE2VKNgx_DlssEval));
    if (SizeOfDlssEval() != sizeof(SE2VKNgx_DlssEval)) return 1;

    gipa = (PFN_vkGetInstanceProcAddr)dlsym(vulkan, "vkGetInstanceProcAddr");
    VKI(vkCreateInstance);
    uint32_t count = 0;
    const VkExtensionProperties *required = NULL;
    uint32_t r = GetInstanceExtensions(ProjectId, "1.0", NULL, &count, &required);
    printf("instance extensions %#x: %u\n", r, count);
    const char *names[64];
    for (uint32_t i = 0; i < count && i < 64; i++) names[i] = required[i].extensionName;
    VkApplicationInfo app = {VK_STRUCTURE_TYPE_APPLICATION_INFO, NULL, "se2vk_ngx_smoke", 1, "SE2VK", 1, VK_API_VERSION_1_3};
    VkInstanceCreateInfo ici = {VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, NULL, 0, &app, 0, NULL, count, names};
    CHECK(vkCreateInstance(&ici, NULL, &instance));
    VKI(vkEnumeratePhysicalDevices); VKI(vkGetPhysicalDeviceProperties); VKI(vkGetPhysicalDeviceQueueFamilyProperties);
    VKI(vkGetPhysicalDeviceMemoryProperties); VKI(vkCreateDevice);

    VkPhysicalDevice devices[8];
    uint32_t deviceCount = 8;
    vkEnumeratePhysicalDevices(instance, &deviceCount, devices);
    for (uint32_t i = 0; i < deviceCount && !physical; i++)
    {
        VkPhysicalDeviceProperties props;
        vkGetPhysicalDeviceProperties(devices[i], &props);
        if (props.vendorID == 0x10DE) { physical = devices[i]; printf("GPU: %s\n", props.deviceName); }
    }
    if (!physical) { printf("RESULT: SKIP (no NVIDIA GPU)\n"); return 77; }
    vkGetPhysicalDeviceMemoryProperties(physical, &memory);

    r = GetDeviceExtensions(instance, physical, ProjectId, "1.0", NULL, &count, &required);
    printf("device extensions %#x: %u\n", r, count);
    for (uint32_t i = 0; i < count && i < 64; i++) { names[i] = required[i].extensionName; printf("  %s\n", names[i]); }
    VkQueueFamilyProperties families[16];
    uint32_t familyCount = 16, family = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, families);
    while (family < familyCount && !(families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT)) family++;
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, NULL, 0, family, 1, &priority};
    VkPhysicalDeviceVulkan12Features features12 = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES};
    features12.bufferDeviceAddress = VK_TRUE;
    VkDeviceCreateInfo dci = {VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, &features12, 0, 1, &qci, 0, NULL, count, names};
    CHECK(vkCreateDevice(physical, &dci, NULL, &device));
    VKI(vkGetDeviceQueue); VKI(vkCreateCommandPool); VKI(vkAllocateCommandBuffers); VKI(vkBeginCommandBuffer); VKI(vkEndCommandBuffer);
    VKI(vkQueueSubmit); VKI(vkQueueWaitIdle); VKI(vkResetCommandBuffer); VKI(vkCreateImage); VKI(vkGetImageMemoryRequirements);
    VKI(vkAllocateMemory); VKI(vkBindImageMemory); VKI(vkCreateImageView); VKI(vkCreateBuffer); VKI(vkGetBufferMemoryRequirements);
    VKI(vkBindBufferMemory); VKI(vkMapMemory); VKI(vkCmdPipelineBarrier); VKI(vkCmdClearColorImage); VKI(vkCmdClearDepthStencilImage);
    VKI(vkCmdCopyImageToBuffer); VKI(vkDeviceWaitIdle);
    vkGetDeviceQueue(device, family, 0, &queue);
    VkCommandPoolCreateInfo pci = {VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, NULL, VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT, family};
    CHECK(vkCreateCommandPool(device, &pci, NULL, &pool));
    VkCommandBufferAllocateInfo cai = {VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, NULL, pool, VK_COMMAND_BUFFER_LEVEL_PRIMARY, 1};
    CHECK(vkAllocateCommandBuffers(device, &cai, &cmd));

    r = Init(ProjectId, "1.0", NULL, instance, physical, device);
    printf("Init %#x\n", r);
    if (FAILED_NGX(r)) return 1;
    int32_t available = -1, needsDriver = -1;
    r = IsDlssAvailable(&available, &needsDriver);
    printf("IsDlssAvailable %#x: available=%d needsUpdatedDriver=%d\n", r, available, needsDriver);
    if (available != 1) { printf("RESULT: SKIP (DLSS unavailable)\n"); return 77; }
    const uint32_t OW = 2560, OH = 1440;
    uint32_t W = 0, H = 0, xw, xh, nw, nh;
    float sharpness;
    r = GetOptimalSettings(OW, OH, 2 /* Quality */, &W, &H, &xw, &xh, &nw, &nh, &sharpness);
    printf("optimal Quality %#x: %ux%u [%ux%u - %ux%u]\n", r, W, H, nw, nh, xw, xh);
    if (FAILED_NGX(r) || !W) return 1;

    SE2VKNgx_Image color = image(VK_FORMAT_R16G16B16A16_SFLOAT, W, H, 0, 0);
    SE2VKNgx_Image depth = image(VK_FORMAT_D32_SFLOAT, W, H, VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT, 0);
    SE2VKNgx_Image mv = image(VK_FORMAT_R16G16_SFLOAT, W, H, 0, 0);
    SE2VKNgx_Image exposure = image(VK_FORMAT_R32_SFLOAT, 1, 1, 0, 0);
    SE2VKNgx_Image output = image(VK_FORMAT_R16G16B16A16_SFLOAT, OW, OH, VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT, 1);
    if (!color.view || !depth.view || !mv.view || !exposure.view || !output.view) { printf("image creation failed\n"); return 1; }

    VkBufferCreateInfo bci = {VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, NULL, 0, (VkDeviceSize)OW * OH * 8, VK_BUFFER_USAGE_TRANSFER_DST_BIT};
    VkBuffer readback;
    CHECK(vkCreateBuffer(device, &bci, NULL, &readback));
    VkMemoryRequirements req;
    vkGetBufferMemoryRequirements(device, readback, &req);
    VkMemoryAllocateInfo alloc = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, NULL, req.size,
        memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)};
    VkDeviceMemory readbackMemory;
    CHECK(vkAllocateMemory(device, &alloc, NULL, &readbackMemory));
    vkBindBufferMemory(device, readback, readbackMemory, 0);

    begin();
    VkImageSubresourceRange colorRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}, depthRange = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 1, 0, 1};
    SE2VKNgx_Image *colors[] = {&color, &mv, &exposure, &output};
    VkClearColorValue clears[] = {{{0.25f, 0.5f, 0.75f, 1.0f}}, {{0, 0, 0, 0}}, {{1, 0, 0, 0}}, {{0, 0, 0, 0}}};
    for (int i = 0; i < 4; i++)
    {
        transition(colors[i]->image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        vkCmdClearColorImage(cmd, colors[i]->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clears[i], 1, &colorRange);
        transition(colors[i]->image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
        colors[i]->layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    }
    VkClearDepthStencilValue depthClear = {0.5f, 0};
    transition(depth.image, VK_IMAGE_ASPECT_DEPTH_BIT, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
    vkCmdClearDepthStencilImage(cmd, depth.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &depthClear, 1, &depthRange);
    transition(depth.image, VK_IMAGE_ASPECT_DEPTH_BIT, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
    depth.layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

    void *feature = NULL;
    r = CreateDlss(cmd, W, H, OW, OH, 2, 11 /* the game's flags: HDR, low-res MVs, inverted depth */, &feature);
    printf("CreateDlss %#x feature %p\n", r, feature);
    if (submit() || FAILED_NGX(r)) return 1;

    for (int frame = 0; frame < 16; frame++)
    {
        SE2VKNgx_DlssEval eval;
        memset(&eval, 0, sizeof eval);
        eval.color = color; eval.output = output; eval.depth = depth; eval.motionVectors = mv; eval.exposure = exposure;
        eval.jitterOffsetX = (frame & 1) ? 0.25f : -0.25f; eval.jitterOffsetY = (frame & 2) ? 0.25f : -0.25f;
        eval.motionVectorScaleX = eval.motionVectorScaleY = 1;
        eval.renderWidth = W; eval.renderHeight = H; eval.preExposure = 1; eval.frameTimeDeltaMs = 16.6f; eval.reset = frame == 0;
        begin();
        r = EvaluateDlss(cmd, feature, &eval);
        if (submit() || FAILED_NGX(r)) { printf("Evaluate frame %d: %#x\n", frame, r); return 1; }
    }
    printf("16 evaluations OK\n");

    begin();
    transition(output.image, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
    VkBufferImageCopy copy = {0, 0, 0, {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, {0, 0, 0}, {OW, OH, 1}};
    vkCmdCopyImageToBuffer(cmd, output.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback, 1, &copy);
    if (submit()) return 1;
    uint16_t *px = NULL;
    CHECK(vkMapMemory(device, readbackMemory, 0, VK_WHOLE_SIZE, 0, (void **)&px));
    int points[][2] = {{OW / 2, OH / 2}, {10, 10}, {OW - 10, OH - 10}};
    int bad = 0;
    for (int i = 0; i < 3; i++)
    {
        uint16_t *p = px + ((size_t)points[i][1] * OW + points[i][0]) * 4;
        float c[3] = {half_to_float(p[0]), half_to_float(p[1]), half_to_float(p[2])};
        printf("output(%d,%d) = %.3f %.3f %.3f\n", points[i][0], points[i][1], c[0], c[1], c[2]);
        bad |= fabsf(c[0] - 0.25f) > 0.02f || fabsf(c[1] - 0.5f) > 0.02f || fabsf(c[2] - 0.75f) > 0.02f;
    }
    vkDeviceWaitIdle(device);
    printf("Release %#x\n", ReleaseDlss(feature));
    printf("Shutdown %#x\n", Shutdown());
    printf(bad ? "RESULT: FAIL (output colour differs)\n" : "RESULT: PASS\n");
    return bad;
}
