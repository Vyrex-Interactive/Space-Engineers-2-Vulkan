using System;
using System.Collections.Generic;

namespace SE2VK;

internal static class D3D12CallNames
{
    // interface:base:methods in vtable order, generated from vkd3d-proton's IDL files.
    internal const string Table = """
        IUnknown::QueryInterface,AddRef,Release
        IDXGIObject:IUnknown:SetPrivateData,GetPrivateDataInterface,GetPrivateData,GetParent
        IDXGIAdapter:IDXGIObject:EnumOutputs,GetDesc,CheckInterfaceSupport
        IDXGIFactory:IDXGIObject:EnumAdapters,MakeWindowAssociation,GetWindowAssociation,CreateSwapChain,CreateSoftwareAdapter
        IDXGIFactory1:IDXGIFactory:EnumAdapters1,IsCurrent
        IDXGIFactory2:IDXGIFactory1:IsWindowedStereoEnabled,CreateSwapChainForHwnd,CreateSwapChainForCoreWindow,GetSharedResourceAdapterLuid,RegisterStereoStatusWindow,RegisterStereoStatusEvent,UnregisterStereoStatus,RegisterOcclusionStatusWindow,RegisterOcclusionStatusEvent,UnregisterOcclusionStatus,CreateSwapChainForComposition
        IDXGIFactory3:IDXGIFactory2:GetCreationFlags
        IDXGIFactory4:IDXGIFactory3:EnumAdapterByLuid,EnumWarpAdapter
        IDXGIDeviceSubObject:IDXGIObject:GetDevice
        IDXGISwapChain:IDXGIDeviceSubObject:Present,GetBuffer,SetFullscreenState,GetFullscreenState,GetDesc,ResizeBuffers,ResizeTarget,GetContainingOutput,GetFrameStatistics,GetLastPresentCount
        IDXGISwapChain1:IDXGISwapChain:GetDesc1,GetFullscreenDesc,GetHwnd,GetCoreWindow,Present1,IsTemporaryMonoSupported,GetRestrictToOutput,SetBackgroundColor,GetBackgroundColor,SetRotation,GetRotation
        IDXGISwapChain2:IDXGISwapChain1:SetSourceSize,GetSourceSize,SetMaximumFrameLatency,GetMaximumFrameLatency,GetFrameLatencyWaitableObject,SetMatrixTransform,GetMatrixTransform
        IDXGISwapChain3:IDXGISwapChain2:GetCurrentBackBufferIndex,CheckColorSpaceSupport,SetColorSpace1,ResizeBuffers1
        ID3D12Object:IUnknown:GetPrivateData,SetPrivateData,SetPrivateDataInterface,SetName
        ID3D12DeviceChild:ID3D12Object:GetDevice
        ID3D12Pageable:ID3D12DeviceChild:
        ID3D12Heap:ID3D12Pageable:GetDesc
        ID3D12Heap1:ID3D12Heap:GetProtectedResourceSession
        ID3D12Resource:ID3D12Pageable:Map,Unmap,GetDesc,GetGPUVirtualAddress,WriteToSubresource,ReadFromSubresource,GetHeapProperties
        ID3D12Resource1:ID3D12Resource:GetProtectedResourceSession
        ID3D12Resource2:ID3D12Resource1:GetDesc1
        ID3D12DescriptorHeap:ID3D12Pageable:GetDesc,GetCPUDescriptorHandleForHeapStart,GetGPUDescriptorHandleForHeapStart
        ID3D12QueryHeap:ID3D12Pageable:
        ID3D12CommandSignature:ID3D12Pageable:
        ID3D12StateObject:ID3D12Pageable:
        ID3D12StateObjectProperties:IUnknown:GetShaderIdentifier,GetShaderStackSize,GetPipelineStackSize,SetPipelineStackSize
        ID3D12CommandList:ID3D12DeviceChild:GetType
        ID3D12GraphicsCommandList:ID3D12CommandList:Close,Reset,ClearState,DrawInstanced,DrawIndexedInstanced,Dispatch,CopyBufferRegion,CopyTextureRegion,CopyResource,CopyTiles,ResolveSubresource,IASetPrimitiveTopology,RSSetViewports,RSSetScissorRects,OMSetBlendFactor,OMSetStencilRef,SetPipelineState,ResourceBarrier,ExecuteBundle,SetDescriptorHeaps,SetComputeRootSignature,SetGraphicsRootSignature,SetComputeRootDescriptorTable,SetGraphicsRootDescriptorTable,SetComputeRoot32BitConstant,SetGraphicsRoot32BitConstant,SetComputeRoot32BitConstants,SetGraphicsRoot32BitConstants,SetComputeRootConstantBufferView,SetGraphicsRootConstantBufferView,SetComputeRootShaderResourceView,SetGraphicsRootShaderResourceView,SetComputeRootUnorderedAccessView,SetGraphicsRootUnorderedAccessView,IASetIndexBuffer,IASetVertexBuffers,SOSetTargets,OMSetRenderTargets,ClearDepthStencilView,ClearRenderTargetView,ClearUnorderedAccessViewUint,ClearUnorderedAccessViewFloat,DiscardResource,BeginQuery,EndQuery,ResolveQueryData,SetPredication,SetMarker,BeginEvent,EndEvent,ExecuteIndirect
        ID3D12GraphicsCommandList1:ID3D12GraphicsCommandList:AtomicCopyBufferUINT,AtomicCopyBufferUINT64,OMSetDepthBounds,SetSamplePositions,ResolveSubresourceRegion,SetViewInstanceMask
        ID3D12GraphicsCommandList2:ID3D12GraphicsCommandList1:WriteBufferImmediate
        ID3D12GraphicsCommandList3:ID3D12GraphicsCommandList2:SetProtectedResourceSession
        ID3D12GraphicsCommandList4:ID3D12GraphicsCommandList3:BeginRenderPass,EndRenderPass,InitializeMetaCommand,ExecuteMetaCommand,BuildRaytracingAccelerationStructure,EmitRaytracingAccelerationStructurePostbuildInfo,CopyRaytracingAccelerationStructure,SetPipelineState1,DispatchRays
        ID3D12GraphicsCommandList5:ID3D12GraphicsCommandList4:RSSetShadingRate,RSSetShadingRateImage
        ID3D12GraphicsCommandList6:ID3D12GraphicsCommandList5:DispatchMesh
        ID3D12GraphicsCommandList7:ID3D12GraphicsCommandList6:Barrier
        ID3D12GraphicsCommandList8:ID3D12GraphicsCommandList7:OMSetFrontAndBackStencilRef
        ID3D12GraphicsCommandList9:ID3D12GraphicsCommandList8:RSSetDepthBias,IASetIndexBufferStripCutValue
        ID3D12GraphicsCommandList10:ID3D12GraphicsCommandList9:SetProgram,DispatchGraph
        ID3D12CommandQueue:ID3D12Pageable:UpdateTileMappings,CopyTileMappings,ExecuteCommandLists,SetMarker,BeginEvent,EndEvent,Signal,Wait,GetTimestampFrequency,GetClockCalibration,GetDesc
        ID3D12RootSignature:ID3D12DeviceChild:
        ID3D12PipelineState:ID3D12Pageable:GetCachedBlob
        ID3D12Fence:ID3D12Pageable:GetCompletedValue,SetEventOnCompletion,Signal
        ID3D12Fence1:ID3D12Fence:GetCreationFlags
        ID3D12CommandAllocator:ID3D12Pageable:Reset
        ID3D12PipelineLibrary:ID3D12DeviceChild:StorePipeline,LoadGraphicsPipeline,LoadComputePipeline,GetSerializedSize,Serialize
        ID3D12PipelineLibrary1:ID3D12PipelineLibrary:LoadPipeline
        ID3D12Device:ID3D12Object:GetNodeCount,CreateCommandQueue,CreateCommandAllocator,CreateGraphicsPipelineState,CreateComputePipelineState,CreateCommandList,CheckFeatureSupport,CreateDescriptorHeap,GetDescriptorHandleIncrementSize,CreateRootSignature,CreateConstantBufferView,CreateShaderResourceView,CreateUnorderedAccessView,CreateRenderTargetView,CreateDepthStencilView,CreateSampler,CopyDescriptors,CopyDescriptorsSimple,GetResourceAllocationInfo,GetCustomHeapProperties,CreateCommittedResource,CreateHeap,CreatePlacedResource,CreateReservedResource,CreateSharedHandle,OpenSharedHandle,OpenSharedHandleByName,MakeResident,Evict,CreateFence,GetDeviceRemovedReason,GetCopyableFootprints,CreateQueryHeap,SetStablePowerState,CreateCommandSignature,GetResourceTiling,GetAdapterLuid
        ID3D12Device1:ID3D12Device:CreatePipelineLibrary,SetEventOnMultipleFenceCompletion,SetResidencyPriority
        ID3D12Device2:ID3D12Device1:CreatePipelineState
        ID3D12Device3:ID3D12Device2:OpenExistingHeapFromAddress,OpenExistingHeapFromFileMapping,EnqueueMakeResident
        ID3D12Device4:ID3D12Device3:CreateCommandList1,CreateProtectedResourceSession,CreateCommittedResource1,CreateHeap1,CreateReservedResource1,GetResourceAllocationInfo1
        ID3D12Device5:ID3D12Device4:CreateLifetimeTracker,RemoveDevice,EnumerateMetaCommands,EnumerateMetaCommandParameters,CreateMetaCommand,CreateStateObject,GetRaytracingAccelerationStructurePrebuildInfo,CheckDriverMatchingIdentifier
        ID3D12Device6:ID3D12Device5:SetBackgroundProcessingMode
        ID3D12Device7:ID3D12Device6:AddToStateObject,CreateProtectedResourceSession1
        ID3D12Device8:ID3D12Device7:GetResourceAllocationInfo2,CreateCommittedResource2,CreatePlacedResource1,CreateSamplerFeedbackUnorderedAccessView,GetCopyableFootprints1
        ID3D12Device9:ID3D12Device8:CreateShaderCacheSession,ShaderCacheControl,CreateCommandQueue1
        ID3D12Device10:ID3D12Device9:CreateCommittedResource3,CreatePlacedResource2,CreateReservedResource2
        ID3D12Device11:ID3D12Device10:CreateSampler2
        ID3D12Device12:ID3D12Device11:GetResourceAllocationInfo3
        ID3D12DeviceFactory:IUnknown:InitializeFromGlobalState,ApplyToGlobalState,SetFlags,GetFlags,GetConfigurationInterface,EnableExperimentalFeatures,CreateDevice
        ID3D12SDKConfiguration:IUnknown:SetSDKVersion
        ID3D12DeviceRemovedExtendedDataSettings:IUnknown:SetAutoBreadcrumbsEnablement,SetPageFaultEnablement,SetWatsonDumpEnablement
        ID3D12DeviceRemovedExtendedDataSettings1:ID3D12DeviceRemovedExtendedDataSettings:SetBreadcrumbContextEnablement
        ID3D12DeviceRemovedExtendedDataSettings2:ID3D12DeviceRemovedExtendedDataSettings1:UseMarkersOnlyAutoBreadcrumbs
        """;

    internal static readonly Dictionary<string, string> Bases = [];
    /// <summary>Interface name to its methods in vtable order, inherited ones first.</summary>
    internal static readonly Dictionary<string, string[]> Slots = [];

    static D3D12CallNames()
    {
        foreach (string line in Table.Split('\n'))
        {
            string[] parts = line.Trim().Split(':');
            Bases[parts[0]] = parts[1];
            Slots[parts[0]] = [.. parts[1].Length > 0 ? Slots[parts[1]] : [], .. parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries)];
        }
    }
}
