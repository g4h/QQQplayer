using Vortice.Direct3D12;
using Vortice.DXGI;

namespace QQPlayer.Playback.Interpolation;

public readonly record struct FrameDiffResult(float MeanAbsDiff, bool IsDuplicate, bool IsSceneCut);

/// <summary>
/// GPU compute shader that computes downsampled 64x36 L1 frame difference between two D3D12 textures.
/// Detects duplicate/static frames (skipping redundant AI inference) and hard scene cuts (preventing ghosting).
/// </summary>
public sealed unsafe class GpuSceneDetector : IDisposable
{
    public const float DuplicateThreshold = 0.0005f;
    public const float SceneCutThreshold = 0.22f;

    private const int GridW = 64;
    private const int GridH = 36;

    private const string HlslSource = """
        Texture2D<float4> Tex0 : register(t0);
        Texture2D<float4> Tex1 : register(t1);
        SamplerState LinearClamp : register(s0);
        RWByteAddressBuffer OutDiff : register(u0);

        groupshared uint s_sum[256];

        [numthreads(16, 16, 1)]
        void SceneDiffCS(uint3 dtid : SV_DispatchThreadID, uint gidx : SV_GroupIndex)
        {
            uint localVal = 0;
            // Sample 64x36 grid across 4x3 = 12 blocks per thread? Simpler: 16x16 = 256 threads, each loops over 9 samples -> 64x36 = 2304 samples
            for (uint i = gidx; i < 64u * 36u; i += 256u)
            {
                uint x = i % 64u;
                uint y = i / 64u;
                float2 uv = float2((x + 0.5f) / 64.0f, (y + 0.5f) / 36.0f);
                float3 c0 = Tex0.SampleLevel(LinearClamp, uv, 0).rgb;
                float3 c1 = Tex1.SampleLevel(LinearClamp, uv, 0).rgb;
                float l0 = dot(c0, float3(0.2126f, 0.7152f, 0.0722f));
                float l1 = dot(c1, float3(0.2126f, 0.7152f, 0.0722f));
                float d = max(abs(l0 - l1), dot(abs(c0 - c1), float3(0.3333f, 0.3333f, 0.3333f)));
                localVal += (uint)round(saturate(d) * 65535.0f);
            }
            s_sum[gidx] = localVal;
            GroupMemoryBarrierWithGroupSync();

            for (uint stride = 128; stride > 0; stride >>= 1)
            {
                if (gidx < stride)
                    s_sum[gidx] += s_sum[gidx + stride];
                GroupMemoryBarrierWithGroupSync();
            }

            if (gidx == 0)
            {
                OutDiff.Store(0, s_sum[0]);
            }
        }
        """;

    private readonly ID3D12RootSignature _rootSig;
    private readonly ID3D12PipelineState _pso;
    private readonly ID3D12DescriptorHeap _heap;
    private readonly uint _inc;
    private readonly ID3D12Resource _gpuOut;
    private readonly ID3D12Resource _readback;
    private readonly ID3D12CommandAllocator _alloc;
    private readonly ID3D12GraphicsCommandList _cmdList;
    private readonly ID3D12Fence _fence;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private ulong _fenceValue;
    private bool _disposed;

    public GpuSceneDetector(ID3D12Device device)
    {
        var bytecode = D3D12ComputeHelper.CompileShader(HlslSource, "SceneDiffCS", "cs_5_0");
        _rootSig = D3D12ComputeHelper.CreateComputeRootSignature(device, numSrv: 2, numUav: 1, numRoot32BitConstants: 0);
        _pso = D3D12ComputeHelper.CreateComputePso(device, _rootSig, bytecode);
        _heap = D3D12ComputeHelper.CreateShaderVisibleSrvUavHeap(device, 3);
        _inc = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        _gpuOut = D3D12ComputeHelper.CreateDefaultBuffer(device, 256, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _readback = D3D12ComputeHelper.CreateReadbackBuffer(device, 256);

        var cpu2 = _heap.GetCPUDescriptorHandleForHeapStart();
        cpu2.Ptr += _inc * 2;
        D3D12ComputeHelper.CreateRawBufferUav(device, _gpuOut, 256, cpu2);

        _alloc = D3D12ComputeHelper.CreateComputeAllocator(device);
        _cmdList = D3D12ComputeHelper.CreateCommandList(device, _alloc);
        _fence = D3D12ComputeHelper.CreateFence(device);
    }

    /// <summary>
    /// Evaluates frame difference between two textures currently in NonPixelShaderResource state.
    /// </summary>
    public FrameDiffResult Evaluate(
        ID3D12Device device,
        ID3D12CommandQueue queue,
        ID3D12Resource frame0,
        ID3D12Resource frame1,
        Format format = Format.B8G8R8A8_UNorm)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var h0 = _heap.GetCPUDescriptorHandleForHeapStart();
        var h1 = h0;
        h1.Ptr += _inc;
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame0, format, h0);
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame1, format, h1);

        _alloc.Reset();
        _cmdList.Reset(_alloc, _pso);
        _cmdList.SetDescriptorHeaps(1, [_heap]);
        _cmdList.SetComputeRootSignature(_rootSig);

        var gpuSrv = _heap.GetGPUDescriptorHandleForHeapStart();
        var gpuUav = gpuSrv;
        gpuUav.Ptr += _inc * 2;
        _cmdList.SetComputeRootDescriptorTable(0, gpuSrv);
        _cmdList.SetComputeRootDescriptorTable(1, gpuUav);

        _cmdList.Dispatch(1, 1, 1);

        D3D12ComputeHelper.Transition(_cmdList, _gpuOut, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
        _cmdList.CopyBufferRegion(_readback, 0, _gpuOut, 0, 4);
        D3D12ComputeHelper.Transition(_cmdList, _gpuOut, ResourceStates.CopySource, ResourceStates.UnorderedAccess);

        _cmdList.Close();
        queue.ExecuteCommandLists(1, [_cmdList]);

        _fenceValue++;
        queue.Signal(_fence, _fenceValue).CheckError();
        D3D12ComputeHelper.WaitForFence(_fence, _fenceValue, _fenceEvent);

        void* pMapped = null;
        var range = new Vortice.Direct3D12.Range(0, 4);
        _readback.Map(0, range, &pMapped).CheckError();
        uint sum;
        try
        {
            sum = *(uint*)pMapped;
        }
        finally
        {
            _readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }

        var meanDiff = (float)sum / (GridW * GridH * 65535.0f);
        return new FrameDiffResult(
            meanDiff,
            IsDuplicate: meanDiff < DuplicateThreshold,
            IsSceneCut: meanDiff > SceneCutThreshold);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fenceEvent.Dispose();
        _fence.Dispose();
        _cmdList.Dispose();
        _alloc.Dispose();
        _readback.Dispose();
        _gpuOut.Dispose();
        _heap.Dispose();
        _pso.Dispose();
        _rootSig.Dispose();
    }
}
