using System;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.Dxc;

// Usage: SpirvProbe <dxcompiler.dll dir>  - compiles a tiny compute shader to SPIR-V with that DXC build.
string dir = args.Length > 0 ? args[0] : AppContext.BaseDirectory;
NativeLibrary.Load(Path.Combine(dir, "dxcompiler.dll"));
const string src = "RWStructuredBuffer<uint> o : register(u0); [numthreads(64,1,1)] void main(uint i : SV_DispatchThreadID) { o[i] = WaveActiveSum(i); }";
using IDxcResult r = DxcCompiler.Compile(DxcShaderStage.Compute, src, "main", new DxcCompilerOptions { ShaderModel = DxcShaderModel.Model6_6, GenerateSpirv = true });
string errors = r.GetErrors();
Console.WriteLine(r.GetStatus().Success ? $"SPIR-V OK, {r.GetObjectBytecodeArray().Length} bytes" : "FAIL: " + errors);
foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
    if (m.ModuleName.Equals("dxcompiler.dll", StringComparison.OrdinalIgnoreCase)) Console.WriteLine("loaded: " + m.FileName);
