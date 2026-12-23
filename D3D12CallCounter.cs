using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Keen.VRage.Render12.Core.CommandLists;
using Keen.VRage.Render12.Core.Device;
using SharpGen.Runtime;

namespace SE2VK;

/// <summary>
/// SE2VK_COUNT_D3D12=[frame]: counts every D3D12 and DXGI call by GPU block, by pointing the COM vtable slots at counting thunks.
/// The counts up to that frame (default 3000) and the ones of the next 600 frames go to SE2VK-d3d12-calls.tsv.
/// Calls from other threads count towards the block that the render thread has open.
/// </summary>
internal static unsafe class D3D12CallCounter
{
    private const int MaxSlots = 2048, ThunkSize = 40, Frames = 600;
    private static readonly object Lock = new();
    private static readonly List<string> Calls = [];
    private static readonly Dictionary<(nint Table, int Slot), int> Hooked = [];
    private static readonly HashSet<string> Unknown = [];
    private static readonly Dictionary<string, nint> Rows = [];
    private static readonly Stack<string> Blocks = new();
    private static readonly StringBuilder Output = new("phase\tblock\tcall\tcount\n");
    private static nint* _current;
    private static byte* _thunks;
    private static int _renderThread, _frame, _start;

    [DllImport("libc", SetLastError = true)] private static extern nint mmap(nint address, nuint length, int protection, int flags, int file, nint offset);
    [DllImport("libc", SetLastError = true)] private static extern int mprotect(nint address, nuint length, int protection);

    internal static void Apply(Harmony harmony)
    {
        _start = int.TryParse(Environment.GetEnvironmentVariable("SE2VK_COUNT_D3D12"), out int frame) && frame > 1 ? frame : 3000;
        _thunks = (byte*)mmap(0, MaxSlots * ThunkSize, 7, 0x22, -1, 0); // read, write, execute; private, anonymous
        if ((nint)_thunks == -1)
            throw new InvalidOperationException($"mmap failed: {Marshal.GetLastPInvokeError()}");
        _current = (nint*)NativeMemory.AllocZeroed((nuint)sizeof(nint));
        *_current = Row("(no block)");
        harmony.Patch(AccessTools.Constructor(typeof(CppObject), [typeof(nint)]), postfix: new HarmonyMethod(typeof(D3D12CallCounter), nameof(OnObject)));
        harmony.Patch(AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.BeginBlock)), prefix: new HarmonyMethod(typeof(D3D12CallCounter), nameof(OnBegin)));
        harmony.Patch(AccessTools.Method(typeof(CopyCommandList), nameof(CopyCommandList.EndBlock)), postfix: new HarmonyMethod(typeof(D3D12CallCounter), nameof(OnEnd)));
        harmony.Patch(AccessTools.Method(typeof(SwapChain), nameof(SwapChain.Present)), postfix: new HarmonyMethod(typeof(D3D12CallCounter), nameof(OnPresent)));
        Plugin.Log($"Counting D3D12 calls: startup until frame {_start}, then {Frames} frames.");
    }

    private static nint Row(string block)
    {
        if (!Rows.TryGetValue(block, out nint row))
            Rows[block] = row = (nint)NativeMemory.AllocZeroed(MaxSlots, sizeof(long));
        return row;
    }

    private static void OnBegin(string tag)
    {
        if (Environment.CurrentManagedThreadId != _renderThread)
            return;
        lock (Lock)
        {
            Blocks.Push(tag);
            *_current = Row(tag);
        }
    }

    private static void OnEnd()
    {
        if (Environment.CurrentManagedThreadId != _renderThread)
            return;
        lock (Lock)
        {
            Blocks.TryPop(out _);
            *_current = Row(Blocks.TryPeek(out string outer) ? outer : "(no block)");
        }
    }

    private static void OnObject(CppObject __instance, nint __0)
    {
        if (__0 == 0)
            return;
        lock (Lock)
        {
            var type = __instance.GetType();
            string[] names = null;
            while (type != null && !D3D12CallNames.Slots.TryGetValue(type.Name, out names))
                type = type.BaseType;
            if (names == null)
            {
                if (Unknown.Add(__instance.GetType().Name))
                    Plugin.Log($"D3D12 call count: {__instance.GetType().Name} is not counted.");
                return;
            }
            nint* table = *(nint**)__0;
            // IUnknown's three slots are reference counting, not work.
            for (int slot = 3; slot < names.Length; slot++)
                if (!Hooked.ContainsKey(((nint)table, slot)))
                    Hook(table, slot, $"{type.Name}.{names[slot]}");
        }
    }

    private static void Hook(nint* table, int slot, string name)
    {
        int index = Calls.Count;
        if (index == MaxSlots)
            return;
        Calls.Add(name);
        Hooked[((nint)table, slot)] = index;
        byte* code = _thunks + index * ThunkSize;
        // mov r11, _current; mov r11, [r11]; lock inc qword [r11 + index * 8]; mov r11, original; jmp r11
        new ReadOnlySpan<byte>([0x49, 0xBB]).CopyTo(new Span<byte>(code, 2));
        *(nint*)(code + 2) = (nint)_current;
        new ReadOnlySpan<byte>([0x4D, 0x8B, 0x1B, 0xF0, 0x49, 0xFF, 0x83]).CopyTo(new Span<byte>(code + 10, 7));
        *(int*)(code + 17) = index * sizeof(long);
        new ReadOnlySpan<byte>([0x49, 0xBB]).CopyTo(new Span<byte>(code + 21, 2));
        *(nint*)(code + 23) = table[slot];
        new ReadOnlySpan<byte>([0x41, 0xFF, 0xE3]).CopyTo(new Span<byte>(code + 31, 3));
        nint page = (nint)(table + slot) & ~4095;
        if (mprotect(page, 4096, 3) != 0)
            throw new InvalidOperationException($"mprotect failed: {Marshal.GetLastPInvokeError()}");
        table[slot] = (nint)code;
    }

    private static void OnPresent()
    {
        lock (Lock)
        {
            _renderThread = Environment.CurrentManagedThreadId;
            _frame++;
            if (_frame == 1)
                Dump("until first present");
            else if (_frame == _start)
                Dump($"loading, frames 2-{_start}");
            else if (_frame == _start + Frames)
            {
                Dump($"{Frames} frames");
                string path = Path.Combine(Path.GetDirectoryName(typeof(D3D12CallCounter).Assembly.Location)!, "SE2VK-d3d12-calls.tsv");
                File.WriteAllText(path, Output.ToString());
                Plugin.Log($"D3D12 call counts written to {path}.");
            }
        }
    }

    private static void Dump(string phase)
    {
        long total = 0;
        foreach (var (block, row) in Rows)
            foreach (var group in Enumerable.Range(0, Calls.Count).GroupBy(i => Calls[i]))
            {
                long count = group.Sum(i => System.Threading.Interlocked.Exchange(ref ((long*)row)[i], 0));
                if (count > 0)
                    Output.Append($"{phase}\t{block}\t{group.Key}\t{count}\n");
                total += count;
            }
        Plugin.Log($"D3D12 call count, {phase}: {total} calls over {Calls.Count} hooked slots.");
    }
}
