using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace QQPlayer.Playback.Interpolation;

/// <summary>
/// Shared D3D12 compute helpers: HLSL compilation, root signatures, PSO creation,
/// committed resource helpers, and GPU fence synchronization.
/// </summary>
internal static unsafe class D3D12ComputeHelper
{
    public const uint D3D12ShaderComponentMapping = 0x1688; // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING

    public static byte[] CompileShader(string hlslSource, string entryPoint, string target)
    {
        var hr = Compiler.Compile(
            hlslSource,
            null!,
            null!,
            entryPoint,
            entryPoint + ".hlsl",
            target,
            ShaderFlags.OptimizationLevel3,
            EffectFlags.None,
            out var codeBlob,
            out var errorBlob);

        using (codeBlob)
        using (errorBlob)
        {
            if (hr.Failure || codeBlob == null)
            {
                var errMsg = errorBlob != null
                    ? Marshal.PtrToStringAnsi(errorBlob.BufferPointer, (int)(nuint)errorBlob.BufferSize)
                    : hr.ToString();
                throw new InvalidOperationException($"HLSL compile failed ({entryPoint}/{target}): {errMsg}");
            }

            var bytecode = new byte[(int)(nuint)codeBlob.BufferSize];
            Marshal.Copy(codeBlob.BufferPointer, bytecode, 0, bytecode.Length);
            return bytecode;
        }
    }

    public static ID3D12RootSignature CreateComputeRootSignature(
        ID3D12Device device,
        int numSrv,
        int numUav,
        int numRoot32BitConstants,
        bool includeLinearClampSampler = true)
    {
        var parameters = new List<RootParameter>();
        if (numSrv > 0)
        {
            var srvRange = new DescriptorRange(DescriptorRangeType.ShaderResourceView, (uint)numSrv, 0);
            parameters.Add(new RootParameter(new RootDescriptorTable(srvRange), ShaderVisibility.All));
        }
        if (numUav > 0)
        {
            var uavRange = new DescriptorRange(DescriptorRangeType.UnorderedAccessView, (uint)numUav, 0);
            parameters.Add(new RootParameter(new RootDescriptorTable(uavRange), ShaderVisibility.All));
        }
        if (numRoot32BitConstants > 0)
        {
            parameters.Add(new RootParameter(new RootConstants(0, 0, (uint)numRoot32BitConstants), ShaderVisibility.All));
        }

        StaticSamplerDescription[] samplers = includeLinearClampSampler
            ?
            [
                new StaticSamplerDescription(
                    0,
                    Filter.MinMagMipLinear,
                    TextureAddressMode.Clamp,
                    TextureAddressMode.Clamp,
                    TextureAddressMode.Clamp,
                    0f,
                    1,
                    ComparisonFunction.Never,
                    StaticBorderColor.OpaqueBlack,
                    0f,
                    float.MaxValue,
                    ShaderVisibility.All,
                    0)
            ]
            : [];

        var desc = new RootSignatureDescription(RootSignatureFlags.None, parameters.ToArray(), samplers);
        return device.CreateRootSignature(desc, RootSignatureVersion.Version10);
    }

    public static ID3D12PipelineState CreateComputePso(ID3D12Device device, ID3D12RootSignature rootSig, byte[] bytecode)
    {
        var desc = new ComputePipelineStateDescription
        {
            RootSignature = rootSig,
            ComputeShader = bytecode
        };
        return device.CreateComputePipelineState(desc);
    }

    public static ID3D12DescriptorHeap CreateShaderVisibleSrvUavHeap(ID3D12Device device, uint count)
    {
        var desc = new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            count,
            DescriptorHeapFlags.ShaderVisible);
        return device.CreateDescriptorHeap(desc);
    }

    public static ID3D12Resource CreateDefaultBuffer(ID3D12Device device, ulong sizeBytes, ResourceFlags flags, ResourceStates initialState)
    {
        var alignedSize = Math.Max(256UL, (sizeBytes + 255UL) & ~255UL);
        var desc = ResourceDescription.Buffer(alignedSize, flags);
        return device.CreateCommittedResource(HeapType.Default, HeapFlags.None, desc, initialState, null);
    }

    public static ID3D12Resource CreateReadbackBuffer(ID3D12Device device, ulong sizeBytes)
    {
        var alignedSize = Math.Max(256UL, (sizeBytes + 255UL) & ~255UL);
        var desc = ResourceDescription.Buffer(alignedSize, ResourceFlags.None);
        return device.CreateCommittedResource(HeapType.Readback, HeapFlags.None, desc, ResourceStates.CopyDest, null);
    }

    public static ID3D12Resource CreateTexture2D(
        ID3D12Device device,
        Format format,
        int width,
        int height,
        ResourceFlags flags,
        ResourceStates initialState,
        HeapFlags heapFlags = HeapFlags.None)
    {
        var desc = ResourceDescription.Texture2D(
            format,
            (uint)width,
            (uint)height,
            1,
            1,
            1,
            0,
            flags);
        return device.CreateCommittedResource(HeapType.Default, heapFlags, desc, initialState, null);
    }

    public static void CreateTexture2DSrv(ID3D12Device device, ID3D12Resource texture, Format format, CpuDescriptorHandle handle)
    {
        var srv = new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = D3D12ShaderComponentMapping,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 }
        };
        device.CreateShaderResourceView(texture, srv, handle);
    }

    public static void CreateTexture2DUav(ID3D12Device device, ID3D12Resource texture, Format format, CpuDescriptorHandle handle)
    {
        var uav = new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 }
        };
        device.CreateUnorderedAccessView(texture, null, uav, handle);
    }

    public static void CreateRawBufferUav(ID3D12Device device, ID3D12Resource buffer, ulong byteSize, CpuDescriptorHandle handle)
    {
        var numElements = (uint)((byteSize + 3UL) / 4UL);
        var uav = new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                FirstElement = 0,
                NumElements = numElements,
                Flags = BufferUnorderedAccessViewFlags.Raw
            }
        };
        device.CreateUnorderedAccessView(buffer, null, uav, handle);
    }

    public static void CreateRawBufferSrv(ID3D12Device device, ID3D12Resource buffer, ulong byteSize, CpuDescriptorHandle handle)
    {
        var numElements = (uint)((byteSize + 3UL) / 4UL);
        var srv = new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = D3D12ShaderComponentMapping,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = 0,
                NumElements = numElements,
                Flags = BufferShaderResourceViewFlags.Raw
            }
        };
        device.CreateShaderResourceView(buffer, srv, handle);
    }

    public static void Transition(ID3D12GraphicsCommandList cmdList, ID3D12Resource res, ResourceStates before, ResourceStates after)
    {
        if (before == after) return;
        cmdList.ResourceBarrierTransition(res, before, after);
    }

    public static void UavBarrier(ID3D12GraphicsCommandList cmdList, ID3D12Resource res)
    {
        cmdList.ResourceBarrierUnorderedAccessView(res);
    }

    public static ID3D12CommandAllocator CreateComputeAllocator(ID3D12Device device, CommandListType type = CommandListType.Direct)
    {
        return device.CreateCommandAllocator(type);
    }

    public static ID3D12GraphicsCommandList CreateCommandList(ID3D12Device device, ID3D12CommandAllocator alloc, CommandListType type = CommandListType.Direct)
    {
        var list = device.CreateCommandList<ID3D12GraphicsCommandList>(0, type, alloc, null);
        list.Close();
        return list;
    }

    public static ID3D12Fence CreateFence(ID3D12Device device, ulong initialValue = 0)
    {
        return device.CreateFence(initialValue, FenceFlags.None);
    }

    public static bool WaitForFence(ID3D12Fence fence, ulong value, AutoResetEvent waitEvent, int timeoutMs = 2000)
    {
        if (fence.CompletedValue >= value) return true;
        fence.SetEventOnCompletion(value, waitEvent.SafeWaitHandle.DangerousGetHandle()).CheckError();
        return waitEvent.WaitOne(timeoutMs);
    }
}
