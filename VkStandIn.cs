using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;

namespace SE2VK;

/// <summary>
/// Vtable for COM objects that take the place of a D3D12 interface when there is no D3D12 device.
/// Owners fill slots by method name. A slot nobody has filled logs its name once and returns E_NOTIMPL.
/// </summary>
internal sealed unsafe class VkStandIn
{
    private struct Body
    {
        public nint* Vtable;
        public int References;
        public nint State;
        public nint Name;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnportedCall(nint self);

    private const int NoInterface = unchecked((int)0x80004002), NotImplemented = unchecked((int)0x80004001),
        NotFound = unchecked((int)0x887A0002); // DXGI_ERROR_NOT_FOUND
    private static readonly Guid NameId = new("4cca5fd8-921f-42c8-8566-70caf2a9b741"); // WKPDID_D3DDebugObjectNameW
    // Vtables live as long as the process, so their interface lists and delegates do too.
    private static readonly Dictionary<nint, HashSet<Guid>> Interfaces = [];
    private static readonly List<UnportedCall> KeepAlive = [];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Unported = [];

    private readonly string _name;
    private readonly string[] _slots;
    private readonly nint* _vtable;

    internal VkStandIn(string name, Action<string> log)
    {
        _name = name;
        _slots = D3D12CallNames.Slots[name];
        _vtable = (nint*)NativeMemory.AllocZeroed((nuint)_slots.Length, (nuint)sizeof(nint));
        for (int i = 3; i < _slots.Length; i++)
        {
            string call = $"{name}.{_slots[i]}";
            UnportedCall unported = _ =>
            {
                CountUnported(call, log);
                return NotImplemented;
            };
            KeepAlive.Add(unported);
            _vtable[i] = Marshal.GetFunctionPointerForDelegate(unported);
        }
        _vtable[0] = (nint)(delegate* unmanaged<Body*, Guid*, nint*, int>)&QueryInterface;
        _vtable[1] = (nint)(delegate* unmanaged<Body*, uint>)&AddRef;
        _vtable[2] = (nint)(delegate* unmanaged<Body*, uint>)&Release;
        if (Array.IndexOf(_slots, "SetName") > 0)
        {
            this["SetName"] = (nint)(delegate* unmanaged<Body*, char*, int>)&SetName;
            this["GetPrivateData"] = (nint)(delegate* unmanaged<Body*, Guid*, uint*, char*, int>)&GetPrivateData;
            this["SetPrivateDataInterface"] = (nint)(delegate* unmanaged<Body*, void*, void*, int>)&Ignore;
            this["SetPrivateData"] = (nint)(delegate* unmanaged<Body*, void*, uint, void*, int>)&IgnoreData;
        }
        var known = new HashSet<Guid> { new("00000000-0000-0000-c000-000000000046") };
        for (string type = name; type != "IUnknown"; type = D3D12CallNames.Bases[type])
            known.Add(typeof(ID3D12Device).Assembly.GetType("Vortice.Direct3D12." + type, true).GUID);
        Interfaces[(nint)_vtable] = known;
    }

    /// <summary>Logs a call that has no Vulkan version the first time, and counts it for <see cref="Report"/>.</summary>
    internal static void CountUnported(string call, Action<string> log)
    {
        if (Unported.AddOrUpdate(call, 1, (_, count) => count + 1) == 1)
            log($"Not ported to Vulkan: {call}.");
    }

    /// <summary>One line with every unported method called so far and its call count.</summary>
    internal static string Report() => $"Unported D3D12 calls: {Unported.Count} methods" +
        string.Concat(Unported.OrderByDescending(entry => entry.Value).Select(entry => $", {entry.Key} x{entry.Value}")) + ".";

    /// <summary>Points a slot at an UnmanagedCallersOnly function whose first argument is the object.</summary>
    internal nint this[string method]
    {
        get => _vtable[Slot(method)];
        set => _vtable[Slot(method)] = value;
    }

    private int Slot(string method)
    {
        int slot = Array.IndexOf(_slots, method);
        return slot >= 3 ? slot : throw new ArgumentException($"{_name} has no {method} to replace.");
    }

    /// <summary>New object with one reference. Its state is disposed with the last one.</summary>
    internal nint Create(object state)
    {
        var body = (Body*)NativeMemory.Alloc((nuint)sizeof(Body));
        *body = new Body { Vtable = _vtable, References = 1, State = GCHandle.ToIntPtr(GCHandle.Alloc(state)) };
        return (nint)body;
    }

    /// <summary>The state given to <see cref="Create"/>; only valid for objects made there.</summary>
    internal static T State<T>(nint self) where T : class =>
        Unsafe.As<T>(GCHandle.FromIntPtr(((Body*)self)->State).Target);

    [UnmanagedCallersOnly]
    private static int QueryInterface(Body* self, Guid* iid, nint* result)
    {
        bool known = Interfaces[(nint)self->Vtable].Contains(*iid);
        *result = known ? (nint)self : 0;
        if (known)
            System.Threading.Interlocked.Increment(ref self->References);
        return known ? 0 : NoInterface;
    }

    [UnmanagedCallersOnly]
    private static uint AddRef(Body* self) => (uint)System.Threading.Interlocked.Increment(ref self->References);

    [UnmanagedCallersOnly]
    private static uint Release(Body* self)
    {
        int left = System.Threading.Interlocked.Decrement(ref self->References);
        if (left == 0)
        {
            var handle = GCHandle.FromIntPtr(self->State);
            (handle.Target as IDisposable)?.Dispose();
            handle.Free();
            Marshal.FreeHGlobal(self->Name);
            NativeMemory.Free(self);
        }
        return (uint)left;
    }

    /// <summary>The name Render12 gave a stand-in object; native passes match pipelines by it.</summary>
    internal static string Name(nint self) => Marshal.PtrToStringUni(((Body*)self)->Name) ?? "";

    [UnmanagedCallersOnly]
    private static int SetName(Body* self, char* name)
    {
        Marshal.FreeHGlobal(System.Threading.Interlocked.Exchange(ref self->Name, Marshal.StringToHGlobalUni(new string(name))));
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int GetPrivateData(Body* self, Guid* id, uint* size, char* data)
    {
        string name = Name((nint)self);
        if (*id != NameId || name == "")
            return NotFound;
        // Vortice reads up to the terminator, so write one after the text.
        int length = Math.Min(name.Length, (int)*size / sizeof(char) - 1);
        name.AsSpan(0, length).CopyTo(new Span<char>(data, length));
        data[length] = '\0';
        *size = (uint)(length * sizeof(char));
        return 0;
    }

    [UnmanagedCallersOnly] private static int Ignore(Body* self, void* first, void* second) => 0;
    [UnmanagedCallersOnly] private static int IgnoreData(Body* self, void* id, uint size, void* data) => 0;
}
