using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SE2VK.Shaders;

internal static class SpirvFunctionMemory
{
    // Loss B: ArmorGlobal baking kept two 128-material copies (~80 KB per thread) and creating its pipeline lost the NVIDIA device a second later.
    // shortcut: Function variables only, sizes use std430-like packing without padding; refine if a legitimate shader trips the limit.
    internal const long Max = 8192; // the largest shader that works uses 2,604

    internal static long Bytes(byte[] spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var size = new Dictionary<uint, long>();
        var constants = new Dictionary<uint, uint>();
        var pointee = new Dictionary<uint, long>();
        long total = 0;
        for (int i = 5; i < words.Length;)
        {
            int length = (int)(words[i] >> 16);
            if (length == 0 || length > words.Length - i)
                throw new InvalidOperationException("Invalid SPIR-V instruction size.");
            switch (words[i] & 0xffff)
            {
                case 21 or 22: size[words[i + 1]] = words[i + 2] / 8; break; // OpTypeInt, OpTypeFloat
                case 23 or 24: size[words[i + 1]] = size.GetValueOrDefault(words[i + 2]) * words[i + 3]; break; // vector, matrix
                case 28: size[words[i + 1]] = size.GetValueOrDefault(words[i + 2]) * constants.GetValueOrDefault(words[i + 3]); break; // OpTypeArray
                case 30: // OpTypeStruct
                    long members = 0;
                    for (int k = 2; k < length; k++)
                        members += size.GetValueOrDefault(words[i + k]);
                    size[words[i + 1]] = members;
                    break;
                case 43: constants[words[i + 2]] = words[i + 3]; break; // OpConstant
                case 32: pointee[words[i + 1]] = size.GetValueOrDefault(words[i + 3]); break; // OpTypePointer
                case 59 when words[i + 3] == 7: total += pointee.GetValueOrDefault(words[i + 1]); break; // OpVariable, Function storage
            }
            i += length;
        }
        return total;
    }

    /// <summary>Throws NotSupportedException, so the caller stays on Render12, for a module that could lose the device.</summary>
    internal static void Check(byte[] spirv)
    {
        long bytes = Bytes(spirv);
        if (bytes > Max)
            throw new NotSupportedException($"its SPIR-V keeps {bytes} bytes of function memory per thread (limit {Max})");
    }
}
