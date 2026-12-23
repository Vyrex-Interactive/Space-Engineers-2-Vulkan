using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D12;
using Vortice.Vulkan;

namespace SE2VK;

// Queues, allocators and fences. Work goes to Vulkan before the call returns, unless a wait comes before its signal, so a
// present on the same queue needs no extra semaphore.
internal static unsafe partial class VkStandalone
{
    private const int OutOfMemory = unchecked((int)0x8007000E), DeviceIsRemoved = unchecked((int)0x887A0005);

    private static VkStandIn _queues, _allocators, _fences;
    private static volatile bool _deviceLost;

    static partial void QueueSlots(VkStandIn device)
    {
        _queues = new VkStandIn("ID3D12CommandQueue", Log);
        _queues["ExecuteCommandLists"] = (nint)(delegate* unmanaged<nint, uint, nint*, void>)&ExecuteCommandLists;
        _queues["Signal"] = (nint)(delegate* unmanaged<nint, nint, ulong, int>)&QueueSignal;
        _queues["Wait"] = (nint)(delegate* unmanaged<nint, nint, ulong, int>)&QueueWait;
        _queues["GetTimestampFrequency"] = (nint)(delegate* unmanaged<nint, ulong*, int>)&GetTimestampFrequency;

        _allocators = new VkStandIn("ID3D12CommandAllocator", Log);
        _allocators["Reset"] = (nint)(delegate* unmanaged<nint, int>)&ResetAllocator;

        _fences = new VkStandIn("ID3D12Fence", Log);
        _fences["GetCompletedValue"] = (nint)(delegate* unmanaged<nint, ulong>)&GetCompletedValue;
        _fences["SetEventOnCompletion"] = (nint)(delegate* unmanaged<nint, ulong, nint, int>)&SetEventOnCompletion;
        _fences["Signal"] = (nint)(delegate* unmanaged<nint, ulong, int>)&FenceSignal;

        device["CreateCommandQueue"] = (nint)(delegate* unmanaged<nint, int*, Guid*, nint*, int>)&CreateCommandQueue;
        device["CreateCommandAllocator"] = (nint)(delegate* unmanaged<nint, int, Guid*, nint*, int>)&CreateCommandAllocator;
        device["CreateFence"] = (nint)(delegate* unmanaged<nint, ulong, int, Guid*, nint*, int>)&CreateFence;
        device["GetDeviceRemovedReason"] = (nint)(delegate* unmanaged<nint, int>)&GetDeviceRemovedReason;
        QueryHeapSlots(device);
    }

    internal static int Result(VkResult status, string what)
    {
        if (status == VkResult.Success)
            return 0;
        if (status == VkResult.ErrorDeviceLost)
            _deviceLost = true;
        Log($"{what} failed: {status}.");
        return status switch
        {
            VkResult.ErrorDeviceLost => DeviceIsRemoved,
            VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory => OutOfMemory,
            _ => Failed,
        };
    }

    /// <summary>Exceptions must not cross into Render12's COM call.</summary>
    private static int Create(VkStandIn table, nint* result, string what, Func<object> create)
    {
        *result = 0;
        try
        {
            *result = table.Create(create());
            return 0;
        }
        catch (Exception exception)
        {
            return Fail(what, exception);
        }
    }

    [UnmanagedCallersOnly]
    private static int CreateCommandQueue(nint self, int* description, Guid* iid, nint* result)
    {
        var type = (CommandListType)(*description);
        return Create(_queues, result, "CreateCommandQueue", () => VkQueueState.Open(VkStandIn.State<VkContext>(self), type));
    }

    [UnmanagedCallersOnly]
    private static int CreateCommandAllocator(nint self, int type, Guid* iid, nint* result) =>
        Create(_allocators, result, "CreateCommandAllocator", () =>
            new VkAllocatorState(VkStandIn.State<VkContext>(self), (CommandListType)type));

    [UnmanagedCallersOnly]
    private static int CreateFence(nint self, ulong value, int flags, Guid* iid, nint* result) =>
        Create(_fences, result, "CreateFence", () => new VkFenceState(VkStandIn.State<VkContext>(self), value));

    [UnmanagedCallersOnly]
    private static int GetDeviceRemovedReason(nint self) => _deviceLost ? DeviceIsRemoved : 0;

    [UnmanagedCallersOnly]
    private static void ExecuteCommandLists(nint self, uint count, nint* lists)
    {
        try
        {
            var commands = new VkCommandBuffer[count];
            for (uint i = 0; i < count; i++)
                commands[i] = VkStandIn.State<VkListState>(lists[i]).Commands;
            Result(VkStandIn.State<VkQueueState>(self).Execute(commands), "ExecuteCommandLists");
        }
        catch (Exception exception)
        {
            Log($"ExecuteCommandLists failed: {exception}");
        }
    }

    [UnmanagedCallersOnly]
    private static int QueueSignal(nint self, nint fence, ulong value)
    {
        var state = VkStandIn.State<VkFenceState>(fence);
        // shortcut: a timeline cannot repeat or go back, recreate the semaphore if Render12 ever rewinds a fence.
        return state.Promise(value)
            ? Result(VkStandIn.State<VkQueueState>(self).Signal(state, value), "Queue signal") : InvalidArgument;
    }

    [UnmanagedCallersOnly]
    private static int QueueWait(nint self, nint fence, ulong value) =>
        Result(VkStandIn.State<VkQueueState>(self).Wait(VkStandIn.State<VkFenceState>(fence), value), "Queue wait");

    [UnmanagedCallersOnly]
    private static int GetTimestampFrequency(nint self, ulong* frequency)
    {
        *frequency = VkStandIn.State<VkQueueState>(self).TimestampFrequency;
        return *frequency != 0 ? 0 : Failed;
    }

    [UnmanagedCallersOnly]
    private static int ResetAllocator(nint self) =>
        Result(VkStandIn.State<VkAllocatorState>(self).Reset(), "Reset command allocator");

    [UnmanagedCallersOnly]
    private static ulong GetCompletedValue(nint self)
    {
        var fence = VkStandIn.State<VkFenceState>(self);
        ulong value;
        // D3D12 reports every value as reached after the device is removed.
        return Result(fence.Api.vkGetSemaphoreCounterValue(fence.Device, fence.Semaphore, &value), "Read fence") == 0
            ? value : ulong.MaxValue;
    }

    [UnmanagedCallersOnly]
    private static int SetEventOnCompletion(nint self, ulong value, nint handle)
    {
        var fence = VkStandIn.State<VkFenceState>(self);
        var semaphore = fence.Semaphore;
        var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
        // shortcut: blocks here because Render12 waits on the event next, use a waiter thread if a caller does work between.
        // After a timeout the event stays unset, so Render12's own timeout reports the hang.
        var status = fence.Api.vkWaitSemaphores(fence.Device, &wait, handle == 0 ? ulong.MaxValue : 20_000_000_000);
        if (status == VkResult.Timeout)
            return 0;
        int result = Result(status, "Wait for fence");
        if (result != 0 || handle == 0)
            return result;
        try
        {
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
            signal.SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
            signal.Set();
            return 0;
        }
        catch (Exception exception)
        {
            return Fail("fence event", exception);
        }
    }

    [UnmanagedCallersOnly]
    private static int FenceSignal(nint self, ulong value)
    {
        var fence = VkStandIn.State<VkFenceState>(self);
        return fence.Promise(value) ? Result(VkQueueState.SignalFromHost(fence, value), "Signal fence") : InvalidArgument;
    }
}

/// <summary>
/// One D3D12 queue. Several can share a Vulkan queue, because AMD and Intel GPUs have one graphics queue. A wait whose signal
/// is not submitted yet therefore holds this queue's work back on the CPU: on a shared queue it would block that signal.
/// </summary>
internal sealed unsafe partial class VkQueueState : IDisposable
{
    /// <summary>SE2VK_ONE_QUEUE=1 puts all D3D12 queues on one Vulkan queue, to test what such a GPU does.</summary>
    private static readonly bool OneQueue = Environment.GetEnvironmentVariable("SE2VK_ONE_QUEUE") == "1";

    // Every submission takes this lock first and a queue's Gate second.
    private static readonly object Submission = new();
    private static readonly List<VkQueueState> Queues = [];
    // shortcut: one device has open queues at a time, key it by VkContext if that changes.
    private static VkInitialWork _initial;
    private static int _graphicsOpened;

    private readonly Queue<(VkFenceState Fence, ulong Value, Func<VkResult> Submit)> _held = [];
    private VkQueueShare _share;

    /// <summary>Lock it around every submit or present on Queue.</summary>
    internal object Gate => _share;

    internal ulong TimestampFrequency => _share.TimestampFrequency;

    internal static VkQueueState Open(VkContext context, CommandListType type)
    {
        uint family = FamilyOf(context, type);
        int graphics = OneQueue ? 1 : Math.Min(2, context.GraphicsQueues.Length);
        lock (Submission)
        {
            VkQueue queue = family == context.GraphicsFamily ? context.GraphicsQueues[_graphicsOpened++ % graphics]
                : family == context.ComputeFamily ? context.ComputeQueue : context.TransferQueue;
            var share = VkQueueShare.Open(context, queue, family);
            try
            {
                // A third graphics queue, if there is one, so that uploads do not wait behind a frame's draws for a new
                // texture's layout.
                _initial ??= new VkInitialWork(context, VkQueueShare.Open(context,
                    OneQueue ? queue : context.GraphicsQueues[^1], context.GraphicsFamily));
            }
            catch
            {
                share.Release();
                throw;
            }
            var state = new VkQueueState { Queue = queue, Family = family, _share = share };
            Queues.Add(state);
            return state;
        }
    }

    internal static uint FamilyOf(VkContext context, CommandListType type) => type switch
    {
        CommandListType.Direct => context.GraphicsFamily,
        CommandListType.Compute => OneQueue ? context.GraphicsFamily : context.ComputeFamily,
        CommandListType.Copy => OneQueue ? context.GraphicsFamily : context.TransferFamily,
        _ => throw new NotSupportedException($"No Vulkan queue family for {type} lists."),
    };

    internal VkResult Execute(VkCommandBuffer[] commands)
    {
        lock (Submission)
            return Run(() => _share.Execute(commands, _initial));
    }

    internal VkResult Signal(VkFenceState fence, ulong value)
    {
        lock (Submission)
        {
            var status = Run(() =>
            {
                var signalled = _share.Signal(fence, value);
                if (signalled == VkResult.Success)
                    fence.Submitted = value;
                return signalled;
            });
            return status == VkResult.Success ? Release() : status;
        }
    }

    internal VkResult Wait(VkFenceState fence, ulong value)
    {
        lock (Submission)
        {
            if (_held.Count == 0 && fence.Submitted >= value)
                return _share.Wait(fence, value);
            _held.Enqueue((fence, value, () => _share.Wait(fence, value)));
            return VkResult.Success;
        }
    }

    internal static VkResult SignalFromHost(VkFenceState fence, ulong value)
    {
        lock (Submission)
        {
            var signal = new VkSemaphoreSignalInfo { semaphore = fence.Semaphore, value = value };
            var status = fence.Api.vkSignalSemaphore(fence.Device, &signal);
            if (status != VkResult.Success)
                return status;
            fence.Submitted = value;
            return Release();
        }
    }

    /// <summary>What each queue holds back and how far each fence got, for a stalled game.</summary>
    internal static string Describe()
    {
        if (!Monitor.TryEnter(Submission, 1000))
            return "Queues: a submission has kept the lock for over 1 s.";
        try
        {
            var text = new System.Text.StringBuilder("Queues:");
            foreach (var queue in Queues)
            {
                text.Append($" [family {queue.Family}, {queue._held.Count} held");
                if (queue._held.TryPeek(out var next) && next.Fence != null)
                    text.Append($", waits for {next.Value} of fence {next.Fence.Semaphore.Handle:x}");
                text.Append(']');
            }
            text.Append(" Fences completed/submitted/promised:");
            foreach (var fence in VkFenceState.Open)
            {
                ulong completed;
                fence.Api.vkGetSemaphoreCounterValue(fence.Device, fence.Semaphore, &completed);
                text.Append($" {fence.Semaphore.Handle:x} {completed}/{fence.Submitted}/{fence.Promised}");
            }
            return text.ToString();
        }
        finally
        {
            Monitor.Exit(Submission);
        }
    }

    internal static void Track(VkFenceState fence, bool open)
    {
        lock (Submission)
        {
            if (open)
                VkFenceState.Open.Add(fence);
            else
            {
                VkFenceState.Open.Remove(fence);
                // D3D12 keeps a released fence alive until the queues are done with it, and Render12 relies on that at exit.
                VkQueueShare.WaitIdle();
            }
        }
    }

    private VkResult Run(Func<VkResult> submit)
    {
        if (_held.Count == 0)
            return submit();
        _held.Enqueue((null, 0, submit));
        return VkResult.Success;
    }

    /// <summary>Submits held work until every queue is empty or waits for a signal nobody has submitted.</summary>
    private static VkResult Release()
    {
        bool moved;
        do
        {
            moved = false;
            foreach (var queue in Queues)
            {
                while (queue._held.TryPeek(out var next) && (next.Fence == null || next.Fence.Submitted >= next.Value))
                {
                    queue._held.Dequeue();
                    var status = next.Submit();
                    if (status != VkResult.Success)
                        return status;
                    moved = true;
                }
            }
        } while (moved);
        return VkResult.Success;
    }

    public void Dispose()
    {
        lock (Submission)
        {
            Queues.Remove(this);
            _share.Release();
            if (Queues.Count != 0)
                return;
            _initial.Dispose();
            _initial = null;
            _graphicsOpened = 0;
        }
    }
}

/// <summary>One Vulkan queue and what all D3D12 queues on it have in common.</summary>
internal sealed unsafe class VkQueueShare
{
    private static readonly Dictionary<nint, VkQueueShare> Shares = [];

    private readonly VkContext _context;
    private readonly VkQueue _queue;
    private VkCommandPool _pool;
    private VkCommandBuffer _barrier;
    private int _users;
    private ulong _initialSeen;

    internal readonly uint Family;
    internal ulong TimestampFrequency { get; private set; }

    private VkQueueShare(VkContext context, VkQueue queue, uint family)
    {
        _context = context;
        _queue = queue;
        Family = family;
    }

    internal static VkQueueShare Open(VkContext context, VkQueue queue, uint family)
    {
        if (!Shares.TryGetValue(queue.Handle, out var share))
        {
            share = new VkQueueShare(context, queue, family);
            share.Initialize();
            Shares.Add(queue.Handle, share);
        }
        share._users++;
        return share;
    }

    private void Initialize()
    {
        var api = _context.DeviceApi;
        uint count = 0;
        _context.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(_context.PhysicalDevice, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
            _context.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(_context.PhysicalDevice, &count, p);
        VkPhysicalDeviceProperties properties;
        _context.InstanceApi.vkGetPhysicalDeviceProperties(_context.PhysicalDevice, &properties);
        if (families[Family].timestampValidBits != 0)
            TimestampFrequency = (ulong)Math.Round(1e9 / properties.limits.timestampPeriod);

        var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = Family };
        VkContextChecks.Check(api.vkCreateCommandPool(_context.Device, &poolInfo, null, out _pool), "create barrier pool");
        var allocate = new VkCommandBufferAllocateInfo
        {
            commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1,
        };
        VkCommandBuffer barrier;
        VkContextChecks.Check(api.vkAllocateCommandBuffers(_context.Device, &allocate, &barrier), "allocate barrier commands");
        _barrier = barrier;
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.SimultaneousUse };
        VkContextChecks.Check(api.vkBeginCommandBuffer(_barrier, &begin), "begin barrier commands");
        // D3D12 finishes and flushes one ExecuteCommandLists before the next, and Render12 reads readback heaps after a fence.
        new VkBarrierBatch(api).Memory(
            new VkState(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite, VkImageLayout.Undefined),
            new VkState(VkPipelineStageFlags2.AllCommands | VkPipelineStageFlags2.Host,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite | VkAccessFlags2.HostRead, VkImageLayout.Undefined))
            .Flush(_barrier);
        VkContextChecks.Check(api.vkEndCommandBuffer(_barrier), "end barrier commands");
    }

    internal VkResult Execute(VkCommandBuffer[] lists, VkInitialWork initial)
    {
        ulong value = initial.Submit();
        var wait = new VkSemaphoreSubmitInfo
        {
            semaphore = initial.Semaphore, value = value, stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var commands = stackalloc VkCommandBufferSubmitInfo[lists.Length + 1];
        for (int i = 0; i < lists.Length; i++)
            commands[i] = new VkCommandBufferSubmitInfo { commandBuffer = lists[i] };
        commands[lists.Length] = new VkCommandBufferSubmitInfo { commandBuffer = _barrier };
        // One wait covers all later submissions on this queue.
        var submit = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = value > _initialSeen ? 1u : 0, pWaitSemaphoreInfos = &wait,
            commandBufferInfoCount = (uint)lists.Length + 1, pCommandBufferInfos = commands,
        };
        _initialSeen = value;
        return Submit(&submit);
    }

    internal VkResult Signal(VkFenceState fence, ulong value)
    {
        var signal = new VkSemaphoreSubmitInfo
        {
            semaphore = fence.Semaphore, value = value, stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var submit = new VkSubmitInfo2 { signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal };
        return Submit(&submit);
    }

    internal VkResult Wait(VkFenceState fence, ulong value)
    {
        var wait = new VkSemaphoreSubmitInfo
        {
            semaphore = fence.Semaphore, value = value, stageMask = VkPipelineStageFlags2.AllCommands,
        };
        // The wait covers every later submission on this queue, so it needs no command buffer.
        var submit = new VkSubmitInfo2 { waitSemaphoreInfoCount = 1, pWaitSemaphoreInfos = &wait };
        return Submit(&submit);
    }

    internal VkResult Submit(VkSubmitInfo2* submit)
    {
        lock (this)
            return _context.DeviceApi.vkQueueSubmit2(_queue, 1, submit, VkFence.Null);
    }

    internal static void WaitIdle()
    {
        foreach (var share in Shares.Values)
            lock (share)
                share._context.DeviceApi.vkQueueWaitIdle(share._queue);
    }

    internal void Release()
    {
        if (--_users != 0)
            return;
        Shares.Remove(_queue.Handle);
        lock (this)
            _context.DeviceApi.vkQueueWaitIdle(_queue);
        _context.DeviceApi.vkDestroyCommandPool(_context.Device, _pool, null);
    }
}

/// <summary>
/// Submits what D3D12 promises about new resources before the first work that can use them. Callers hold one lock over all
/// queues: whoever finds the list empty must already see the value of the submit that emptied it.
/// </summary>
internal sealed unsafe class VkInitialWork : IDisposable
{
    private readonly VkContext _context;
    private readonly VkQueueShare _queue;
    private readonly VkFenceState _done;
    private readonly VkCommandPool _pool;
    private readonly Queue<(VkCommandBuffer Commands, ulong Value)> _submitted = [];
    private VkCommandBuffer _recording;
    private ulong _value;

    internal VkSemaphore Semaphore => _done.Semaphore;

    internal VkInitialWork(VkContext context, VkQueueShare queue)
    {
        _context = context;
        _queue = queue;
        _done = new VkFenceState(context, 0);
        var info = new VkCommandPoolCreateInfo
        {
            flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = queue.Family,
        };
        VkContextChecks.Check(context.DeviceApi.vkCreateCommandPool(context.Device, &info, null, out _pool), "create initial work pool");
    }

    /// <returns>The timeline value that work submitted from now on must wait for.</returns>
    internal ulong Submit()
    {
        if (_recording.Handle == 0)
            _recording = Begin();
        if (!VkStandalone.RecordInitialWork(_context, _recording))
            return _value;
        VkContextChecks.Check(_context.DeviceApi.vkEndCommandBuffer(_recording), "end initial work");
        var commands = new VkCommandBufferSubmitInfo { commandBuffer = _recording };
        var signal = new VkSemaphoreSubmitInfo
        {
            semaphore = Semaphore, value = _value + 1, stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var submit = new VkSubmitInfo2
        {
            commandBufferInfoCount = 1, pCommandBufferInfos = &commands,
            signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal,
        };
        // A failed submit never signals, so nothing may wait for its value.
        if (VkStandalone.Result(_queue.Submit(&submit), "Initial resource work") != 0)
            return _value;
        _submitted.Enqueue((_recording, ++_value));
        _recording = default;
        return _value;
    }

    private VkCommandBuffer Begin()
    {
        var api = _context.DeviceApi;
        VkCommandBuffer commands;
        ulong reached;
        if (_submitted.TryPeek(out var oldest) &&
            api.vkGetSemaphoreCounterValue(_context.Device, Semaphore, &reached) == VkResult.Success && reached >= oldest.Value)
        {
            commands = _submitted.Dequeue().Commands;
        }
        else
        {
            var allocate = new VkCommandBufferAllocateInfo
            {
                commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1,
            };
            VkContextChecks.Check(api.vkAllocateCommandBuffers(_context.Device, &allocate, &commands), "allocate initial work");
        }
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        VkContextChecks.Check(api.vkBeginCommandBuffer(commands, &begin), "begin initial work");
        return commands;
    }

    public void Dispose()
    {
        _queue.Release();
        _context.DeviceApi.vkDeviceWaitIdle(_context.Device);
        _context.DeviceApi.vkDestroyCommandPool(_context.Device, _pool, null);
        _done.Dispose();
    }
}

/// <summary>State of a stand-in command allocator. Its command buffers are reused after Reset.</summary>
internal sealed unsafe class VkAllocatorState : IVkCommandAllocator, IDisposable
{
    private readonly VkContext _context;
    private readonly VkCommandPool _pool;
    private readonly List<VkCommandBuffer> _commands = [];
    private int _used;

    internal VkAllocatorState(VkContext context, CommandListType type)
    {
        _context = context;
        var info = new VkCommandPoolCreateInfo
        {
            flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = VkQueueState.FamilyOf(context, type),
        };
        VkContextChecks.Check(context.DeviceApi.vkCreateCommandPool(context.Device, &info, null, out _pool), "create command pool");
    }

    public VkCommandBuffer Begin()
    {
        if (_used == _commands.Count)
        {
            var allocate = new VkCommandBufferAllocateInfo
            {
                commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1,
            };
            VkCommandBuffer added;
            VkContextChecks.Check(_context.DeviceApi.vkAllocateCommandBuffers(_context.Device, &allocate, &added),
                "allocate command buffer");
            _commands.Add(added);
        }
        var commands = _commands[_used++];
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        VkContextChecks.Check(_context.DeviceApi.vkBeginCommandBuffer(commands, &begin), "begin command buffer");
        return commands;
    }

    internal VkResult Reset()
    {
        _used = 0;
        return _context.DeviceApi.vkResetCommandPool(_context.Device, _pool, 0);
    }

    public void Dispose() => _context.DeviceApi.vkDestroyCommandPool(_context.Device, _pool, null);
}

/// <summary>State of a stand-in fence: one timeline semaphore.</summary>
internal sealed unsafe class VkFenceState : IDisposable
{
    internal readonly VkDeviceApi Api;
    internal readonly VkDevice Device;
    internal readonly VkSemaphore Semaphore;
    /// <summary>The highest value whose signal Vulkan already has.</summary>
    internal ulong Submitted;
    private ulong _promised;
    internal ulong Promised => _promised;
    internal static readonly List<VkFenceState> Open = [];

    internal VkFenceState(VkContext context, ulong value)
    {
        Api = context.DeviceApi;
        Device = context.Device;
        Submitted = _promised = value;
        var type = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = value };
        var info = new VkSemaphoreCreateInfo { pNext = &type };
        VkContextChecks.Check(Api.vkCreateSemaphore(Device, &info, null, out Semaphore), "create timeline semaphore");
        VkQueueState.Track(this, open: true);
    }

    internal bool Promise(ulong value)
    {
        if (value <= _promised)
            return false;
        _promised = value;
        return true;
    }

    public void Dispose()
    {
        VkQueueState.Track(this, open: false);
        Api.vkDestroySemaphore(Device, Semaphore, null);
    }
}
