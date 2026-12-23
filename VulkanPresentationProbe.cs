using System;
using System.Linq;
using Keen.VRage.Render12.Core;
using Vortice.Vulkan;

namespace SE2VK;

internal static unsafe class VulkanPresentationProbe
{
    internal static void Run()
    {
        try
        {
            using var interop = new Vkd3dInterop(CoreSystems.DeviceWrap.D3DDevice);
            var required = SdlVulkanSurface.RequiredInstanceExtensions();
            var missing = required.Except(interop.GetInstanceExtensions()).ToArray();
            var device = interop.GetDeviceExtensions().ToHashSet();
            var direct = interop.GetQueue(CoreSystems.DeviceContext.DirectQueue.D3DQueue);
            var present = interop.GetQueue(CoreSystems.DeviceContext.PresentQueue.D3DQueue);
            Plugin.Log($"Game Vulkan presentation probe: SDL [{string.Join(", ", required)}], " +
                $"missing [{string.Join(", ", missing)}], swapchain={device.Contains("VK_KHR_swapchain")}, " +
                $"native present fences={device.Contains("VK_KHR_swapchain_maintenance1") || device.Contains("VK_EXT_swapchain_maintenance1")}, " +
                $"direct family={direct.Family}, present family={present.Family}, shared queue={direct.Queue == present.Queue}.");
            if (missing.Length == 0 && device.Contains("VK_KHR_swapchain"))
                ProbeSurface(interop, direct.Family, present.Family);
        }
        catch (Exception exception)
        {
            Plugin.Log($"Game Vulkan presentation probe failed: {exception}");
        }
    }

    private static void ProbeSurface(Vkd3dInterop interop, uint directFamily, uint presentFamily)
    {
        nint window = CoreSystems.SwapChain._windows.WindowHandle;
        var (instance, physical, _) = interop.GetHandles();
        var api = new VkInstanceApi(instance);
        VkSurfaceKHR surface = default;
        GameSdlThread.Invoke(() => surface = SdlVulkanSurface.Create(window, instance));
        try
        {
            VkBool32 canDirect, canPresent;
            VkSurfaceCapabilitiesKHR caps;
            Check(api.vkGetPhysicalDeviceSurfaceSupportKHR(physical, directFamily, surface, &canDirect), "query direct queue presentation");
            Check(api.vkGetPhysicalDeviceSurfaceSupportKHR(physical, presentFamily, surface, &canPresent), "query present queue presentation");
            Check(api.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &caps), "query game window surface capabilities");
            uint formatCount = 0;
            Check(api.vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &formatCount, null), "count game window surface formats");
            Plugin.Log($"Game window Vulkan surface verified on the game's instance: direct={canDirect}, present={canPresent}, " +
                $"{formatCount} formats, usages [{caps.supportedUsageFlags}].");
        }
        finally
        {
            GameSdlThread.Invoke(() => SdlVulkanSurface.Destroy(instance, surface));
        }
    }

    private static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }
}
