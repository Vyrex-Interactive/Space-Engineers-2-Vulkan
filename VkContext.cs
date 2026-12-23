using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace SE2VK;

internal readonly record struct VkAdapterPreference(long Luid, uint VendorId, uint DeviceId, string Description);

/// <summary>Owns a Vulkan instance, device, and optional native presentation surface.</summary>
internal sealed unsafe class VkContext : IDisposable
{
    public static VkContext Current;

    // Swapchain and Win32 interop are needed by the D3D12 bridge; the rest are feature parity
    // with the D3D12 path (DXR, mesh shaders, NGX for DLSS) and are enabled when present.
    private static readonly string[] Win32DeviceExtensions =
    {
        "VK_KHR_swapchain",
        "VK_KHR_external_memory_win32",
        "VK_KHR_external_semaphore_win32",
    };

    private static readonly string[] OptionalDeviceExtensions =
    {
        "VK_KHR_acceleration_structure",
        "VK_KHR_ray_tracing_pipeline",
        "VK_KHR_ray_query",
        "VK_KHR_deferred_host_operations",
        "VK_EXT_mesh_shader",
        "VK_EXT_descriptor_buffer",
        "VK_EXT_memory_budget",
        "VK_EXT_swapchain_maintenance1",
        "VK_KHR_present_id",
        "VK_KHR_present_wait",
        "VK_EXT_hdr_metadata",
        "VK_KHR_present_mode_fifo_latest_ready",
        "VK_NVX_binary_import",
        "VK_NVX_image_view_handle",
        "VK_NV_device_diagnostic_checkpoints",
        "VK_NV_device_diagnostics_config",
        "VK_AMD_device_coherent_memory",
    };

    // Native passes bind per draw through push descriptors (core in Vulkan 1.4, an extension on 1.3).
    // Window devices enable only extensions whose features are queried below (or that have none).
    private static readonly string[] PresentDeviceExtensions =
    {
        "VK_KHR_present_id", "VK_KHR_present_wait", "VK_EXT_hdr_metadata", "VK_KHR_present_mode_fifo_latest_ready",
        "VK_EXT_present_mode_fifo_latest_ready",
    };

    private static readonly string[] CoreDeviceExtensions = { "VK_KHR_push_descriptor" };

    private static readonly string[] Win32InstanceExtensions =
    {
        "VK_KHR_surface",
        "VK_KHR_win32_surface",
        "VK_KHR_get_surface_capabilities2",
        "VK_EXT_swapchain_colorspace",
    };

    public VkInstance Instance;
    public VkInstanceApi InstanceApi;
    public VkPhysicalDevice PhysicalDevice;
    public VkDevice Device;
    public VkDeviceApi DeviceApi;
    public VkSurfaceKHR Surface { get; private set; }
    public uint GraphicsFamily, ComputeFamily, TransferFamily;
    public VkQueue GraphicsQueue, ComputeQueue, TransferQueue;
    /// <summary>Two when the GPU has them, for Render12's Present and Direct queues.</summary>
    public VkQueue[] GraphicsQueues;
    public uint PresentFamily { get; private set; }
    public VkQueue PresentQueue { get; private set; }
    public bool PresentFences { get; private set; }
    public HashSet<string> EnabledDeviceExtensions = new();
    private readonly Action<string> _log;
    private Action<VkInstance, VkSurfaceKHR> _destroySurface;
    private bool _khrSurfaceMaintenance;
    private bool _extSurfaceMaintenance;
    private bool _ownsInstanceAndDevice = true;
    private bool _standalone;
    /// <summary>The device is idle and about to go: destroy what is cached per device.</summary>
    internal event Action Disposing;
    internal string[] InstanceExtensions { get; private set; } = [];
    internal bool DescriptorBuffer { get; private set; }
    private readonly Lazy<VkMemoryAllocator> _memory;
    /// <summary>Allocator of a standalone device, shared by its resources and <see cref="VkGameDevice"/>.</summary>
    internal VkMemoryAllocator Memory => _memory.Value;
    internal uint[] Families => new[] { GraphicsFamily, ComputeFamily, TransferFamily }.Distinct().ToArray();
    internal bool DescriptorBufferPush { get; private set; }
    internal VkPhysicalDeviceRobustness2FeaturesKHR Robustness { get; private set; }

    private VkContext(Action<string> log)
    {
        _log = log ?? (_ => { });
        _memory = new(() => new VkMemoryAllocator(DeviceApi, Device, InstanceApi, PhysicalDevice, true));
    }

    public bool HasExtension(string name) => EnabledDeviceExtensions.Contains(name);

    internal uint FindMemoryType(uint allowed, VkMemoryPropertyFlags required)
        => FindMemoryType(InstanceApi, PhysicalDevice, allowed, required);

    internal static uint FindMemoryType(VkInstanceApi api, VkPhysicalDevice device, uint allowed, VkMemoryPropertyFlags required)
    {
        VkPhysicalDeviceMemoryProperties properties;
        api.vkGetPhysicalDeviceMemoryProperties(device, &properties);
        for (int i = 0; i < properties.memoryTypeCount; i++)
            if ((allowed & (1u << i)) != 0 && (properties.memoryTypes[i].propertyFlags & required) == required)
                return (uint)i;
        throw new InvalidOperationException($"No Vulkan memory type satisfies {required} with mask 0x{allowed:X8}.");
    }

    public static VkContext Create(VkAdapterPreference adapter, Action<string> log) =>
        Create(adapter, OperatingSystem.IsWindows() ? Win32InstanceExtensions : Array.Empty<string>(), null, null, log);

    /// <summary>Device without a window, on the preferred GPU (tests and offline tools).</summary>
    internal static VkContext CreateHeadless(Action<string> log) => Create(null, Array.Empty<string>(), null, null, log);

    /// <summary>
    /// The game's only device when there is no D3D12 one: every optional extension, and a presenter can add its
    /// surface later, so <paramref name="surfaceExtensions"/> names what the window system needs.
    /// </summary>
    internal static VkContext CreateStandalone(VkAdapterPreference? adapter, string[] surfaceExtensions, Action<string> log) =>
        Create(adapter, surfaceExtensions, null, null, log, standalone: true);

    internal static VkContext CreateForSurface(string[] surfaceExtensions, Func<VkInstance, VkSurfaceKHR> createSurface,
        Action<VkInstance, VkSurfaceKHR> destroySurface, Action<string> log, VkAdapterPreference? adapter = null) =>
        Create(adapter, surfaceExtensions, createSurface, destroySurface, log);

    internal static VkContext BorrowForSurface(VkInstance instance, VkPhysicalDevice physical, VkDevice device,
        VkQueue queue, uint family, string[] extensions, bool presentFences,
        Func<VkInstance, VkSurfaceKHR> createSurface, Action<VkInstance, VkSurfaceKHR> destroySurface, Action<string> log)
    {
        Check(vkInitialize(), "initialize Vulkan");
        var instanceApi = new VkInstanceApi(instance);
        var ctx = new VkContext(log)
        {
            Instance = instance, PhysicalDevice = physical, Device = device,
            InstanceApi = instanceApi, DeviceApi = new VkDeviceApi(instanceApi, device),
            GraphicsQueue = queue, PresentQueue = queue, GraphicsFamily = family, PresentFamily = family,
            _ownsInstanceAndDevice = false, _destroySurface = destroySurface,
            EnabledDeviceExtensions = extensions.ToHashSet(), PresentFences = presentFences,
        };
        try
        {
            ctx.Surface = createSurface(instance);
            if (!ctx.SupportsPresent(physical, family))
                throw new NotSupportedException("The game's graphics queue cannot present to the Vulkan game window.");
            return ctx;
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

    private static VkContext Create(VkAdapterPreference? adapter, string[] instanceExtensions,
        Func<VkInstance, VkSurfaceKHR> createSurface, Action<VkInstance, VkSurfaceKHR> destroySurface, Action<string> log,
        bool standalone = false)
    {
        VkResult r = vkInitialize();
        if (r != VkResult.Success) throw new InvalidOperationException($"vkInitialize: {r} (no Vulkan driver?)");

        var ctx = new VkContext(log) { _standalone = standalone };
        try
        {
            ctx.CreateInstance(instanceExtensions, createSurface != null || instanceExtensions.Length > 0 && standalone);
            if (createSurface != null)
            {
                ctx._destroySurface = destroySurface;
                ctx.Surface = createSurface(ctx.Instance);
            }
            ctx.PickPhysicalDevice(adapter);
            ctx.CreateDevice();
            return ctx;
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

    private void CreateInstance(string[] requiredExtensions, bool nativeWindow)
    {
        var layers = new List<string>();
        if (Environment.GetEnvironmentVariable("SE2VK_VALIDATION") == "1") layers.Add("VK_LAYER_KHRONOS_validation");

        var extensions = requiredExtensions.ToList();
        if (nativeWindow)
            AddSurfaceExtensions(extensions);
        InstanceExtensions = extensions.Distinct(StringComparer.Ordinal).ToArray();
        using var exts = new NativeStrings(InstanceExtensions);
        using var lyrs = new NativeStrings(layers);
        using var appName = new NativeStrings(new[] { "Space Engineers 2 (SE2VK)" });

        var app = new VkApplicationInfo
        {
            pApplicationName = appName.Ptr[0],
            pEngineName = appName.Ptr[0],
            apiVersion = VK_API_VERSION_1_3,
        };
        var info = new VkInstanceCreateInfo
        {
            pApplicationInfo = &app,
            enabledExtensionCount = (uint)exts.Count,
            ppEnabledExtensionNames = exts.Ptr,
            enabledLayerCount = (uint)lyrs.Count,
            ppEnabledLayerNames = lyrs.Ptr,
        };
        Check(vkCreateInstance(&info, out Instance), "vkCreateInstance");
        InstanceApi = new VkInstanceApi(Instance);
        _log($"Vulkan instance created, loader {vkEnumerateInstanceVersion()}, layers [{string.Join(", ", layers)}]");
    }

    private void AddSurfaceExtensions(List<string> extensions)
    {
        uint count = 0;
        Check(vkEnumerateInstanceExtensionProperties(null, &count, null), "enumerate instance extensions");
        var properties = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = properties)
            Check(vkEnumerateInstanceExtensionProperties(null, &count, p), "enumerate instance extensions");
        var available = properties.Select(e => Marshal.PtrToStringUTF8((nint)e.extensionName)).ToHashSet();
        if (available.Contains("VK_EXT_swapchain_colorspace"))
            extensions.Add("VK_EXT_swapchain_colorspace");
        if (!available.Contains("VK_KHR_get_surface_capabilities2"))
            return;
        _khrSurfaceMaintenance = available.Contains("VK_KHR_surface_maintenance1");
        _extSurfaceMaintenance = available.Contains("VK_EXT_surface_maintenance1");
        if (_khrSurfaceMaintenance || _extSurfaceMaintenance)
        {
            extensions.Add("VK_KHR_get_surface_capabilities2");
            if (_khrSurfaceMaintenance) extensions.Add("VK_KHR_surface_maintenance1");
            if (_extSurfaceMaintenance) extensions.Add("VK_EXT_surface_maintenance1");
        }
    }

    private void PickPhysicalDevice(VkAdapterPreference? adapter)
    {
        uint count = 0;
        Check(InstanceApi.vkEnumeratePhysicalDevices(Instance, &count, null), "vkEnumeratePhysicalDevices");
        var devices = new VkPhysicalDevice[count];
        fixed (VkPhysicalDevice* p = devices)
            Check(InstanceApi.vkEnumeratePhysicalDevices(Instance, &count, p), "vkEnumeratePhysicalDevices");

        var matches = new List<(VkPhysicalDevice Device, string Name)>();
        int bestRank = 0;
        foreach (VkPhysicalDevice pd in devices)
        {
            var id = new VkPhysicalDeviceIDProperties();
            var props = new VkPhysicalDeviceProperties2 { pNext = &id };
            InstanceApi.vkGetPhysicalDeviceProperties2(pd, &props);
            long luid = *(long*)id.deviceLUID;
            string name = Marshal.PtrToStringUTF8((nint)props.properties.deviceName);
            uint vendor = props.properties.vendorID;
            uint device = props.properties.deviceID;
            _log($"  vk device '{name}' api {new VkVersion(props.properties.apiVersion)} PCI {vendor:X4}:{device:X4} luid {luid:X16} valid={(bool)id.deviceLUIDValid}");
            if (props.properties.apiVersion < VK_API_VERSION_1_3 ||
                (Surface.Handle != 0 && !HasSurfaceQueues(pd)))
                continue;
            int rank = props.properties.deviceType switch { VkPhysicalDeviceType.DiscreteGpu => 3, VkPhysicalDeviceType.Cpu => 1, _ => 2 };
            if (rank > bestRank)
            {
                bestRank = rank;
                PhysicalDevice = pd;
            }
            if (adapter is not { } requested)
                continue;
            if (id.deviceLUIDValid && luid == requested.Luid)
            {
                PhysicalDevice = pd;
                _log($"selected '{name}' by adapter LUID {luid:X16}");
                return;
            }
            if (OperatingSystem.IsLinux() && props.properties.deviceType != VkPhysicalDeviceType.Cpu &&
                vendor == requested.VendorId && device == requested.DeviceId)
                matches.Add((pd, name));
        }

        if (PhysicalDevice.Handle == 0)
            throw new InvalidOperationException("No Vulkan 1.3 device has graphics and presentation queues for this window.");
        if (adapter is not { } preference)
            return;
        // The Windows bridge shares memory with the game's D3D12 device, so there it must be the same GPU.
        if (matches.Count == 0 && OperatingSystem.IsWindows())
            throw new InvalidOperationException($"No Vulkan GPU matches '{preference.Description}' (PCI {preference.VendorId:X4}:{preference.DeviceId:X4}, LUID {preference.Luid:X16}).");

        if (matches.Count == 0)
        {
            _log($"no Vulkan GPU matches '{preference.Description}' (PCI {preference.VendorId:X4}:{preference.DeviceId:X4}), using the best one found");
            return;
        }
        PhysicalDevice = matches[0].Device;
        _log($"selected '{matches[0].Name}' by PCI vendor and device IDs, first of {matches.Count}");
    }

    private bool HasSurfaceQueues(VkPhysicalDevice device)
    {
        var families = GetQueueFamilies(device);
        return FindFamily(families, VkQueueFlags.Graphics | VkQueueFlags.Compute, VkQueueFlags.None).HasValue &&
            FindPresentFamily(device, families).HasValue;
    }

    private uint? FindPresentFamily(VkPhysicalDevice device, VkQueueFamilyProperties[] families, uint? preferred = null)
    {
        if (preferred.HasValue && SupportsPresent(device, preferred.Value))
            return preferred;
        for (uint i = 0; i < families.Length; i++)
            if (families[i].queueCount != 0 && SupportsPresent(device, i))
                return i;
        return null;
    }

    private bool SupportsPresent(VkPhysicalDevice device, uint family)
    {
        VkBool32 support;
        Check(InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(device, family, Surface, &support), "query surface presentation support");
        return support;
    }

    private VkQueueFamilyProperties[] GetQueueFamilies(VkPhysicalDevice device)
    {
        uint count = 0;
        InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, p);
        return families;
    }

    private void CreateDevice()
    {
        // Device extensions: required ones must exist, optional ones are enabled when present.
        uint extCount = 0;
        Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &extCount, null), "vkEnumerateDeviceExtensionProperties");
        var extProps = new VkExtensionProperties[extCount];
        fixed (VkExtensionProperties* p = extProps)
            Check(InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, null, &extCount, p), "vkEnumerateDeviceExtensionProperties");
        var available = new HashSet<string>();
        foreach (VkExtensionProperties e in extProps)
            available.Add(Marshal.PtrToStringUTF8((nint)e.extensionName));

        bool nativeWindow = Surface.Handle != 0;
        string[] required = nativeWindow || _standalone ? new[] { "VK_KHR_swapchain" } :
            OperatingSystem.IsWindows() ? Win32DeviceExtensions : Array.Empty<string>();
        string[] optional = _standalone ? [.. OptionalDeviceExtensions, .. PresentDeviceExtensions, "VK_KHR_robustness2", "VK_EXT_robustness2",
            "VK_KHR_compute_shader_derivatives", "VK_KHR_maintenance8"] :
            !nativeWindow && OperatingSystem.IsWindows() ? OptionalDeviceExtensions :
            nativeWindow ? PresentDeviceExtensions : Array.Empty<string>();
        string[] missing = required.Where(e => !available.Contains(e)).ToArray();
        if (missing.Length > 0) throw new InvalidOperationException("missing required device extensions: " + string.Join(", ", missing));
        EnabledDeviceExtensions = required.Concat(optional.Concat(CoreDeviceExtensions).Where(available.Contains)).ToHashSet();
        foreach (string e in optional.Where(e => !available.Contains(e)))
            _log($"  optional extension unavailable: {e}");
        // Older Mesa has only the EXT name of fifo_latest_ready; the KHR one shares its feature struct.
        if (EnabledDeviceExtensions.Contains("VK_KHR_present_mode_fifo_latest_ready"))
            EnabledDeviceExtensions.Remove("VK_EXT_present_mode_fifo_latest_ready");
        string latestReadyName = EnabledDeviceExtensions.Contains("VK_EXT_present_mode_fifo_latest_ready")
            ? "VK_EXT_present_mode_fifo_latest_ready" : "VK_KHR_present_mode_fifo_latest_ready";

        // Queue families mirror the D3D12 Direct/Compute/Copy queues; dedicated families when the GPU has them.
        var fams = GetQueueFamilies(PhysicalDevice);
        GraphicsFamily = FindFamily(fams, VkQueueFlags.Graphics | VkQueueFlags.Compute, VkQueueFlags.None)
            ?? throw new InvalidOperationException("no graphics+compute queue family");
        ComputeFamily = FindFamily(fams, VkQueueFlags.Compute, VkQueueFlags.Graphics) ?? GraphicsFamily;
        TransferFamily = FindFamily(fams, VkQueueFlags.Transfer, VkQueueFlags.Graphics | VkQueueFlags.Compute) ?? ComputeFamily;
        PresentFamily = nativeWindow ? FindPresentFamily(PhysicalDevice, fams, GraphicsFamily)
            ?? throw new InvalidOperationException("No queue supports the selected Vulkan surface.") : GraphicsFamily;

        GraphicsQueues = new VkQueue[Math.Min(2, fams[GraphicsFamily].queueCount)];
        uint[] families = new[] { GraphicsFamily, ComputeFamily, TransferFamily, PresentFamily }.Distinct().ToArray();
        var priorities = stackalloc float[2] { 1f, 1f };
        var queueInfos = stackalloc VkDeviceQueueCreateInfo[families.Length];
        for (int i = 0; i < families.Length; i++)
            queueInfos[i] = new VkDeviceQueueCreateInfo { queueFamilyIndex = families[i], queueCount = families[i] == GraphicsFamily ? (uint)GraphicsQueues.Length : 1, pQueuePriorities = priorities };

        // Enable every core 1.1-1.3 feature the GPU supports: the port relies on bindless descriptors,
        // buffer device address, timeline semaphores, dynamic rendering and sync2.
        string maintenance = _khrSurfaceMaintenance &&
            available.Contains("VK_KHR_swapchain_maintenance1") ? "VK_KHR_swapchain_maintenance1" :
            _extSurfaceMaintenance && available.Contains("VK_EXT_swapchain_maintenance1")
                ? "VK_EXT_swapchain_maintenance1" : null;
        // Presentation extensions are only usable with their feature bits enabled.
        var latestReady = new VkPhysicalDevicePresentModeFifoLatestReadyFeaturesKHR();
        var presentWait = new VkPhysicalDevicePresentWaitFeaturesKHR();
        var presentId = new VkPhysicalDevicePresentIdFeaturesKHR();
        var descriptorBuffer = new VkPhysicalDeviceDescriptorBufferFeaturesEXT();
        var robustness = new VkPhysicalDeviceRobustness2FeaturesKHR();
        var structures = new VkPhysicalDeviceAccelerationStructureFeaturesKHR();
        var rayPipelines = new VkPhysicalDeviceRayTracingPipelineFeaturesKHR();
        var rayQueries = new VkPhysicalDeviceRayQueryFeaturesKHR();
        var derivatives = new VkPhysicalDeviceComputeShaderDerivativesFeaturesKHR();
        var maintenance8 = new VkPhysicalDeviceMaintenance8FeaturesKHR();
        void* renderChain = null;
        if (_standalone)
        {
            string robustnessName = EnabledDeviceExtensions.Contains("VK_KHR_robustness2") ? "VK_KHR_robustness2" : "VK_EXT_robustness2";
            renderChain = Link(Link(Link(Link(Link(null, "VK_EXT_descriptor_buffer", &descriptorBuffer), robustnessName, &robustness),
                "VK_KHR_acceleration_structure", &structures), "VK_KHR_ray_tracing_pipeline", &rayPipelines), "VK_KHR_ray_query", &rayQueries);
            renderChain = Link(renderChain, "VK_KHR_compute_shader_derivatives", &derivatives);
            // Render12 copies depth into R32 textures; plain Vulkan forbids copies between depth and color.
            renderChain = Link(renderChain, "VK_KHR_maintenance8", &maintenance8);
        }
        void* presentChain = Link(Link(Link(renderChain, latestReadyName, &latestReady), "VK_KHR_present_wait", &presentWait),
            "VK_KHR_present_id", &presentId);
        var maintenanceFeatures = new VkPhysicalDeviceSwapchainMaintenance1FeaturesKHR { pNext = presentChain };
        var f13 = new VkPhysicalDeviceVulkan13Features { pNext = maintenance != null ? &maintenanceFeatures : presentChain };
        var f12 = new VkPhysicalDeviceVulkan12Features { pNext = &f13 };
        var f11 = new VkPhysicalDeviceVulkan11Features { pNext = &f12 };
        var features = new VkPhysicalDeviceFeatures2 { pNext = &f11 };
        InstanceApi.vkGetPhysicalDeviceFeatures2(PhysicalDevice, &features);

        if (!f12.bufferDeviceAddress || !f12.descriptorIndexing || !f12.timelineSemaphore || !f13.dynamicRendering || !f13.synchronization2)
            throw new InvalidOperationException("GPU lacks Vulkan 1.3 features SE2VK needs (BDA, descriptor indexing, timeline, dynamic rendering, sync2)");
        // Capture and replay is for tools; it can cost memory and speed.
        descriptorBuffer.descriptorBufferCaptureReplay = structures.accelerationStructureCaptureReplay = false;
        rayPipelines.rayTracingPipelineShaderGroupHandleCaptureReplay = rayPipelines.rayTracingPipelineShaderGroupHandleCaptureReplayMixed = false;
        DescriptorBuffer = descriptorBuffer.descriptorBuffer;
        DescriptorBufferPush = descriptorBuffer.descriptorBufferPushDescriptors;
        Robustness = robustness;
        PresentFences = maintenance != null && maintenanceFeatures.swapchainMaintenance1;
        if (PresentFences)
            EnabledDeviceExtensions.Add(maintenance);
        // present_wait requires present_id; drop both unless the GPU has both features.
        if (!presentId.presentId || !presentWait.presentWait)
        {
            EnabledDeviceExtensions.Remove("VK_KHR_present_id");
            EnabledDeviceExtensions.Remove("VK_KHR_present_wait");
            presentId.presentId = presentWait.presentWait = false;
        }
        if (!latestReady.presentModeFifoLatestReady)
            EnabledDeviceExtensions.Remove(latestReadyName);
        // Relink so the create chain holds feature structs only for extensions that stay enabled.
        presentChain = Link(Link(Link(renderChain, latestReadyName, &latestReady), "VK_KHR_present_wait", &presentWait),
            "VK_KHR_present_id", &presentId);
        maintenanceFeatures.pNext = presentChain;
        f13.pNext = PresentFences ? &maintenanceFeatures : presentChain;

        using var exts = new NativeStrings(EnabledDeviceExtensions);
        var info = new VkDeviceCreateInfo
        {
            pNext = &features,
            queueCreateInfoCount = (uint)families.Length,
            pQueueCreateInfos = queueInfos,
            enabledExtensionCount = (uint)exts.Count,
            ppEnabledExtensionNames = exts.Ptr,
        };
        Check(InstanceApi.vkCreateDevice(PhysicalDevice, &info, out Device), "vkCreateDevice");
        DeviceApi = new VkDeviceApi(InstanceApi, Device);
        for (uint i = 0; i < GraphicsQueues.Length; i++)
            DeviceApi.vkGetDeviceQueue(Device, GraphicsFamily, i, out GraphicsQueues[i]);
        GraphicsQueue = GraphicsQueues[0];
        DeviceApi.vkGetDeviceQueue(Device, ComputeFamily, 0, out ComputeQueue);
        DeviceApi.vkGetDeviceQueue(Device, TransferFamily, 0, out TransferQueue);
        DeviceApi.vkGetDeviceQueue(Device, PresentFamily, 0, out VkQueue presentQueue);
        PresentQueue = presentQueue;
        _log($"Vulkan device created: queues gfx={GraphicsFamily} compute={ComputeFamily} transfer={TransferFamily} present={PresentFamily}, extensions [{string.Join(", ", EnabledDeviceExtensions)}]");
    }

    private static uint? FindFamily(VkQueueFamilyProperties[] fams, VkQueueFlags want, VkQueueFlags avoid)
    {
        for (uint i = 0; i < fams.Length; i++)
            if ((fams[i].queueFlags & want) == want && (fams[i].queueFlags & avoid) == 0 && fams[i].queueCount > 0)
                return i;
        return null;
    }

    private static void Check(VkResult r, string what)
    {
        if (r != VkResult.Success) throw new InvalidOperationException($"{what} failed: {r}");
    }

    private void* Link<T>(void* chain, string extension, T* feature) where T : unmanaged
    {
        if (!EnabledDeviceExtensions.Contains(extension))
            return chain;
        ((VkBaseOutStructure*)feature)->pNext = (VkBaseOutStructure*)chain;
        return feature;
    }

    public void Dispose()
    {
        if (Device.Handle != 0)
        {
            if (_ownsInstanceAndDevice)
            {
                DeviceApi.vkDeviceWaitIdle(Device);
                Disposing?.Invoke();
                if (_memory.IsValueCreated)
                    _memory.Value.Dispose();
                DeviceApi.vkDestroyDevice(Device);
            }
            Device = default;
        }
        if (Instance.Handle != 0)
        {
            if (Surface.Handle != 0)
            {
                _destroySurface(Instance, Surface);
                Surface = default;
            }
            if (_ownsInstanceAndDevice)
                InstanceApi.vkDestroyInstance(Instance);
            Instance = default;
        }
        if (Current == this) Current = null;
    }

    /// <summary>UTF-8 string array in unmanaged memory for Vulkan create-info structs.</summary>
    private sealed class NativeStrings : IDisposable
    {
        public readonly byte** Ptr;
        public readonly int Count;

        public NativeStrings(IEnumerable<string> strings)
        {
            string[] arr = strings.ToArray();
            Count = arr.Length;
            Ptr = (byte**)NativeMemory.Alloc((nuint)Math.Max(1, Count), (nuint)sizeof(byte*));
            for (int i = 0; i < Count; i++) Ptr[i] = (byte*)Marshal.StringToCoTaskMemUTF8(arr[i]);
        }

        public void Dispose()
        {
            for (int i = 0; i < Count; i++) Marshal.FreeCoTaskMem((nint)Ptr[i]);
            NativeMemory.Free(Ptr);
        }
    }
}
