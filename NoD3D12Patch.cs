using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Render12.Core.Device;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace SE2VK;

/// <summary>On by default on Linux, off with SE2VK_NO_D3D12=0: Render12 gets a stand-in device wherever it would create a D3D12 one.</summary>
internal static class NoD3D12Patch
{
    private static VkStandIn _device;
    private static Timer _reports;
    private static string _lastReport;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Failures = new();

    /// <summary>Logs an error once and returns whether the pass may switch itself off. Without D3D12 nothing else draws
    /// it, so it tries again at the next draw.</summary>
    internal static bool GiveUp(string message, Exception error)
    {
        if (Failures.TryAdd(message + error.Message, true))
            Plugin.Log($"{message}: {error}");
        return !VkStandalone.Enabled;
    }

    internal static void Apply(Harmony harmony)
    {
        // A pass that stays on Render12 is not drawn here, so every opt-in switch is on unless the caller set it.
        foreach (string pair in new[] { "COMPUTE_PSOS=1", "RTGI=1", "VECTORS=1", "SCREEN_QUADS=all", "GEOMETRY=all", "FSR=1" })
        {
            string name = "SE2VK_NATIVE_" + pair.Split('=')[0];
            if (Environment.GetEnvironmentVariable(name) == null)
                Environment.SetEnvironmentVariable(name, pair.Split('=')[1]);
        }
        _device = VkStandalone.Device(Plugin.Log);
        harmony.Patch(AccessTools.Method(typeof(Adapters), nameof(Adapters.CreateSupportedDevice)),
            prefix: new HarmonyMethod(typeof(NoD3D12Patch), nameof(Probe)));
        harmony.Patch(AccessTools.Method(typeof(DeviceWrap), nameof(DeviceWrap.CreateDeviceInternal)),
            transpiler: new HarmonyMethod(typeof(NoD3D12Patch), nameof(ReplaceCreate)));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Report();
        // A crash or a kill skips ProcessExit, so the totals also go out while the game runs.
        _reports = new Timer(_ => Report(), null, 30000, 30000);
        Plugin.Log("Running without a D3D12 device.");
    }

    private static void Report()
    {
        string report = VkStandIn.Report();
        if (report != _lastReport)
            Plugin.Log(report);
        _lastReport = report;
    }

    private static bool Probe(IDXGIAdapter adapter, FeatureLevel featureLevel, ref ID3D12Device __result)
    {
        __result = Create(adapter, featureLevel);
        return false;
    }

    private static IEnumerable<CodeInstruction> ReplaceCreate(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        code.Single(i => i.operand is System.Reflection.MethodInfo { Name: "D3D12CreateDevice" }).operand =
            AccessTools.Method(typeof(NoD3D12Patch), nameof(Create));
        return code;
    }

    private static ID3D12Device Create(IDXGIAdapter adapter, FeatureLevel featureLevel)
    {
        var description = adapter.Description;
        var preference = new VkAdapterPreference(description.Luid, (uint)description.VendorId, (uint)description.DeviceId, description.Description);
        return new ID3D12Device(_device.Create(VkContext.CreateStandalone(preference, SdlVulkanSurface.RequiredInstanceExtensions(), Plugin.Log)));
    }
}
