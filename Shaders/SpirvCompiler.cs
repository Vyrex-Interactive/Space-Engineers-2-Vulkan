using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SE2VK.Shaders;

// Names match Vortice.Dxc.DxcShaderStage.
public enum ShaderStage { Vertex, Pixel, Geometry, Hull, Domain, Compute, Library }

// Talks to dxcompiler.dll through its COM vtables, because the game ships Vortice.Dxc 2.1.17 and the plugin
// must not bind against a different Vortice.Dxc than the one already loaded in the process.
public sealed unsafe class SpirvCompiler
{
    static readonly Guid ClsidCompiler = new("73e22d93-e6ce-47f3-b5bf-f0664f39c1b0");
    static readonly Guid ClsidUtils = new("6245d6af-66e0-48fd-80b4-4d271796748c");
    static readonly Guid IidCompiler3 = new("228b4687-5a6a-4730-900c-9702b2203f54");
    static readonly Guid IidUtils = new("4605c4cb-2019-492a-ada4-65f20bb7d67f");
    static readonly Guid IidResult = new("58346cda-dde7-4497-9461-6f87af5e0659");

    [DllImport("dxcompiler")]
    static extern int DxcCreateInstance(in Guid clsid, in Guid iid, out nint obj);

    [StructLayout(LayoutKind.Sequential)]
    struct DxcBuffer { public nint Ptr; public nuint Size; public uint Encoding; }

    readonly string _root, _cacheDir, _rootStamp, _linuxDxc;

    public SpirvCompiler(string shaderRoot, string cacheDir)
    {
        _root = Path.GetFullPath(shaderRoot);
        _cacheDir = cacheDir;
        if (OperatingSystem.IsLinux())
            _linuxDxc = LinuxCompilerPath();
        Directory.CreateDirectory(cacheDir);
        // shortcut: includes are not hashed one by one, the newest shader file time stands in for them; hash the include set if stale SPIR-V shows up.
        _rootStamp = Directory.EnumerateFiles(_root, "*.hlsl*", SearchOption.AllDirectories).Max(File.GetLastWriteTimeUtc).Ticks.ToString();
    }

    private static string LinuxCompilerPath()
    {
        if (Environment.GetEnvironmentVariable("SE2VK_DXC") is { Length: > 0 } configured)
            return Path.GetFullPath(configured);

        string assembly = Path.GetDirectoryName(typeof(SpirvCompiler).Assembly.Location);
        string bundled = Path.Combine(assembly, "dxc-linux/bin/dxc");
        if (File.Exists(bundled))
        {
            // Zip installs, such as the SE2 Plugin Loader's, drop the execute bit.
            UnixFileMode mode = File.GetUnixFileMode(bundled);
            if (!mode.HasFlag(UnixFileMode.UserExecute))
                File.SetUnixFileMode(bundled, mode | UnixFileMode.UserExecute);
            return bundled;
        }

        string development = Path.GetFullPath(Path.Combine(assembly, "../../third_party/dxc-linux/bin/dxc"));
        return File.Exists(development) ? development : "dxc";
    }

    public (byte[] Spirv, string Errors) Compile(string sourcePath, string entry, ShaderStage stage, IEnumerable<(string Name, string Value)> defines, string shaderModel, IEnumerable<string> bindingArgs)
    {
        string full = Path.GetFullPath(sourcePath);
        string source = File.ReadAllText(full);
        // Keen resolves includes against the top shader's folder first, then the shader root.
        var args = new List<string> { full, "-E", entry, "-T", Profile(stage) + "_" + shaderModel, "-HV", "2021", "-I", Path.GetDirectoryName(full), "-I", _root, "-D", "STAGE_" + stage.ToString().ToUpperInvariant() };
        foreach (var (name, value) in defines)
            args.AddRange(new[] { "-D", value == null ? name : name + "=" + value });
        args.AddRange(bindingArgs);
        // DXC emits OpDPdx, whose precision the driver picks. D3D defines these three as coarse.
        if (stage == ShaderStage.Pixel)
            args.AddRange(new[] { "-D", "ddx=ddx_coarse", "-D", "ddy=ddy_coarse", "-D", "fwidth(x)=(abs(ddx_coarse(x))+abs(ddy_coarse(x)))" });

        // Keep Linux CLI builds independent of the Windows COM cache.
        if (_linuxDxc != null)
        {
            // VRage's shared headers use IsHelperLane in non-fragment stages, where
            // these shaders have no helper lanes and Vulkan disallows the built-in.
            if (stage is not (ShaderStage.Pixel or ShaderStage.Library))
                args.AddRange(new[] { "-D", "IsHelperLane()=false" });
            return CompileLinux(args);
        }

        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source + "\0" + string.Join("\0", args) + "\0" + _rootStamp)));
        string cachePath = Path.Combine(_cacheDir, key + ".spv");
        if (File.Exists(cachePath))
            return (File.ReadAllBytes(cachePath), null);

        nint compiler = 0, utils = 0, include = 0, result = 0;
        var argPtrs = args.Select(Marshal.StringToHGlobalUni).ToArray();
        try
        {
            Marshal.ThrowExceptionForHR(DxcCreateInstance(ClsidCompiler, IidCompiler3, out compiler));
            Marshal.ThrowExceptionForHR(DxcCreateInstance(ClsidUtils, IidUtils, out utils));
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint*, int>)Vt(utils)[9])(utils, &include)); // IDxcUtils::CreateDefaultIncludeHandler
            byte[] src = Encoding.UTF8.GetBytes(source);
            Guid iid = IidResult;
            fixed (byte* s = src)
            fixed (nint* a = argPtrs)
            {
                var buffer = new DxcBuffer { Ptr = (nint)s, Size = (nuint)src.Length, Encoding = 65001 };
                Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, DxcBuffer*, nint*, uint, nint, Guid*, nint*, int>)Vt(compiler)[3])(
                    compiler, &buffer, a, (uint)argPtrs.Length, include, &iid, &result)); // IDxcCompiler3::Compile
            }
            int status;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, int*, int>)Vt(result)[3])(result, &status)); // GetStatus
            if (status < 0)
                return (null, Encoding.UTF8.GetString(ReadBlob(result, 5)).TrimEnd('\0')); // GetErrorBuffer
            byte[] spirv = ReadBlob(result, 4); // GetResult
            File.WriteAllBytes(cachePath, spirv);
            return (spirv, null);
        }
        finally
        {
            foreach (var p in argPtrs) Marshal.FreeHGlobal(p);
            Release(result); Release(include); Release(utils); Release(compiler);
        }
    }

    private (byte[] Spirv, string Errors) CompileLinux(List<string> args)
    {
        // Use a fresh file for every invocation so parallel shader jobs cannot read partial output.
        string outputPath = Path.Combine(_cacheDir, $"dxc-{Guid.NewGuid():N}.spv");
        try
        {
            var start = new ProcessStartInfo(_linuxDxc)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (string arg in args)
                start.ArgumentList.Add(arg);
            start.ArgumentList.Add("-Fo");
            start.ArgumentList.Add(outputPath);
            using var process = Process.Start(start);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return (null, "Linux DXC exceeded its 60-second compile limit.");
            }
            string diagnostics = (stderr.GetAwaiter().GetResult() + Environment.NewLine + stdout.GetAwaiter().GetResult()).Trim();
            if (process.ExitCode != 0)
                return (null, diagnostics.Length == 0 ? $"Linux DXC exited with status {process.ExitCode}." : diagnostics);
            if (!File.Exists(outputPath))
                return (null, "Linux DXC finished without writing SPIR-V.");
            byte[] spirv = File.ReadAllBytes(outputPath);
            if (spirv.Length < 20 || spirv.Length % 4 != 0 || BitConverter.ToUInt32(spirv) != 0x07230203)
                return (null, "Linux DXC wrote an invalid SPIR-V header.");
            return (spirv, null);
        }
        catch (Win32Exception e)
        {
            return (null, $"Could not start Linux DXC at '{_linuxDxc}'. Set SE2VK_DXC to the native compiler path. {e.Message}");
        }
        finally
        {
            File.Delete(outputPath);
        }
    }

    static string Profile(ShaderStage stage) => stage switch
    {
        ShaderStage.Vertex => "vs", ShaderStage.Pixel => "ps", ShaderStage.Geometry => "gs", ShaderStage.Hull => "hs",
        ShaderStage.Domain => "ds", ShaderStage.Compute => "cs", _ => "lib",
    };

    static nint* Vt(nint obj) => *(nint**)obj;

    static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged<nint, uint>)Vt(obj)[2])(obj);
    }

    static byte[] ReadBlob(nint result, int slot)
    {
        nint blob = 0;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged<nint, nint*, int>)Vt(result)[slot])(result, &blob));
        if (blob == 0) return Array.Empty<byte>();
        try
        {
            var ptr = ((delegate* unmanaged<nint, nint>)Vt(blob)[3])(blob);
            var size = ((delegate* unmanaged<nint, nuint>)Vt(blob)[4])(blob);
            return new ReadOnlySpan<byte>((void*)ptr, (int)size).ToArray();
        }
        finally { Release(blob); }
    }
}
