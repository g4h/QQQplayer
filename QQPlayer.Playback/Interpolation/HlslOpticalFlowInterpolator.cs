using Vortice.Direct3D12;
using Vortice.DXGI;

namespace QQPlayer.Playback.Interpolation;

/// <summary>
/// Pure D3D12 HLSL two-level pyramid bidirectional optical flow interpolator with
/// forward-backward consistency occlusion handling. Zero external models; runs on any DX12 GPU.
/// </summary>
public sealed unsafe class HlslOpticalFlowInterpolator : IGpuFrameInterpolator
{
    private const string HlslSource = """
        Texture2D<float4> Src0 : register(t0);
        Texture2D<float4> Src1 : register(t1);
        Texture2D<float2> FlowIn0 : register(t2);
        Texture2D<float2> FlowIn1 : register(t3);
        SamplerState LinearClamp : register(s0);

        RWTexture2D<float> OutLuma0 : register(u0);
        RWTexture2D<float> OutLuma1 : register(u1);
        RWTexture2D<float2> OutFlow01 : register(u0);
        RWTexture2D<float2> OutFlow10 : register(u1);
        RWTexture2D<float4> OutColor : register(u0);

        cbuffer Params : register(b0)
        {
            uint OutW;
            uint OutH;
            uint SrcW;
            uint SrcH;
            float Timestep;
            float FlowScale;
            int SearchRadius;
            int UseInitFlow;
        };

        [numthreads(16, 16, 1)]
        void LumaDownsampleCS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= OutW || dtid.y >= OutH) return;
            float2 uv = (float2(dtid.xy) + 0.5f) / float2(OutW, OutH);
            float3 c0 = Src0.SampleLevel(LinearClamp, uv, 0).rgb;
            float3 c1 = Src1.SampleLevel(LinearClamp, uv, 0).rgb;
            OutLuma0[dtid.xy] = dot(c0, float3(0.2126f, 0.7152f, 0.0722f));
            OutLuma1[dtid.xy] = dot(c1, float3(0.2126f, 0.7152f, 0.0722f));
        }

        // Src0 = Luma0, Src1 = Luma1 bound as Texture2D<float4> (r channel is luma)
        float SampleLuma(Texture2D<float4> tex, float2 px, float2 dim)
        {
            float2 uv = (px + 0.5f) / dim;
            return tex.SampleLevel(LinearClamp, uv, 0).r;
        }

        float ComputePatchSad(Texture2D<float4> a, Texture2D<float4> b, float2 pA, float2 pB, float2 dim)
        {
            float sad = 0.0f;
            [unroll]
            for (int dy = -2; dy <= 2; dy += 2)
            {
                [unroll]
                for (int dx = -2; dx <= 2; dx += 2)
                {
                    float la = SampleLuma(a, pA + float2(dx, dy), dim);
                    float lb = SampleLuma(b, pB + float2(dx, dy), dim);
                    sad += abs(la - lb);
                }
            }
            return sad;
        }

        float2 EstimateFlow(Texture2D<float4> fromTex, Texture2D<float4> toTex, float2 pos, float2 dim, float2 initGuess, int radius)
        {
            float2 bestOffset = initGuess;
            float bestSad = ComputePatchSad(fromTex, toTex, pos, pos + initGuess, dim);
            // Bias slightly toward zero/initial guess to avoid noisy flat-region jumps
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    float2 cand = initGuess + float2(dx, dy);
                    float sad = ComputePatchSad(fromTex, toTex, pos, pos + cand, dim) + 0.0015f * length(cand);
                    if (sad < bestSad)
                    {
                        bestSad = sad;
                        bestOffset = cand;
                    }
                }
            }
            return bestOffset;
        }

        [numthreads(16, 16, 1)]
        void BidirectionalFlowCS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= OutW || dtid.y >= OutH) return;
            float2 dim = float2(OutW, OutH);
            float2 pos = float2(dtid.xy);
            float2 init01 = float2(0, 0);
            float2 init10 = float2(0, 0);
            if (UseInitFlow != 0)
            {
                float2 uv = (pos + 0.5f) / dim;
                init01 = FlowIn0.SampleLevel(LinearClamp, uv, 0) * FlowScale;
                init10 = FlowIn1.SampleLevel(LinearClamp, uv, 0) * FlowScale;
            }
            OutFlow01[dtid.xy] = EstimateFlow(Src0, Src1, pos, dim, init01, SearchRadius);
            OutFlow10[dtid.xy] = EstimateFlow(Src1, Src0, pos, dim, init10, SearchRadius);
        }

        [numthreads(16, 16, 1)]
        void FlowWarpSynthesizeCS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= OutW || dtid.y >= OutH) return;
            float2 outDim = float2(OutW, OutH);
            float2 uv = (float2(dtid.xy) + 0.5f) / outDim;
            float2 flowDim = float2(SrcW, SrcH);
            float2 pxToUv = 1.0f / flowDim;

            // Spatial 3x3 smoothed flow at half-res grid
            float2 f01 = float2(0, 0);
            float2 f10 = float2(0, 0);
            [unroll]
            for (int oy = -1; oy <= 1; oy++)
            {
                [unroll]
                for (int ox = -1; ox <= 1; ox++)
                {
                    float2 suv = uv + float2(ox, oy) * pxToUv;
                    f01 += FlowIn0.SampleLevel(LinearClamp, suv, 0);
                    f10 += FlowIn1.SampleLevel(LinearClamp, suv, 0);
                }
            }
            f01 /= 9.0f;
            f10 /= 9.0f;

            float t = clamp(Timestep, 0.0f, 1.0f);
            float2 d01 = f01 * pxToUv;
            float2 d10 = f10 * pxToUv;

            // Midpoint-aligned symmetric warp
            float2 uv0 = uv - d01 * t;
            float2 uv1 = uv - d10 * (1.0f - t);

            float3 c0 = Src0.SampleLevel(LinearClamp, uv0, 0).rgb;
            float3 c1 = Src1.SampleLevel(LinearClamp, uv1, 0).rgb;

            // Forward-backward consistency check for occlusion handling
            float2 backCheck0 = f01 + FlowIn1.SampleLevel(LinearClamp, uv0 + d01, 0);
            float2 backCheck1 = f10 + FlowIn0.SampleLevel(LinearClamp, uv1 + d10, 0);
            float err0 = length(backCheck0);
            float err1 = length(backCheck1);

            float w0 = (1.0f - t) / (1.0f + err0 * 0.45f);
            float w1 = t / (1.0f + err1 * 0.45f);
            float wSum = max(1e-4f, w0 + w1);
            float3 blended = (c0 * w0 + c1 * w1) / wSum;

            OutColor[dtid.xy] = float4(saturate(blended), 1.0f);
        }
        """;

    public string Name => "GPU 极速光流 (D3D12 HLSL)";
    public bool IsReady => !_disposed;

    private readonly ID3D12RootSignature _lumaRootSig;
    private readonly ID3D12PipelineState _lumaPso;
    private readonly ID3D12RootSignature _flowRootSig;
    private readonly ID3D12PipelineState _flowPso;
    private readonly ID3D12RootSignature _synthRootSig;
    private readonly ID3D12PipelineState _synthPso;

    private readonly ID3D12DescriptorHeap _heap;
    private readonly uint _inc;
    private readonly ID3D12CommandAllocator _alloc;
    private readonly ID3D12GraphicsCommandList _cmdList;
    private readonly ID3D12Fence _fence;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private ulong _fenceValue;

    private int _allocW, _allocH;
    private ID3D12Resource? _luma0Quarter, _luma1Quarter;
    private ID3D12Resource? _luma0Half, _luma1Half;
    private ID3D12Resource? _flow01Quarter, _flow10Quarter;
    private ID3D12Resource? _flow01Half, _flow10Half;
    private bool _disposed;

    // Heap layout (21 descriptors):
    // 0: Src0, 1: Src1,
    // 2: Luma0Q UAV, 3: Luma1Q UAV, 4: Luma0Q SRV, 5: Luma1Q SRV,
    // 6: Luma0H UAV, 7: Luma1H UAV, 8: Luma0H SRV, 9: Luma1H SRV,
    // 10: Flow01Q SRV, 11: Flow10Q SRV,
    // 12: Flow01Q UAV, 13: Flow10Q UAV,
    // 14: Flow01H UAV, 15: Flow10H UAV,
    // 16: Src0 (for synth), 17: Src1 (for synth), 18: Flow01H SRV, 19: Flow10H SRV,
    // 20: OutColor UAV
    private const uint HeapCount = 21;

    public HlslOpticalFlowInterpolator(ID3D12Device device)
    {
        var lumaBc = D3D12ComputeHelper.CompileShader(HlslSource, "LumaDownsampleCS", "cs_5_0");
        var flowBc = D3D12ComputeHelper.CompileShader(HlslSource, "BidirectionalFlowCS", "cs_5_0");
        var synthBc = D3D12ComputeHelper.CompileShader(HlslSource, "FlowWarpSynthesizeCS", "cs_5_0");

        _lumaRootSig = D3D12ComputeHelper.CreateComputeRootSignature(device, numSrv: 2, numUav: 2, numRoot32BitConstants: 8);
        _lumaPso = D3D12ComputeHelper.CreateComputePso(device, _lumaRootSig, lumaBc);

        _flowRootSig = D3D12ComputeHelper.CreateComputeRootSignature(device, numSrv: 4, numUav: 2, numRoot32BitConstants: 8);
        _flowPso = D3D12ComputeHelper.CreateComputePso(device, _flowRootSig, flowBc);

        _synthRootSig = D3D12ComputeHelper.CreateComputeRootSignature(device, numSrv: 4, numUav: 1, numRoot32BitConstants: 8);
        _synthPso = D3D12ComputeHelper.CreateComputePso(device, _synthRootSig, synthBc);

        _heap = D3D12ComputeHelper.CreateShaderVisibleSrvUavHeap(device, HeapCount);
        _inc = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        _alloc = D3D12ComputeHelper.CreateComputeAllocator(device);
        _cmdList = D3D12ComputeHelper.CreateCommandList(device, _alloc);
        _fence = D3D12ComputeHelper.CreateFence(device);
    }

    private CpuDescriptorHandle CpuAt(uint index)
    {
        var h = _heap.GetCPUDescriptorHandleForHeapStart();
        h.Ptr += _inc * index;
        return h;
    }

    private GpuDescriptorHandle GpuAt(uint index)
    {
        var h = _heap.GetGPUDescriptorHandleForHeapStart();
        h.Ptr += _inc * index;
        return h;
    }

    private static (int Hw, int Hh, int Qw, int Qh) ComputePyramidDims(int width, int height)
    {
        var maxDim = Math.Max(width, height);
        var fineScale = maxDim > 640 ? 640.0 / maxDim : 0.5;
        var hw = Math.Max(64, ((int)Math.Round(width * fineScale)) & ~1);
        var hh = Math.Max(36, ((int)Math.Round(height * fineScale)) & ~1);
        var qw = Math.Max(32, (hw / 2) & ~1);
        var qh = Math.Max(18, (hh / 2) & ~1);
        return (hw, hh, qw, qh);
    }

    private void EnsurePyramids(ID3D12Device device, int width, int height)
    {
        if (_allocW == width && _allocH == height && _luma0Quarter != null) return;
        WaitGpu();
        ReleasePyramids();

        var (hw, hh, qw, qh) = ComputePyramidDims(width, height);

        _luma0Quarter = D3D12ComputeHelper.CreateTexture2D(device, Format.R16_Float, qw, qh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _luma1Quarter = D3D12ComputeHelper.CreateTexture2D(device, Format.R16_Float, qw, qh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _luma0Half = D3D12ComputeHelper.CreateTexture2D(device, Format.R16_Float, hw, hh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _luma1Half = D3D12ComputeHelper.CreateTexture2D(device, Format.R16_Float, hw, hh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);

        _flow01Quarter = D3D12ComputeHelper.CreateTexture2D(device, Format.R16G16_Float, qw, qh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _flow10Quarter = D3D12ComputeHelper.CreateTexture2D(device, Format.R16G16_Float, qw, qh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _flow01Half = D3D12ComputeHelper.CreateTexture2D(device, Format.R16G16_Float, hw, hh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _flow10Half = D3D12ComputeHelper.CreateTexture2D(device, Format.R16G16_Float, hw, hh, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);

        D3D12ComputeHelper.CreateTexture2DUav(device, _luma0Quarter, Format.R16_Float, CpuAt(2));
        D3D12ComputeHelper.CreateTexture2DUav(device, _luma1Quarter, Format.R16_Float, CpuAt(3));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _luma0Quarter, Format.R16_Float, CpuAt(4));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _luma1Quarter, Format.R16_Float, CpuAt(5));

        D3D12ComputeHelper.CreateTexture2DUav(device, _luma0Half, Format.R16_Float, CpuAt(6));
        D3D12ComputeHelper.CreateTexture2DUav(device, _luma1Half, Format.R16_Float, CpuAt(7));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _luma0Half, Format.R16_Float, CpuAt(8));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _luma1Half, Format.R16_Float, CpuAt(9));

        D3D12ComputeHelper.CreateTexture2DSrv(device, _flow01Quarter, Format.R16G16_Float, CpuAt(10));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _flow10Quarter, Format.R16G16_Float, CpuAt(11));
        D3D12ComputeHelper.CreateTexture2DUav(device, _flow01Quarter, Format.R16G16_Float, CpuAt(12));
        D3D12ComputeHelper.CreateTexture2DUav(device, _flow10Quarter, Format.R16G16_Float, CpuAt(13));

        D3D12ComputeHelper.CreateTexture2DUav(device, _flow01Half, Format.R16G16_Float, CpuAt(14));
        D3D12ComputeHelper.CreateTexture2DUav(device, _flow10Half, Format.R16G16_Float, CpuAt(15));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _flow01Half, Format.R16G16_Float, CpuAt(18));
        D3D12ComputeHelper.CreateTexture2DSrv(device, _flow10Half, Format.R16G16_Float, CpuAt(19));

        _allocW = width;
        _allocH = height;
    }

    public bool Interpolate(
        ID3D12Device device,
        ID3D12CommandQueue commandQueue,
        ID3D12Resource frame0,
        ID3D12Resource frame1,
        int width,
        int height,
        float timestep,
        ID3D12Resource outputTexture,
        float inferenceScale)
    {
        if (_disposed || width <= 0 || height <= 0) return false;

        // Wait if previous frame on this interpolator hasn't finished before resetting allocator
        WaitGpu();
        EnsurePyramids(device, width, height);

        var (hw, hh, qw, qh) = ComputePyramidDims(width, height);

        var srcFmt = frame0.Description.Format;
        var outFmt = outputTexture.Description.Format;
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame0, srcFmt, CpuAt(0));
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame1, srcFmt, CpuAt(1));
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame0, srcFmt, CpuAt(16));
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame1, srcFmt, CpuAt(17));
        D3D12ComputeHelper.CreateTexture2DUav(device, outputTexture, outFmt, CpuAt(20));

        _alloc.Reset();
        _cmdList.Reset(_alloc, _lumaPso);
        _cmdList.SetDescriptorHeaps(1, [_heap]);

        // 1. Luma downsample 1/4 & 1/2
        _cmdList.SetComputeRootSignature(_lumaRootSig);
        _cmdList.SetComputeRootDescriptorTable(0, GpuAt(0));
        _cmdList.SetComputeRootDescriptorTable(1, GpuAt(2));
        DispatchWithConstants((uint)qw, (uint)qh, (uint)width, (uint)height, timestep, 1f, 0, 0);

        _cmdList.SetComputeRootDescriptorTable(0, GpuAt(0));
        _cmdList.SetComputeRootDescriptorTable(1, GpuAt(6));
        DispatchWithConstants((uint)hw, (uint)hh, (uint)width, (uint)height, timestep, 1f, 0, 0);

        D3D12ComputeHelper.Transition(_cmdList, _luma0Quarter!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        D3D12ComputeHelper.Transition(_cmdList, _luma1Quarter!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        D3D12ComputeHelper.Transition(_cmdList, _luma0Half!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        D3D12ComputeHelper.Transition(_cmdList, _luma1Half!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);

        // 2. Coarse bidirectional flow on 1/4 res (radius = 6 -> +-24 px at full res)
        _cmdList.SetPipelineState(_flowPso);
        _cmdList.SetComputeRootSignature(_flowRootSig);
        _cmdList.SetComputeRootDescriptorTable(0, GpuAt(4));  // Luma0Q, Luma1Q
        _cmdList.SetComputeRootDescriptorTable(1, GpuAt(12)); // Flow01Q UAV, Flow10Q UAV
        DispatchWithConstants((uint)qw, (uint)qh, (uint)qw, (uint)qh, timestep, 1f, 6, 0);

        D3D12ComputeHelper.Transition(_cmdList, _flow01Quarter!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        D3D12ComputeHelper.Transition(_cmdList, _flow10Quarter!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);

        // 3. Fine bidirectional flow on normalized fine grid guided by coarse flow
        _cmdList.SetComputeRootDescriptorTable(0, GpuAt(8));  // 8:Luma0H, 9:Luma1H, 10:Flow01Q, 11:Flow10Q
        _cmdList.SetComputeRootDescriptorTable(1, GpuAt(14)); // 14:Flow01H UAV, 15:Flow10H UAV
        DispatchWithConstants((uint)hw, (uint)hh, (uint)hw, (uint)hh, timestep, (float)hw / qw, 3, 1);

        D3D12ComputeHelper.Transition(_cmdList, _flow01Half!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        D3D12ComputeHelper.Transition(_cmdList, _flow10Half!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);

        // 4. Occlusion-aware bidirectional warp synthesis at full output resolution
        _cmdList.SetPipelineState(_synthPso);
        _cmdList.SetComputeRootSignature(_synthRootSig);
        _cmdList.SetComputeRootDescriptorTable(0, GpuAt(16)); // 16:Src0, 17:Src1, 18:Flow01H, 19:Flow10H
        _cmdList.SetComputeRootDescriptorTable(1, GpuAt(20)); // 20:OutColor UAV
        DispatchWithConstants((uint)width, (uint)height, (uint)hw, (uint)hh, timestep, 1f, 0, 0);

        D3D12ComputeHelper.UavBarrier(_cmdList, outputTexture);

        // Restore internal textures to UnorderedAccess for next frame
        D3D12ComputeHelper.Transition(_cmdList, _luma0Quarter!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _luma1Quarter!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _luma0Half!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _luma1Half!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _flow01Quarter!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _flow10Quarter!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _flow01Half!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
        D3D12ComputeHelper.Transition(_cmdList, _flow10Half!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);

        _cmdList.Close();
        commandQueue.ExecuteCommandLists(1, [_cmdList]);
        _fenceValue++;
        commandQueue.Signal(_fence, _fenceValue).CheckError();
        return true;
    }

    private void DispatchWithConstants(uint outW, uint outH, uint srcW, uint srcH, float timestep, float flowScale, int radius, int useInit)
    {
        var c = stackalloc uint[8];
        c[0] = outW;
        c[1] = outH;
        c[2] = srcW;
        c[3] = srcH;
        c[4] = *(uint*)&timestep;
        c[5] = *(uint*)&flowScale;
        c[6] = (uint)radius;
        c[7] = (uint)useInit;
        _cmdList.SetComputeRoot32BitConstants(2, 8, c, 0);
        _cmdList.Dispatch((outW + 15) / 16, (outH + 15) / 16, 1);
    }

    private void WaitGpu()
    {
        if (_fenceValue > 0)
            D3D12ComputeHelper.WaitForFence(_fence, _fenceValue, _fenceEvent);
    }

    public void Reset() => WaitGpu();

    private void ReleasePyramids()
    {
        _luma0Quarter?.Dispose(); _luma0Quarter = null;
        _luma1Quarter?.Dispose(); _luma1Quarter = null;
        _luma0Half?.Dispose(); _luma0Half = null;
        _luma1Half?.Dispose(); _luma1Half = null;
        _flow01Quarter?.Dispose(); _flow01Quarter = null;
        _flow10Quarter?.Dispose(); _flow10Quarter = null;
        _flow01Half?.Dispose(); _flow01Half = null;
        _flow10Half?.Dispose(); _flow10Half = null;
        _allocW = _allocH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { WaitGpu(); } catch { }
        ReleasePyramids();
        _fenceEvent.Dispose();
        _fence.Dispose();
        _cmdList.Dispose();
        _alloc.Dispose();
        _heap.Dispose();
        _synthPso.Dispose();
        _synthRootSig.Dispose();
        _flowPso.Dispose();
        _flowRootSig.Dispose();
        _lumaPso.Dispose();
        _lumaRootSig.Dispose();
    }
}
