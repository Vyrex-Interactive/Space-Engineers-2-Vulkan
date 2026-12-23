// Self-check for VkResourceTable: register, look up, change state, retire after the pool's 4-frame delay, threads.
// Run: DOTNET_ReadyToRun=0 SE2VK_VALIDATION=1 dotnet run -c Release --project tools/ResourceTableSelfTest
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Keen.VRage.Render12.Resources.Utilities;
using SE2VK;
using Vortice.Direct3D12;
using Vortice.Vulkan;

int failures = 0;
void Expect(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failures++;
}

using var context = VkContext.CreateHeadless(Console.WriteLine);
var api = context.DeviceApi;
var device = context.Device;
using var memory = new VkMemoryAllocator(api, device, context.InstanceApi, context.PhysicalDevice, deviceAddress: true);
uint[] families = { context.GraphicsFamily };

// Stand-in for Render12's GPUResourcePool: a retired resource is destroyed at the end of the 4th frame after it.
const int Delay = 4;
var pending = new List<(INonpooledGPUResource Owned, int Frame)>();
int frame = 0;
void EndFrame()
{
    frame++;
    lock (pending)
    {
        foreach (var item in pending.Where(p => frame - p.Frame >= Delay).ToList())
        {
            item.Owned.GPUDispose();
            pending.Remove(item);
        }
    }
}
var table = new VkResourceTable(owned => { lock (pending) pending.Add((owned, frame)); });

var image = new VkOwnedImage(api, device, memory, families, "final", VkOwnedImage.Describe(VkFormat.R8G8B8A8Unorm, 64, 64,
    VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc));
var buffer = new VkOwnedBuffer(api, device, memory, families, "constants", 4096, VkBufferUsageFlags.StorageBuffer, VkMemoryUse.Device);
nint imageKey = 0x1000, bufferKey = 0x2000;
var common = VkState.From(ResourceStates.Common);
table.Register(imageKey, image, common);
table.Register(bufferKey, buffer, common);

Expect(table.TryImage(imageKey, out var foundImage, out var imageState) && foundImage == image && imageState == common,
    "image lookup returns the registered image and state");
Expect(table.TryBuffer(bufferKey, out var foundBuffer, out _) && foundBuffer == buffer, "buffer lookup returns the registered buffer");
Expect(!table.TryBuffer(imageKey, out _, out _) && !table.TryImage(bufferKey, out _, out _), "lookups do not cross kinds");
Expect(!table.TryImage(0x3000, out var missing, out var missingState) && missing == null && missingState == VkState.Undefined,
    "an unknown resource is not found");
bool threw = false;
try { table.Register(imageKey, image, common); } catch (InvalidOperationException) { threw = true; }
Expect(threw, "registering a resource twice throws");

var copySource = VkState.From(ResourceStates.CopySource);
table.SetState(imageKey, copySource);
Expect(table.TryImage(imageKey, out _, out imageState) && imageState == copySource, "SetState changes the tracked state");
table.SetState(0x3000, copySource);
Expect(!table.TryImage(0x3000, out _, out _), "SetState on an unknown resource adds nothing");

Expect(table.Retire(imageKey) && !table.TryImage(imageKey, out _, out _), "a retired entry is gone at once");
Expect(!table.Retire(imageKey), "retiring twice is a no-op");
bool alive = true;
for (int i = 0; i < Delay - 1; i++)
{
    EndFrame();
    alive &= image.Image.Handle != 0;
}
Expect(alive, "the retired image survives 3 frames");
EndFrame();
Expect(image.Image.Handle == 0, "the retired image is destroyed after 4 frames");

Expect(table.Remove(bufferKey) && !table.TryBuffer(bufferKey, out _, out _) && buffer.Buffer.Handle != 0,
    "Remove drops the entry and leaves the resource to its owner");
buffer.GPUDispose();

// Worker threads register, update and retire disjoint keys at once, as Render12's resource creation does.
var owned = Enumerable.Range(0, 256).Select(i => new VkOwnedBuffer(api, device, memory, families, $"worker {i}", 256,
    VkBufferUsageFlags.StorageBuffer, VkMemoryUse.Device)).ToArray();
Parallel.For(0, owned.Length, i =>
{
    nint key = 0x10000 + i * 16;
    table.Register(key, owned[i], common);
    table.SetState(key, copySource);
    if (i % 2 == 0)
        table.Retire(key);
});
Expect(table.Count == owned.Length / 2 && Enumerable.Range(0, owned.Length).All(i =>
    table.TryBuffer(0x10000 + i * 16, out var b, out var s) == (i % 2 == 1) && (i % 2 == 0 || (b == owned[i] && s == copySource))),
    "256 parallel registers, updates and retires stay consistent");
for (int i = 0; i < Delay; i++)
    EndFrame();
foreach (var (b, i) in owned.Select((b, i) => (b, i)).Where(x => x.i % 2 == 1))
{
    table.Remove(0x10000 + i * 16);
    b.GPUDispose();
}
Expect(table.Count == 0 && pending.Count == 0 && memory.Statistics().Used == 0, "table empty, no pending retires, no leaked memory");

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
