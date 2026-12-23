using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Keen.VRage.Core.Render;

namespace SE2VK;

internal static class DevicePatch
{
    private const string DeviceWrapType = "Keen.VRage.Render12.Core.Device.DeviceWrap";

    public static void Apply(Harmony harmony)
    {
        Type type = AccessTools.TypeByName(DeviceWrapType);
        ConstructorInfo ctor = type?.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(c => c.GetParameters().Any(p => p.ParameterType == typeof(AdapterInfo)));
        if (ctor == null)
        {
            Plugin.Log($"{DeviceWrapType} ctor not found - game changed, Vulkan device not created");
            return;
        }
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(DevicePatch), nameof(Postfix)));
        Plugin.Log("patched DeviceWrap ctor");
    }

    private static void Postfix(object[] __args)
    {
        try
        {
            AdapterInfo usedAdapter = __args.OfType<AdapterInfo>().Single();
            VkContext.Current?.Dispose();
            var adapter = new VkAdapterPreference(usedAdapter.AdapterLuid, (uint)usedAdapter.VendorId,
                (uint)usedAdapter.DeviceId, usedAdapter.Description);
            VkContext.Current = VkContext.Create(adapter, Plugin.Log);
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("SE2VK_SMOKE") == "1")
            {
                VulkanShaderSmoke.Run(VkContext.Current);
                VulkanRasterSmoke.Run(VkContext.Current);
            }
        }
        catch (Exception e)
        {
            Plugin.Log($"Vulkan bring-up failed: {e}");
        }
    }
}
