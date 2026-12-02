using System.Text;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace QQPlayer.Playback.Interpolation;

/// <summary>
/// Zero-copy ONNX Runtime DirectML RIFE frame interpolator.
/// Packs D3D12 source textures directly into a D3D12 NCHW tensor buffer via HLSL compute shader,
/// executes RIFE on the shared DirectML device &amp; command queue, and unpacks the output tensor
/// back into a D3D12 texture with zero CPU frame copies.
/// Supports both vsmlrt rife_v1 (11-ch, 64-px padded) and rife_v2 (7-ch) models, FP32 and FP16.
/// </summary>
public sealed unsafe class DirectMlRifeInterpolator : IGpuFrameInterpolator
{
    private const string HlslSource = """
        Texture2D<float4> Tex0 : register(t0);
        Texture2D<float4> Tex1 : register(t1);
        ByteAddressBuffer InModelBuf : register(t2);
        SamplerState LinearClamp : register(s0);

        RWByteAddressBuffer OutModelBuf : register(u0);
        RWTexture2D<float4> OutTex : register(u1);

        cbuffer Params : register(b0)
        {
            uint InfW;
            uint InfH;
            uint PadW;
            uint PadH;
            uint OutW;
            uint OutH;
            uint Channels; // 11 (rife_v1) or 7 (rife_v2)
            float Timestep;
        };

        void StoreElem(uint idx, float val, uint isFp16)
        {
            if (isFp16 != 0)
            {
                // Pack 2 fp16 values? Wait: individual thread writes 16-bit is unsafe with R32!
                // Therefore FP16 packing writes pairs along X in PreprocessFp16CS.
                OutModelBuf.Store(idx * 4u, asuint(val));
            }
            else
            {
                OutModelBuf.Store(idx * 4u, asuint(val));
            }
        }

        [numthreads(16, 16, 1)]
        void PreprocessFp32CS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= PadW || dtid.y >= PadH) return;
            uint px = min(dtid.x, InfW - 1u);
            uint py = min(dtid.y, InfH - 1u);
            float2 uv = (float2(px, py) + 0.5f) / float2(InfW, InfH);

            float3 c0 = saturate(Tex0.SampleLevel(LinearClamp, uv, 0).rgb);
            float3 c1 = saturate(Tex1.SampleLevel(LinearClamp, uv, 0).rgb);

            uint plane = PadW * PadH;
            uint p = dtid.y * PadW + dtid.x;

            OutModelBuf.Store((0u * plane + p) * 4u, asuint(c0.r));
            OutModelBuf.Store((1u * plane + p) * 4u, asuint(c0.g));
            OutModelBuf.Store((2u * plane + p) * 4u, asuint(c0.b));
            OutModelBuf.Store((3u * plane + p) * 4u, asuint(c1.r));
            OutModelBuf.Store((4u * plane + p) * 4u, asuint(c1.g));
            OutModelBuf.Store((5u * plane + p) * 4u, asuint(c1.b));
            OutModelBuf.Store((6u * plane + p) * 4u, asuint(Timestep));

            if (Channels >= 11u)
            {
                float mw = 2.0f / max(1.0f, float(PadW - 1u));
                float mh = 2.0f / max(1.0f, float(PadH - 1u));
                float gx = float(dtid.x) * mw - 1.0f;
                float gy = float(dtid.y) * mh - 1.0f;
                OutModelBuf.Store((7u  * plane + p) * 4u, asuint(gx));
                OutModelBuf.Store((8u  * plane + p) * 4u, asuint(gy));
                OutModelBuf.Store((9u  * plane + p) * 4u, asuint(mw));
                OutModelBuf.Store((10u * plane + p) * 4u, asuint(mh));
            }
        }

        // Packed 2 pixels per thread along X so every store is aligned 32-bit (2x fp16)
        [numthreads(16, 16, 1)]
        void PreprocessFp16PairCS(uint3 dtid : SV_DispatchThreadID)
        {
            uint x0 = dtid.x * 2u;
            uint x1 = x0 + 1u;
            uint y = dtid.y;
            if (x0 >= PadW || y >= PadH) return;

            float2 uv0 = (float2(min(x0, InfW - 1u), min(y, InfH - 1u)) + 0.5f) / float2(InfW, InfH);
            float2 uv1 = (float2(min(x1, InfW - 1u), min(y, InfH - 1u)) + 0.5f) / float2(InfW, InfH);
            float3 a0 = saturate(Tex0.SampleLevel(LinearClamp, uv0, 0).rgb);
            float3 a1 = saturate(Tex0.SampleLevel(LinearClamp, uv1, 0).rgb);
            float3 b0 = saturate(Tex1.SampleLevel(LinearClamp, uv0, 0).rgb);
            float3 b1 = saturate(Tex1.SampleLevel(LinearClamp, uv1, 0).rgb);

            uint plane = PadW * PadH;
            uint p0 = y * PadW + x0;
            uint byteOff = p0 * 2u; // 2 bytes per fp16 -> 4 bytes per pair

            uint hT = f32tof16(Timestep);
            uint pairT = hT | (hT << 16);

            OutModelBuf.Store(0u * plane * 2u + byteOff, f32tof16(a0.r) | (f32tof16(a1.r) << 16));
            OutModelBuf.Store(1u * plane * 2u + byteOff, f32tof16(a0.g) | (f32tof16(a1.g) << 16));
            OutModelBuf.Store(2u * plane * 2u + byteOff, f32tof16(a0.b) | (f32tof16(a1.b) << 16));
            OutModelBuf.Store(3u * plane * 2u + byteOff, f32tof16(b0.r) | (f32tof16(b1.r) << 16));
            OutModelBuf.Store(4u * plane * 2u + byteOff, f32tof16(b0.g) | (f32tof16(b1.g) << 16));
            OutModelBuf.Store(5u * plane * 2u + byteOff, f32tof16(b0.b) | (f32tof16(b1.b) << 16));
            OutModelBuf.Store(6u * plane * 2u + byteOff, pairT);

            if (Channels >= 11u)
            {
                float mw = 2.0f / max(1.0f, float(PadW - 1u));
                float mh = 2.0f / max(1.0f, float(PadH - 1u));
                float gx0 = float(x0) * mw - 1.0f;
                float gx1 = float(x1) * mw - 1.0f;
                float gy = float(y) * mh - 1.0f;
                uint hGy = f32tof16(gy);
                uint hMw = f32tof16(mw);
                uint hMh = f32tof16(mh);
                OutModelBuf.Store(7u  * plane * 2u + byteOff, f32tof16(gx0) | (f32tof16(gx1) << 16));
                OutModelBuf.Store(8u  * plane * 2u + byteOff, hGy | (hGy << 16));
                OutModelBuf.Store(9u  * plane * 2u + byteOff, hMw | (hMw << 16));
                OutModelBuf.Store(10u * plane * 2u + byteOff, hMh | (hMh << 16));
            }
        }

        [numthreads(16, 16, 1)]
        void PostprocessFp32CS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= OutW || dtid.y >= OutH) return;
            float sx = (float(dtid.x) + 0.5f) * float(InfW) / float(OutW) - 0.5f;
            float sy = (float(dtid.y) + 0.5f) * float(InfH) / float(OutH) - 0.5f;
            sx = clamp(sx, 0.0f, float(InfW - 1u));
            sy = clamp(sy, 0.0f, float(InfH - 1u));

            uint x0 = (uint)floor(sx);
            uint y0 = (uint)floor(sy);
            uint x1 = min(x0 + 1u, InfW - 1u);
            uint y1 = min(y0 + 1u, InfH - 1u);
            float fx = sx - float(x0);
            float fy = sy - float(y0);

            uint plane = PadW * PadH;
            uint p00 = y0 * PadW + x0;
            uint p10 = y0 * PadW + x1;
            uint p01 = y1 * PadW + x0;
            uint p11 = y1 * PadW + x1;

            float3 rgb;
            [unroll]
            for (uint c = 0; c < 3u; c++)
            {
                uint baseOff = c * plane;
                float v00 = asfloat(InModelBuf.Load((baseOff + p00) * 4u));
                float v10 = asfloat(InModelBuf.Load((baseOff + p10) * 4u));
                float v01 = asfloat(InModelBuf.Load((baseOff + p01) * 4u));
                float v11 = asfloat(InModelBuf.Load((baseOff + p11) * 4u));
                float top = lerp(v00, v10, fx);
                float bot = lerp(v01, v11, fx);
                rgb[c] = saturate(lerp(top, bot, fy));
            }
            OutTex[dtid.xy] = float4(rgb, 1.0f);
        }

        float LoadFp16(uint elemIdx)
        {
            uint word = InModelBuf.Load((elemIdx >> 1u) * 4u);
            uint halfBits = (elemIdx & 1u) != 0 ? (word >> 16) : (word & 0xFFFFu);
            return f16tof32(halfBits);
        }

        [numthreads(16, 16, 1)]
        void PostprocessFp16CS(uint3 dtid : SV_DispatchThreadID)
        {
            if (dtid.x >= OutW || dtid.y >= OutH) return;
            float sx = (float(dtid.x) + 0.5f) * float(InfW) / float(OutW) - 0.5f;
            float sy = (float(dtid.y) + 0.5f) * float(InfH) / float(OutH) - 0.5f;
            sx = clamp(sx, 0.0f, float(InfW - 1u));
            sy = clamp(sy, 0.0f, float(InfH - 1u));

            uint x0 = (uint)floor(sx);
            uint y0 = (uint)floor(sy);
            uint x1 = min(x0 + 1u, InfW - 1u);
            uint y1 = min(y0 + 1u, InfH - 1u);
            float fx = sx - float(x0);
            float fy = sy - float(y0);

            uint plane = PadW * PadH;
            uint p00 = y0 * PadW + x0;
            uint p10 = y0 * PadW + x1;
            uint p01 = y1 * PadW + x0;
            uint p11 = y1 * PadW + x1;

            float3 rgb;
            [unroll]
            for (uint c = 0; c < 3u; c++)
            {
                uint baseOff = c * plane;
                float v00 = LoadFp16(baseOff + p00);
                float v10 = LoadFp16(baseOff + p10);
                float v01 = LoadFp16(baseOff + p01);
                float v11 = LoadFp16(baseOff + p11);
                rgb[c] = saturate(lerp(lerp(v00, v10, fx), lerp(v01, v11, fx), fy));
            }
            OutTex[dtid.xy] = float4(rgb, 1.0f);
        }
        """;

    public string Name { get; }
    public bool IsReady => !_disposed && _session != IntPtr.Zero;
    public int InputChannels { get; }
    public bool IsFloat16Model { get; }

    private readonly IntPtr _env;
    private readonly IntPtr _session;
    private readonly IntPtr _memInfo;
    private readonly IntPtr _ioBinding;
    private readonly byte[] _inputNameUtf8;
    private readonly byte[] _outputNameUtf8;
    private readonly int _inputElemType;
    private readonly int _outputElemType;
    private readonly int _padAlign;

    private readonly ID3D12RootSignature _rootSig;
    private readonly ID3D12PipelineState _preFp32Pso;
    private readonly ID3D12PipelineState _preFp16Pso;
    private readonly ID3D12PipelineState _postFp32Pso;
    private readonly ID3D12PipelineState _postFp16Pso;
    private readonly ID3D12DescriptorHeap _heap;
    private readonly uint _inc;

    private readonly ID3D12CommandAllocator _preAlloc;
    private readonly ID3D12GraphicsCommandList _preCmdList;
    private readonly ID3D12CommandAllocator _postAlloc;
    private readonly ID3D12GraphicsCommandList _postCmdList;
    private readonly ID3D12Fence _fence;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private ulong _fenceValue;

    private int _allocInfW, _allocInfH, _allocPadW, _allocPadH;
    private ID3D12Resource? _inputBuffer;
    private ID3D12Resource? _outputBuffer;
    private IntPtr _dmlInAlloc;
    private IntPtr _dmlOutAlloc;
    private IntPtr _ortInValue;
    private IntPtr _ortOutValue;
    private bool _disposed;

    // Heap slots:
    // 0: Tex0 SRV, 1: Tex1 SRV, 2: InModelBuf SRV (for Postprocess)
    // 3: OutModelBuf UAV (for Preprocess), 4: OutTex UAV (for Postprocess)
    private const uint HeapCount = 5;

    public DirectMlRifeInterpolator(
        ID3D12Device device,
        ID3D12CommandQueue commandQueue,
        IntPtr dmlDevice,
        string onnxModelPath,
        int deviceId = 0)
    {
        if (!File.Exists(onnxModelPath))
            throw new FileNotFoundException("RIFE ONNX model not found.", onnxModelPath);

        DirectMlOrtInterop.EnsureInitialized();
        _env = DirectMlOrtInterop.CreateEnv("QplayerRifeDml");

        var opts = IntPtr.Zero;
        try
        {
            opts = DirectMlOrtInterop.CreateSessionOptions();
            DirectMlOrtInterop.ConfigureDmlSessionOptions(opts, dmlDevice, commandQueue.NativePointer);
            _session = DirectMlOrtInterop.CreateSession(_env, onnxModelPath, opts);
        }
        catch
        {
            DirectMlOrtInterop.ReleaseEnv(_env);
            throw;
        }
        finally
        {
            DirectMlOrtInterop.ReleaseSessionOptions(opts);
        }

        try
        {
            var io = DirectMlOrtInterop.InspectSingleIoSession(_session);
            _inputNameUtf8 = Encoding.UTF8.GetBytes(io.InputName + "\0");
            _outputNameUtf8 = Encoding.UTF8.GetBytes(io.OutputName + "\0");
            _inputElemType = io.InputElemType;
            _outputElemType = io.OutputElemType;
            IsFloat16Model = _inputElemType == DirectMlOrtInterop.OnnxTypeFloat16;

            InputChannels = io.InputShape.Length >= 2 && io.InputShape[1] > 0 ? (int)io.InputShape[1] : 11;
            _padAlign = InputChannels >= 11 ? 64 : 1; // rife_v1 needs >=64 alignment; rife_v2 pads internally
            if (onnxModelPath.Contains("4.25", StringComparison.OrdinalIgnoreCase) &&
                onnxModelPath.Contains("lite", StringComparison.OrdinalIgnoreCase) &&
                InputChannels >= 11)
            {
                _padAlign = 128;
            }

            _memInfo = DirectMlOrtInterop.CreateDmlMemoryInfo(deviceId);
            _ioBinding = DirectMlOrtInterop.CreateIoBinding(_session);

            var pre32Bc = D3D12ComputeHelper.CompileShader(HlslSource, "PreprocessFp32CS", "cs_5_0");
            var pre16Bc = D3D12ComputeHelper.CompileShader(HlslSource, "PreprocessFp16PairCS", "cs_5_0");
            var post32Bc = D3D12ComputeHelper.CompileShader(HlslSource, "PostprocessFp32CS", "cs_5_0");
            var post16Bc = D3D12ComputeHelper.CompileShader(HlslSource, "PostprocessFp16CS", "cs_5_0");

            _rootSig = D3D12ComputeHelper.CreateComputeRootSignature(device, numSrv: 3, numUav: 2, numRoot32BitConstants: 8);
            _preFp32Pso = D3D12ComputeHelper.CreateComputePso(device, _rootSig, pre32Bc);
            _preFp16Pso = D3D12ComputeHelper.CreateComputePso(device, _rootSig, pre16Bc);
            _postFp32Pso = D3D12ComputeHelper.CreateComputePso(device, _rootSig, post32Bc);
            _postFp16Pso = D3D12ComputeHelper.CreateComputePso(device, _rootSig, post16Bc);

            _heap = D3D12ComputeHelper.CreateShaderVisibleSrvUavHeap(device, HeapCount);
            _inc = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);

            _preAlloc = D3D12ComputeHelper.CreateComputeAllocator(device);
            _preCmdList = D3D12ComputeHelper.CreateCommandList(device, _preAlloc);
            _postAlloc = D3D12ComputeHelper.CreateComputeAllocator(device);
            _postCmdList = D3D12ComputeHelper.CreateCommandList(device, _postAlloc);
            _fence = D3D12ComputeHelper.CreateFence(device);

            Name = $"DirectML RIFE ({Path.GetFileNameWithoutExtension(onnxModelPath)}, {InputChannels}ch)";
        }
        catch
        {
            Dispose();
            throw;
        }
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

    private void EnsureIoBuffers(ID3D12Device device, int infW, int infH)
    {
        var padW = _padAlign > 1 ? ((infW + _padAlign - 1) / _padAlign) * _padAlign : infW;
        var padH = _padAlign > 1 ? ((infH + _padAlign - 1) / _padAlign) * _padAlign : infH;
        // FP16 pair store assumes even PadW
        if (IsFloat16Model && (padW & 1) != 0) padW++;

        if (_allocInfW == infW && _allocInfH == infH && _allocPadW == padW && _allocPadH == padH && _inputBuffer != null)
            return;

        WaitGpu();
        ReleaseIoBuffers();

        var inElemBytes = _inputElemType == DirectMlOrtInterop.OnnxTypeFloat16 ? 2UL : 4UL;
        var outElemBytes = _outputElemType == DirectMlOrtInterop.OnnxTypeFloat16 ? 2UL : 4UL;

        var inByteSize = (ulong)InputChannels * (ulong)padW * (ulong)padH * inElemBytes;
        var outByteSize = 3UL * (ulong)padW * (ulong)padH * outElemBytes;

        _inputBuffer = D3D12ComputeHelper.CreateDefaultBuffer(device, inByteSize, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
        _outputBuffer = D3D12ComputeHelper.CreateDefaultBuffer(device, outByteSize, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);

        _dmlInAlloc = DirectMlOrtInterop.CreateGpuAllocationFromD3DResource(_inputBuffer.NativePointer);
        _dmlOutAlloc = DirectMlOrtInterop.CreateGpuAllocationFromD3DResource(_outputBuffer.NativePointer);

        long[] inShape = [1, InputChannels, padH, padW];
        long[] outShape = [1, 3, padH, padW];

        _ortInValue = DirectMlOrtInterop.CreateTensorWithDmlAllocation(_memInfo, _dmlInAlloc, (nuint)inByteSize, inShape, _inputElemType);
        _ortOutValue = DirectMlOrtInterop.CreateTensorWithDmlAllocation(_memInfo, _dmlOutAlloc, (nuint)outByteSize, outShape, _outputElemType);

        DirectMlOrtInterop.ClearBindings(_ioBinding);
        DirectMlOrtInterop.BindInput(_ioBinding, _inputNameUtf8, _ortInValue);
        DirectMlOrtInterop.BindOutput(_ioBinding, _outputNameUtf8, _ortOutValue);

        D3D12ComputeHelper.CreateRawBufferUav(device, _inputBuffer, inByteSize, CpuAt(3));
        D3D12ComputeHelper.CreateRawBufferSrv(device, _outputBuffer, outByteSize, CpuAt(2));

        _allocInfW = infW;
        _allocInfH = infH;
        _allocPadW = padW;
        _allocPadH = padH;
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
        if (!IsReady || width <= 0 || height <= 0) return false;

        // Wait for any previous frame using the same allocators/buffers
        WaitGpu();

        var scale = Math.Clamp(inferenceScale, 0.25f, 1.0f);
        var infW = Math.Max(64, ((int)MathF.Round(width * scale)) & ~1);
        var infH = Math.Max(64, ((int)MathF.Round(height * scale)) & ~1);

        EnsureIoBuffers(device, infW, infH);

        var srcFmt = frame0.Description.Format;
        var outFmt = outputTexture.Description.Format;
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame0, srcFmt, CpuAt(0));
        D3D12ComputeHelper.CreateTexture2DSrv(device, frame1, srcFmt, CpuAt(1));
        D3D12ComputeHelper.CreateTexture2DUav(device, outputTexture, outFmt, CpuAt(4));

        // 1. Pack source textures into DirectML NCHW tensor buffer on GPU
        _preAlloc.Reset();
        _preCmdList.Reset(_preAlloc, IsFloat16Model ? _preFp16Pso : _preFp32Pso);
        _preCmdList.SetDescriptorHeaps(1, [_heap]);
        _preCmdList.SetComputeRootSignature(_rootSig);
        _preCmdList.SetComputeRootDescriptorTable(0, GpuAt(0));
        _preCmdList.SetComputeRootDescriptorTable(1, GpuAt(3));
        SetConstants(_preCmdList, (uint)infW, (uint)infH, (uint)_allocPadW, (uint)_allocPadH, (uint)width, (uint)height, (uint)InputChannels, timestep);

        if (IsFloat16Model)
            _preCmdList.Dispatch(((uint)_allocPadW / 2 + 15) / 16, ((uint)_allocPadH + 15) / 16, 1);
        else
            _preCmdList.Dispatch(((uint)_allocPadW + 15) / 16, ((uint)_allocPadH + 15) / 16, 1);

        D3D12ComputeHelper.UavBarrier(_preCmdList, _inputBuffer!);
        _preCmdList.Close();
        commandQueue.ExecuteCommandLists(1, [_preCmdList]);

        // 2. Run RIFE via DirectML on the exact same D3D12 command queue (zero-copy)
        DirectMlOrtInterop.RunWithBinding(_session, _ioBinding);

        // 3. Unpack & crop/upscale DirectML output tensor into D3D12 RGBA texture
        _postAlloc.Reset();
        _postCmdList.Reset(_postAlloc, _outputElemType == DirectMlOrtInterop.OnnxTypeFloat16 ? _postFp16Pso : _postFp32Pso);
        _postCmdList.SetDescriptorHeaps(1, [_heap]);
        _postCmdList.SetComputeRootSignature(_rootSig);
        _postCmdList.SetComputeRootDescriptorTable(0, GpuAt(0));
        _postCmdList.SetComputeRootDescriptorTable(1, GpuAt(3));
        SetConstants(_postCmdList, (uint)infW, (uint)infH, (uint)_allocPadW, (uint)_allocPadH, (uint)width, (uint)height, (uint)InputChannels, timestep);

        D3D12ComputeHelper.Transition(_postCmdList, _outputBuffer!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
        _postCmdList.Dispatch(((uint)width + 15) / 16, ((uint)height + 15) / 16, 1);
        D3D12ComputeHelper.UavBarrier(_postCmdList, outputTexture);
        D3D12ComputeHelper.Transition(_postCmdList, _outputBuffer!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);

        _postCmdList.Close();
        commandQueue.ExecuteCommandLists(1, [_postCmdList]);

        _fenceValue++;
        commandQueue.Signal(_fence, _fenceValue).CheckError();
        return true;
    }

    private static void SetConstants(
        ID3D12GraphicsCommandList cmdList,
        uint infW, uint infH, uint padW, uint padH, uint outW, uint outH, uint channels, float timestep)
    {
        var c = stackalloc uint[8];
        c[0] = infW;
        c[1] = infH;
        c[2] = padW;
        c[3] = padH;
        c[4] = outW;
        c[5] = outH;
        c[6] = channels;
        c[7] = *(uint*)&timestep;
        cmdList.SetComputeRoot32BitConstants(2, 8, c, 0);
    }

    private void WaitGpu()
    {
        if (_fenceValue > 0 && _fence != null)
            D3D12ComputeHelper.WaitForFence(_fence, _fenceValue, _fenceEvent);
    }

    public void Reset() => WaitGpu();

    private void ReleaseIoBuffers()
    {
        if (_ioBinding != IntPtr.Zero)
            DirectMlOrtInterop.ClearBindings(_ioBinding);
        DirectMlOrtInterop.ReleaseValue(_ortInValue); _ortInValue = IntPtr.Zero;
        DirectMlOrtInterop.ReleaseValue(_ortOutValue); _ortOutValue = IntPtr.Zero;
        DirectMlOrtInterop.FreeGpuAllocation(_dmlInAlloc); _dmlInAlloc = IntPtr.Zero;
        DirectMlOrtInterop.FreeGpuAllocation(_dmlOutAlloc); _dmlOutAlloc = IntPtr.Zero;
        _inputBuffer?.Dispose(); _inputBuffer = null;
        _outputBuffer?.Dispose(); _outputBuffer = null;
        _allocInfW = _allocInfH = _allocPadW = _allocPadH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { WaitGpu(); } catch { }
        ReleaseIoBuffers();
        DirectMlOrtInterop.ReleaseIoBinding(_ioBinding);
        DirectMlOrtInterop.ReleaseMemoryInfo(_memInfo);
        DirectMlOrtInterop.ReleaseSession(_session);
        DirectMlOrtInterop.ReleaseEnv(_env);

        _fenceEvent.Dispose();
        _fence?.Dispose();
        _postCmdList?.Dispose();
        _postAlloc?.Dispose();
        _preCmdList?.Dispose();
        _preAlloc?.Dispose();
        _heap?.Dispose();
        _postFp16Pso?.Dispose();
        _postFp32Pso?.Dispose();
        _preFp16Pso?.Dispose();
        _preFp32Pso?.Dispose();
        _rootSig?.Dispose();
    }
}
