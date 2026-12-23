// Self-check for the stand-in D3D12 queues, allocators, fences and timestamp queries.
// Run: SE2VK_VALIDATION=1 VK_KHRONOS_VALIDATION_VALIDATE_SYNC=true dotnet run -c Release --project tools/QueueSelfTest
// SE2VK_ONE_QUEUE=1 puts all four queues on one Vulkan queue.
// SE2VK_SELFTEST_FAULT=1 drops one queue wait: sync validation must then report a hazard.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SE2VK;
using Vortice.Direct3D12;
using Vortice.Vulkan;

unsafe
{
    int failures = 0;
    void Expect(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok)
            failures++;
    }

    const int Frames = 60, Spans = 4, Words = 65536;
    bool fault = Environment.GetEnvironmentVariable("SE2VK_SELFTEST_FAULT") == "1";
    var logged = new List<string>();
    void Log(string line)
    {
        logged.Add(line);
        Console.WriteLine(line);
    }

    var context = VkContext.CreateHeadless(Console.WriteLine);
    Console.WriteLine("Validation layer: " + (File.ReadLines("/proc/self/maps")
        .FirstOrDefault(line => line.Contains("VkLayer_khronos_validation"))?.Split(' ')[^1] ?? "not loaded"));
    var table = VkStandalone.Device(Log);
    var device = new ID3D12Device5(table.Create(context));

    // Same order and types as Render12's DeviceContext: Present, Direct, Compute, Copy.
    CommandListType[] types = [CommandListType.Direct, CommandListType.Direct, CommandListType.Compute, CommandListType.Copy];
    var queues = types.Select(type => device.CreateCommandQueue<ID3D12CommandQueue>(new CommandQueueDescription(type))).ToArray();
    var states = queues.Select(queue => VkStandIn.State<VkQueueState>(queue.NativePointer)).ToArray();
    Console.WriteLine("Queues: " + string.Join(", ", states.Select(state => $"0x{state.Queue.Handle:x} family {state.Family}")));
    int expected = Environment.GetEnvironmentVariable("SE2VK_ONE_QUEUE") == "1" ? 1 : 4;
    Expect(states.Select(state => state.Queue.Handle).Distinct().Count() == expected, $"four D3D12 queues use {expected} Vulkan queue(s)");
    queues[0].GetTimestampFrequency(out ulong frequency).CheckError();
    Expect(frequency > 1_000_000, $"timestamp frequency {frequency} Hz");

    var fences = types.Select(_ => device.CreateFence<ID3D12Fence>(0)).ToArray();
    using var memory = new VkMemoryAllocator(context.DeviceApi, context.Device, context.InstanceApi, context.PhysicalDevice, true);
    uint[] families = new[] { context.GraphicsFamily, context.ComputeFamily, context.TransferFamily }.Distinct().ToArray();
    VkOwnedBuffer Buffer(string name, ulong size, VkMemoryUse use) => new(context.DeviceApi, context.Device, memory, families,
        name, size, VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst, use);
    var data = Enumerable.Range(0, 3).Select(i => Buffer($"data {i}", Words * 4, VkMemoryUse.Device)).ToArray();
    var results = Enumerable.Range(0, Spans).Select(i => Buffer($"result {i}", Words * 4, VkMemoryUse.Readback)).ToArray();
    var times = Enumerable.Range(0, Spans).Select(i => Buffer($"times {i}", 64, VkMemoryUse.Readback)).ToArray();
    VkResourceHandle.Released = _ => { };
    var timeHandles = times.Select(buffer =>
    {
        var handle = VkResourceHandle.Create(ResourceDescription.Buffer(64), HeapType.Readback, 0, (nint)buffer.Mapped);
        VkResourceTable.Shared.Register(handle.NativePointer, buffer, VkState.From(ResourceStates.CopyDest));
        return handle;
    }).ToArray();
    var heaps = Enumerable.Range(0, Spans).Select(_ => types.Select(type => device.CreateQueryHeap<ID3D12QueryHeap>(
        new QueryHeapDescription(type == CommandListType.Copy ? QueryHeapType.CopyQueueTimestamp : QueryHeapType.Timestamp, 2)))
        .ToArray()).ToArray();
    var allocators = Enumerable.Range(0, Spans).Select(_ => types.Select(type =>
        device.CreateCommandAllocator<ID3D12CommandAllocator>(type)).ToArray()).ToArray();
    var lists = Enumerable.Range(0, Spans).Select(span => types.Select((type, i) =>
        device.CreateCommandList<ID3D12GraphicsCommandList4>(0, type, allocators[span][i])).ToArray()).ToArray();

    // Each frame runs a value through all queues: Present fills, Direct and Compute copy on, Copy writes the readback.
    var api = context.DeviceApi;
    using var reached = new AutoResetEvent(false);
    bool values = true, ordered = true, events = true;
    double submitMs = 0, waitMs = 0;
    var gpu = new double[4];
    void Check(int frame)
    {
        int span = frame % Spans;
        var words = new ReadOnlySpan<uint>(results[span].Mapped, Words);
        values &= words.IndexOfAnyExcept((uint)frame + 1) < 0;
        var stamps = stackalloc ulong[8];
        new ReadOnlySpan<ulong>(times[span].Mapped, 6).CopyTo(new Span<ulong>(stamps, 6));
        var pool = VkStandIn.State<VkQueryHeapState>(heaps[span][3].NativePointer).Pool;
        ordered &= api.vkGetQueryPoolResults(context.Device, pool, 0, 2, 16, stamps + 6, 8, VkQueryResultFlags.Bit64) == VkResult.Success;
        for (int i = 0; i < 8; i++)
            ordered &= stamps[i] != 0 && (i == 0 || stamps[i] >= stamps[i - 1]);
        for (int i = 0; i < 4; i++)
            gpu[i] += (stamps[i * 2 + 1] - stamps[i * 2]) * 1e6 / frequency / Frames;
    }

    for (int frame = 0; frame < Frames; frame++)
    {
        int span = frame % Spans;
        if (frame >= Spans)
        {
            long before = Stopwatch.GetTimestamp();
            ulong old = (ulong)(frame - Spans) + 1;
            if (fences[3].CompletedValue < old)
            {
                fences[3].SetEventOnCompletion(old, reached.SafeWaitHandle.DangerousGetHandle()).CheckError();
                events &= reached.WaitOne(0);
            }
            waitMs += Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            Check(frame - Spans);
            for (int i = 0; i < 4; i++)
            {
                allocators[span][i].Reset();
                lists[span][i].Reset(allocators[span][i], null);
            }
        }
        for (int i = 0; i < 4; i++)
        {
            var list = lists[span][i];
            var commands = VkStandIn.State<VkListState>(list.NativePointer).Commands;
            list.EndQuery(heaps[span][i], QueryType.Timestamp, 0);
            var copy = new VkBufferCopy { size = Words * 4 };
            if (i == 0)
                api.vkCmdFillBuffer(commands, data[0].Buffer, 0, Words * 4, (uint)frame + 1);
            else
                api.vkCmdCopyBuffer(commands, data[i - 1].Buffer, i == 3 ? results[span].Buffer : data[i].Buffer, 1, &copy);
            list.EndQuery(heaps[span][i], QueryType.Timestamp, 1);
            if (i < 3)
                list.ResolveQueryData(heaps[span][i], QueryType.Timestamp, 0, 2, timeHandles[span], (ulong)i * 16);
            list.Close();
        }
        long start = Stopwatch.GetTimestamp();
        ulong value = (ulong)frame + 1;
        // Present overwrites what the last frame's Compute copy read.
        if (frame > 0)
            queues[0].Wait(fences[3], value - 1).CheckError();
        // Odd frames submit the consumers first, so every wait comes before its signal, which D3D12 allows.
        for (int step = 0; step < 4; step++)
        {
            int i = frame % 2 == 0 ? step : 3 - step;
            if (i > 0 && !(fault && i == 2))
                queues[i].Wait(fences[i - 1], value).CheckError();
            queues[i].ExecuteCommandList(lists[span][i]);
            queues[i].Signal(fences[i], value).CheckError();
            if (frame == 1 && step == 0)
                Expect(VkQueueState.Describe().Contains("held, waits for 2 of fence"), "the stall report names a held wait");
        }
        submitMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    fences[3].SetEventOnCompletion(Frames, (nint)0).CheckError();
    for (int frame = Frames - Spans; frame < Frames; frame++)
        Check(frame);
    Expect(values, $"{Frames} frames carried {Words} words through four queues");
    Expect(ordered, "timestamps of the four queues are in dependency order");
    Expect(events, "fence events are set");
    Console.WriteLine($"  GPU us per queue: {string.Join(", ", gpu.Select(us => us.ToString("F1")))}; " +
        $"CPU per frame: {submitMs / Frames * 1000:F0} us for 12 queue calls, {waitMs / Frames * 1000:F0} us waiting");
    Expect(fences[3].CompletedValue == Frames && device.DeviceRemovedReason.Success, "fence value and device state");
    Expect(logged.Count == 0, "no unported or failed call");
    Expect(queues[0].Signal(fences[0], 1).Failure, "a fence that goes back is refused");

    // A new buffer reads as zero on whichever queue uses it first. The copy goes first, on the copy queue.
    var fresh = new List<ID3D12Resource>();
    bool zero = true;
    VkResourceHandle.Released = pointer =>
    {
        if (!VkResourceTable.Shared.TryBuffer(pointer, out var owned, out _))
            return;
        VkResourceTable.Shared.Remove(pointer);
        owned.GPUDispose();
    };
    for (int round = 0; round < 8; round++)
    {
        int i = 3 - round % 4;
        var source = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.DefaultHeapProperties, HeapFlags.None,
            ResourceDescription.Buffer(65536), ResourceStates.Common);
        var back = device.CreateCommittedResource<ID3D12Resource>(HeapProperties.ReadbackHeapProperties, HeapFlags.None,
            ResourceDescription.Buffer(65536), ResourceStates.CopyDest);
        fresh.Add(source);
        fresh.Add(back);
        void* mapped;
        back.Map(0, &mapped).CheckError();
        new Span<byte>(mapped, 65536).Fill(0xCD);
        allocators[round / 4][i].Reset();
        lists[round / 4][i].Reset(allocators[round / 4][i], null);
        lists[round / 4][i].CopyBufferRegion(back, 0, source, 0, 65536);
        lists[round / 4][i].Close();
        queues[i].ExecuteCommandList(lists[round / 4][i]);
        ulong value = (ulong)(Frames + 1 + round);
        queues[i].Signal(fences[i], value).CheckError();
        fences[i].SetEventOnCompletion(value, (nint)0).CheckError();
        zero &= new ReadOnlySpan<byte>(mapped, 65536).IndexOfAnyExcept((byte)0) < 0;
    }
    Expect(zero, "new buffers read as zero on each queue that uses them first");
    foreach (var resource in fresh)
        resource.Dispose();

    // The CPU sync that GPUProfiler does.
    using (var fence = device.CreateFence<ID3D12Fence>(5))
    {
        fence.Signal(6);
        queues[1].Signal(fence, 7).CheckError();
        fence.SetEventOnCompletion(7, reached.SafeWaitHandle.DangerousGetHandle()).CheckError();
        Expect(reached.WaitOne(1000) && fence.CompletedValue == 7, "CPU signal, then queue signal");
    }

    // Render12 releases its fences at exit while the queues still use them. The layer reports a semaphore destroyed in use.
    var released = device.CreateFence<ID3D12Fence>(0);
    queues[1].Signal(released, 1).CheckError();
    queues[2].Wait(released, 1).CheckError();
    released.Dispose();

    foreach (var handle in timeHandles)
    {
        VkResourceTable.Shared.Remove(handle.NativePointer);
        handle.Dispose();
    }
    foreach (var child in lists.SelectMany(x => x).Cast<IDisposable>().Concat(allocators.SelectMany(x => x))
                 .Concat(heaps.SelectMany(x => x)).Concat(fences).Concat(queues))
        child.Dispose();
    foreach (var buffer in data.Concat(results).Concat(times))
        buffer.GPUDispose();
    memory.Dispose();
    // Destroys the Vulkan device: the layer reports any object still alive.
    device.Dispose();
    Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
    return failures == 0 ? 0 : 1;
}
