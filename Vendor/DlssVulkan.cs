using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace SE2VK.Vendor;

/// <summary>
/// P/Invoke layer over native/SE2VKNgx (NGX DLSS Super Resolution on Vulkan images SE2VK owns). Render thread only.
/// While the renderer still runs on vkd3d-proton's device, DLSS goes through the game's own D3D12 path, which SE2PL's
/// libNvNgxWrapper.so runs on Vulkan NGX. NGX allows one instance per process, so call SE2VKNgx_Init only once that path is off.
/// </summary>
internal static unsafe class DlssVulkan
{
    // SE2VKNgx.dll on Windows, libSE2VKNgx.so on Linux, both next to SE2VK.dll.
    private const string Dll = "SE2VKNgx";

    // Same flag values as NVSDK_NGX_DLSS_Feature_Flags.
    public const int FlagIsHdr = 1 << 0;
    public const int FlagMotionVectorsLowRes = 1 << 1;
    public const int FlagMotionVectorsJittered = 1 << 2;
    public const int FlagDepthInverted = 1 << 3;
    public const int FlagAutoExposure = 1 << 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct Image
    {
        public VkImage Handle;
        public VkImageView View;
        public VkFormat Format;
        public uint Width;
        public uint Height;
        public uint ReadWrite;
        public VkImageLayout Layout;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EvalParams
    {
        public Image Color;
        public Image Output;
        public Image Depth;
        public Image MotionVectors;
        public Image Exposure;
        public float JitterOffsetX;
        public float JitterOffsetY;
        public float MotionVectorScaleX;
        public float MotionVectorScaleY;
        public uint RenderWidth;
        public uint RenderHeight;
        public float PreExposure;
        public float Sharpness;
        public float FrameTimeDeltaMs;
        public int Reset;
    }

    public static bool IsFailed(uint result) => (result & 0xFFF00000u) == 0xBAD00000u;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint SE2VKNgx_SizeOfDlssEval();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_GetInstanceExtensions([MarshalAs(UnmanagedType.LPStr)] string projectId,
        [MarshalAs(UnmanagedType.LPStr)] string engineVersion, [MarshalAs(UnmanagedType.LPUTF8Str)] string appDataPath,
        out uint count, out VkExtensionProperties* extensions);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_GetDeviceExtensions(VkInstance instance, VkPhysicalDevice physicalDevice,
        [MarshalAs(UnmanagedType.LPStr)] string projectId, [MarshalAs(UnmanagedType.LPStr)] string engineVersion,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string appDataPath, out uint count, out VkExtensionProperties* extensions);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_Init([MarshalAs(UnmanagedType.LPStr)] string projectId,
        [MarshalAs(UnmanagedType.LPStr)] string engineVersion, [MarshalAs(UnmanagedType.LPUTF8Str)] string appDataPath,
        VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_IsDlssAvailable(out int available, out int needsUpdatedDriver);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_GetOptimalSettings(uint displayWidth, uint displayHeight, int perfQuality,
        out uint optimalWidth, out uint optimalHeight, out uint maxWidth, out uint maxHeight,
        out uint minWidth, out uint minHeight, out float sharpness);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_CreateDlss(VkCommandBuffer commandBuffer, uint renderWidth, uint renderHeight,
        uint displayWidth, uint displayHeight, int perfQuality, int createFlags, out nint feature);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_EvaluateDlss(VkCommandBuffer commandBuffer, nint feature, EvalParams* eval);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_ReleaseDlss(nint feature);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SE2VKNgx_Shutdown();

    /// <summary>False when the shim is missing, cannot load (no NVIDIA driver files) or was built against other struct layouts.</summary>
    public static bool TryLoad()
    {
        try
        {
            return SE2VKNgx_SizeOfDlssEval() == (nuint)sizeof(EvalParams);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    public static List<string> ExtensionNames(uint count, VkExtensionProperties* extensions)
    {
        var names = new List<string>((int)count);
        for (uint i = 0; i < count; i++)
            names.Add(Marshal.PtrToStringUTF8((nint)extensions[i].extensionName));
        return names;
    }
}
