using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render12.Core;
using Keen.VRage.Render12.Core.Systems;
using Keen.VRage.Render12.EngineComponents;
using Keen.VRage.Render12.Resources.BindableTextures;
using Keen.VRage.Render12.Resources.Views;

namespace SE2VK;

internal static class ScreenshotCaptureBounds
{
    internal static void Apply(Harmony harmony)
    {
        var intercepted = new HarmonyMethod(typeof(ScreenshotCaptureBounds), nameof(Intercept));
        var drawInternal = typeof(Render12EngineComponent).GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance).Single(method => method.Name.Contains("g__DrawInternal|", StringComparison.Ordinal));
        harmony.Patch(drawInternal, transpiler: intercepted);
        harmony.Patch(AccessTools.Method(typeof(SceneDrawSystem), nameof(SceneDrawSystem.Draw),
            new[] { typeof(ResizableRWRenderTargetTexture) }), transpiler: intercepted);
        var take = AccessTools.Method(typeof(ScreenshotsManager), nameof(ScreenshotsManager.TakeRequestedScreenshots));
        var recycle = new HarmonyMethod(typeof(ScreenshotCaptureBounds), nameof(ReturnBeforeGrowing));
        harmony.Patch(take.MakeGenericMethod(typeof(ResizableRWRenderTargetTexture)), transpiler: recycle);
        harmony.Patch(take.MakeGenericMethod(typeof(RenderTargetTexture)), transpiler: recycle);
    }

    private static IEnumerable<CodeInstruction> Intercept(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var call = code.Single(instruction => instruction.operand is MethodInfo method &&
            method.DeclaringType == typeof(ScreenshotsManager) &&
            method.Name == nameof(ScreenshotsManager.TakeRequestedScreenshots));
        var textureType = ((MethodInfo)call.operand).GetGenericArguments()[0];
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(ScreenshotCaptureBounds), nameof(Capture)).MakeGenericMethod(textureType);
        return code;
    }

    private static IEnumerable<CodeInstruction> ReturnBeforeGrowing(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        int index = code.Select((instruction, index) => (instruction, index))
            .Single(entry => entry.instruction.operand is MethodInfo method &&
                method.DeclaringType == typeof(BindableTexturePoolManager) &&
                method.Name == nameof(BindableTexturePoolManager.BorrowResizableRWRenderTargetTexture)).index;
        if (index + 2 >= code.Count || code[index + 1].opcode != OpCodes.Newobj ||
            code[index + 2].opcode != OpCodes.Stloc_0)
            throw new InvalidOperationException("The screenshot render target allocation changed.");
        var address = new CodeInstruction(OpCodes.Ldloca_S, (byte)0);
        address.labels.AddRange(code[index].ExtractLabels());
        address.blocks.AddRange(code[index].ExtractBlocks());
        code.Insert(index, address);
        code.Insert(index + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(ScreenshotCaptureBounds), nameof(ReturnPrevious))));
        return code;
    }

    private static void ReturnPrevious(ref Borrowed<ResizableRWRenderTargetTexture>? previous)
    {
        if (previous is not { } texture)
            return;
        CoreSystems.BindableTexturePool.Return(texture);
        previous = null;
    }

    private static void Capture<TTexture>(ScreenshotsManager manager, TTexture source, bool withoutUi)
        where TTexture : ITexture2DView, ICopySourceView
    {
        var size = source.Resolution;
        if (size.X > 0 && size.Y > 0 && manager._requestedScreenshots.Count > 0 &&
            CoreSystems.ScreenBuffers.ReadyToTakeScreenshot())
        {
            var requests = manager._requestedScreenshots;
            for (int i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                if (request.DisableUi != withoutUi || request.DownsampleResolution is not { } wanted ||
                    wanted.X <= 0 || wanted.Y <= 0 || (wanted.X <= size.X && wanted.Y <= size.Y))
                    continue;

                double scale = Math.Min((double)size.X / wanted.X, (double)size.Y / wanted.Y);
                var fit = new Vector2I(Math.Clamp((int)(wanted.X * scale), 1, size.X),
                    Math.Clamp((int)(wanted.Y * scale), 1, size.Y));
                Rectangle? crop = request.CropRect;
                if (crop.HasValue)
                {
                    var visible = Rectangle.Intersect(crop.Value, new Rectangle(0, 0, size.X, size.Y));
                    crop = visible.Width > 0 && visible.Height > 0 ? visible : null;
                }
                requests[i] = new ScreenshotsManager.Screenshot(request.SaveFile, fit, crop, withoutUi,
                    request.TaskCompletionSource, request.AwaitWrite);
                Plugin.Log($"Screenshot {request.SaveFile.GetName()} adjusted from {wanted} to {fit} for a {size} source.");
            }
        }
        manager.TakeRequestedScreenshots(source, withoutUi);
    }
}
