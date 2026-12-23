using System;
using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace SE2VK;

/// <summary>Uses SDL's existing Vulkan window on the SDL event thread.</summary>
internal static unsafe class SdlVulkanSurface
{
    private const string Sdl = "libSDL3.so.0";

    internal static VkContext CreateContext(nint window, Action<string> log, VkAdapterPreference? adapter = null)
    {
        ArgumentOutOfRangeException.ThrowIfZero(window);
        return VkContext.CreateForSurface(RequiredInstanceExtensions(), instance => Create(window, instance), Destroy, log, adapter);
    }

    internal static string[] RequiredInstanceExtensions()
    {
        uint count;
        byte** required = SDL_Vulkan_GetInstanceExtensions(&count);
        if (required == null)
            throw Error("get SDL Vulkan instance extensions");

        var extensions = new string[count];
        for (int i = 0; i < extensions.Length; i++)
            extensions[i] = Marshal.PtrToStringUTF8((nint)required[i]);
        return extensions;
    }

    internal static VkSurfaceKHR Create(nint window, VkInstance instance)
    {
        VkSurfaceKHR surface;
        if (!SDL_Vulkan_CreateSurface(window, instance, null, &surface))
            throw Error("create SDL Vulkan surface");
        return surface;
    }

    internal static void Destroy(VkInstance instance, VkSurfaceKHR surface) => SDL_Vulkan_DestroySurface(instance, surface, null);

    internal static (int Width, int Height) GetDrawableSize(nint window)
    {
        int width, height;
        if (!SDL_GetWindowSizeInPixels(window, &width, &height))
            throw Error("get SDL drawable size");
        return (width, height);
    }

    internal static InvalidOperationException Error(string operation) =>
        new($"Could not {operation}: {Marshal.PtrToStringUTF8(SDL_GetError())}.");

    [DllImport(Sdl)]
    private static extern byte** SDL_Vulkan_GetInstanceExtensions(uint* count);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_Vulkan_CreateSurface(nint window, VkInstance instance, VkAllocationCallbacks* allocator, VkSurfaceKHR* surface);

    [DllImport(Sdl)]
    private static extern void SDL_Vulkan_DestroySurface(VkInstance instance, VkSurfaceKHR surface, VkAllocationCallbacks* allocator);

    [DllImport(Sdl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SDL_GetWindowSizeInPixels(nint window, int* width, int* height);

    [DllImport(Sdl)]
    private static extern nint SDL_GetError();
}
