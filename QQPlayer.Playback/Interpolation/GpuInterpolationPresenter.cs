using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static Vortice.Direct3D11.D3D11;
using static Vortice.Direct3D12.D3D12;
using static Vortice.DXGI.DXGI;

namespace QQPlayer.Playback.Interpolation;

public enum GpuInterpBackendKind
{
    OpticalFlow = 3,
    DirectMlRife = 4
}

public readonly record struct PresenterTelemetry(
    bool IsActive,
    string ActiveBackendName,
    double MeasuredOutputFps,
    double AvgInferenceMs,
    float InferenceScale,
    int SceneCutCount,
    string? LastError,
    long CapturedFrames = 0,
    long PresentedFrames = 0);

/// <summary>
/// Zero-copy GPU post-processing frame interpolation presenter:
/// Captures mpv's HWND surface via Windows.Graphics.Capture in VRAM, transfers via
/// shared NT-handle textures + unidirectional shared D3D11/D3D12 fences to D3D12/DirectML on the same adapter,
/// executes RIFE (DirectML) or Bidirectional Optical Flow (HLSL) purely in GPU memory,
/// and presents via a FlipDiscard Waitable SwapChain onto the presenter HWND.
/// </summary>
public sealed unsafe class GpuInterpolationPresenter : IDisposable
{
    private const int RingSlots = 4;

    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const string BlitHlsl = """
        Texture2D<float4> SrcTex : register(t0);
        SamplerState LinearClamp : register(s0);

        struct VSOut
        {
            float4 Pos : SV_POSITION;
            float2 Uv  : TEXCOORD0;
        };

        VSOut BlitVS(uint vid : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((vid << 1) & 2, vid & 2);
            o.Uv = uv;
            o.Pos = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, 0.0f, 1.0f);
            return o;
        }

        float4 BlitPS(VSOut i) : SV_TARGET
        {
            return float4(SrcTex.SampleLevel(LinearClamp, i.Uv, 0).rgb, 1.0f);
        }
        """;

    private sealed class RingBufferSet : IDisposable
    {
        public readonly int Width;
        public readonly int Height;
        public readonly ID3D12Resource[] D3d12 = new ID3D12Resource[RingSlots];
        public readonly ID3D11Texture2D[] D3d11 = new ID3D11Texture2D[RingSlots];
        public readonly IntPtr[] Handles = new IntPtr[RingSlots];
        public readonly ulong[] ReleaseFence = new ulong[RingSlots];
        private bool _disposed;

        public RingBufferSet(ID3D12Device d3d12, ID3D11Device5 d3d11, int width, int height)
        {
            Width = width;
            Height = height;
            try
            {
                for (var i = 0; i < RingSlots; i++)
                {
                    var tex12 = D3D12ComputeHelper.CreateTexture2D(
                        d3d12,
                        Format.B8G8R8A8_UNorm,
                        width,
                        height,
                        ResourceFlags.AllowRenderTarget | ResourceFlags.AllowSimultaneousAccess,
                        ResourceStates.Common,
                        HeapFlags.Shared);
                    var handle = d3d12.CreateSharedHandle(tex12, null, null!);
                    var tex11 = d3d11.OpenSharedResource1<ID3D11Texture2D>(handle);

                    D3d12[i] = tex12;
                    D3d11[i] = tex11;
                    Handles[i] = handle;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = 0; i < RingSlots; i++)
            {
                try { D3d11[i]?.Dispose(); } catch { }
                try { D3d12[i]?.Dispose(); } catch { }
                if (Handles[i] != IntPtr.Zero)
                {
                    CloseHandle(Handles[i]);
                    Handles[i] = IntPtr.Zero;
                }
            }
        }
    }

    private readonly ILogger? _logger;
    private readonly object _controlLock = new();
    private readonly object _stateGate = new();
    private readonly object _ringLock = new();
    private readonly object _d3d11Lock = new();
    private readonly object _captureGate = new();

    private readonly AutoResetEvent _controlEvent = new(false);
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly ManualResetEventSlim _sessionStopEvent = new(false);

    // Desired session configuration (written non-blockingly from UI/API thread)
    private bool _desiredActive;
    private bool _desiredCaptureIsMonitor;
    private bool _captureIsMonitor;
    private bool _disposing;
    private long _sessionGen;
    private IntPtr _desiredMpvHwnd;
    private IntPtr _desiredPresenterHwnd;
    private GpuInterpBackendKind _requestedBackend = GpuInterpBackendKind.OpticalFlow;
    private string _targetMode = "2x";
    private string? _onnxModelPath;
    private double _sourceFpsHint = 24.0;
    private double _displayFpsHint = 60.0;
    private volatile bool _paused;
    private volatile int _desiredSwapW = 1280;
    private volatile int _desiredSwapH = 720;
    private Thread? _workerThread;

    // GPU core devices (owned by worker thread)
    private IDXGIFactory4? _dxgiFactory;
    private ID3D11Device? _d3d11Device;
    private ID3D11Device5? _d3d11Device5;
    private ID3D11DeviceContext? _d3d11Context;
    private ID3D11DeviceContext4? _d3d11Context4;
    private ID3D12Device? _d3d12Device;
    private ID3D12CommandQueue? _d3d12Queue;
    private IntPtr _dmlDevice;
    private IDirect3DDevice? _winrtD3dDevice;

    // Unidirectional shared D3D11 <-> D3D12 fences (never share or mix fence counters!)
    private ID3D12Fence? _d3d11ToD3d12Fence12;
    private ID3D11Fence? _d3d11ToD3d12Fence11;
    private IntPtr _d3d11ToD3d12Handle;
    private long _d3d11ToD3d12Seq;

    private ID3D12Fence? _d3d12ToD3d11Fence12;
    private ID3D11Fence? _d3d12ToD3d11Fence11;
    private IntPtr _d3d12ToD3d11Handle;
    private ulong _d3d12ToD3d11Seq;

    // Ring buffer management
    private RingBufferSet? _activeRing;
    private readonly Queue<RingBufferSet> _retiredRings = new();
    private int _writeCursor;
    private int _framePoolW;
    private int _framePoolH;

    // Frame pair state (protected by _stateGate)
    private RingBufferSet? _pairRing;
    private int _slot0 = -1, _slot1 = -1;
    private long _ts0Ticks, _ts1Ticks;
    private double _dtSrcSec = 1.0 / 24.0;
    private bool _isSceneCut;
    private RingBufferSet? _pendingIncomingRing;
    private int _pendingIncomingSlot = -1;
    private int _inFlightIncomingSlot = -1;
    private long _pendingIncomingTicks;
    private ulong _pendingIncomingFence;
    private volatile bool _resetRequested;

    // WGC session
    private GraphicsCaptureItem? _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private long _captureExceptions;

    // SwapChain & Blit pipeline (owned by worker thread)
    private IDXGISwapChain3? _swapChain;
    private IntPtr _waitableSwapChainObj;
    private ID3D12DescriptorHeap? _rtvHeap;
    private uint _rtvInc;
    private readonly ID3D12Resource?[] _backBuffers = new ID3D12Resource?[3];
    private ID3D12DescriptorHeap? _blitSrvHeap;
    private ID3D12RootSignature? _blitRootSig;
    private ID3D12PipelineState? _blitPso;
    private ID3D12CommandAllocator? _blitAlloc;
    private ID3D12GraphicsCommandList? _blitCmdList;
    private ID3D12Fence? _renderFence;
    private AutoResetEvent? _renderFenceEvent;
    private ulong _renderFenceVal;
    private ID3D12Resource? _interpOutTex;
    private int _interpOutW, _interpOutH;
    private int _swapW, _swapH;
    private IntPtr _swapHwnd;

    // Backends
    private GpuSceneDetector? _sceneDetector;
    private HlslOpticalFlowInterpolator? _opticalFlow;
    private DirectMlRifeInterpolator? _rifeDml;
    private string? _loadedRifeModelPath;

    // Telemetry & output state
    private volatile bool _isRunning;
    private volatile bool _outputReady;
    private double _measuredOutFps;
    private double _avgInferMs;
    private float _inferScale = 1.0f;
    private int _sceneCutCount;
    private long _capturedFrames;
    private long _presentedFrames;
    private string? _lastError;
    private string _activeBackendName = "未启动";
    private bool _disposed;

    /// <summary>
    /// Fires true once the first real captured frame has been presented to the SwapChain,
    /// and false when stopped or failed. Prevents covering mpv with a blank presenter HWND.
    /// </summary>
    public event Action<bool>? OutputReadyChanged;

    public GpuInterpolationPresenter(ILogger? logger = null)
    {
        _logger = logger;
    }

    public bool IsActive => _isRunning;
    public bool IsOutputReady => _outputReady;

    public PresenterTelemetry GetTelemetry() => new(
        _isRunning,
        _activeBackendName,
        _measuredOutFps,
        _avgInferMs,
        _inferScale,
        _sceneCutCount,
        _lastError,
        Interlocked.Read(ref _capturedFrames),
        Interlocked.Read(ref _presentedFrames));

    public void Configure(
        GpuInterpBackendKind backend,
        string targetMode,
        string? onnxModelPath,
        double sourceFpsHint,
        double displayFpsHint)
    {
        lock (_controlLock)
        {
            _requestedBackend = backend;
            _targetMode = string.IsNullOrWhiteSpace(targetMode) ? "2x" : targetMode.Trim().ToLowerInvariant();
            _onnxModelPath = onnxModelPath;
            if (sourceFpsHint > 1.0 && double.IsFinite(sourceFpsHint))
                _sourceFpsHint = sourceFpsHint;
            if (displayFpsHint > 10.0 && double.IsFinite(displayFpsHint))
                _displayFpsHint = displayFpsHint;
        }
        _wakeEvent.Set();
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        _wakeEvent.Set();
    }

    public void ResetFrameHistory()
    {
        _resetRequested = true;
        _inferScale = 1.0f;
        _avgInferMs = 0;
        _wakeEvent.Set();
    }

    public void ResizePresenter(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        _desiredSwapW = width;
        _desiredSwapH = height;
        _wakeEvent.Set();
    }

    /// <summary>
    /// Non-blocking start/reconfigure. Actual DXGI/WGC bring-up runs on the dedicated worker thread
    /// so the UI message pump stays responsive and SwapChain creation never deadlocks.
    /// </summary>
    public bool Start(IntPtr mpvHwnd, IntPtr presenterHwnd, int width, int height)
        => StartCore(mpvHwnd, presenterHwnd, width, height, isMonitor: false);

    internal bool StartForMonitor(IntPtr hMonitor, IntPtr presenterHwnd, int width, int height)
        => StartCore(hMonitor, presenterHwnd, width, height, isMonitor: true);

    private bool StartCore(IntPtr captureTarget, IntPtr presenterHwnd, int width, int height, bool isMonitor)
    {
        lock (_controlLock)
        {
            if (_disposed || _disposing || captureTarget == IntPtr.Zero || presenterHwnd == IntPtr.Zero)
                return false;

            _desiredSwapW = Math.Max(64, width);
            _desiredSwapH = Math.Max(64, height);

            if (_desiredActive && _desiredMpvHwnd == captureTarget && _desiredPresenterHwnd == presenterHwnd && _desiredCaptureIsMonitor == isMonitor)
            {
                _wakeEvent.Set();
                return true;
            }

            _desiredMpvHwnd = captureTarget;
            _desiredPresenterHwnd = presenterHwnd;
            _desiredCaptureIsMonitor = isMonitor;
            _desiredActive = true;
            _sessionGen++;
            _lastError = null;
            _inferScale = 1.0f;
            _avgInferMs = 0;
            _measuredOutFps = 0;
            _sceneCutCount = 0;
            _isRunning = true;

            EnsureWorkerStartedLocked();
            _sessionStopEvent.Set();
            _controlEvent.Set();
            _wakeEvent.Set();
            return true;
        }
    }

    /// <summary>
    /// Non-blocking stop. Signals worker thread to stop capture/render without joining on UI thread.
    /// </summary>
    public void Stop()
    {
        bool notifyHide;
        lock (_controlLock)
        {
            _desiredActive = false;
            _sessionGen++;
            _isRunning = false;
            notifyHide = _outputReady;
            _outputReady = false;
            _sessionStopEvent.Set();
            _controlEvent.Set();
            _wakeEvent.Set();
        }
        if (notifyHide)
            NotifyOutputReady(false);
    }

    private void EnsureWorkerStartedLocked()
    {
        if (_workerThread is { IsAlive: true }) return;
        _workerThread = new Thread(WorkerMain)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "Qplayer-GpuInterpPresenter"
        };
        _workerThread.Start();
    }

    private void NotifyOutputReady(bool ready)
    {
        try { OutputReadyChanged?.Invoke(ready); }
        catch (Exception ex) { _logger?.LogWarning(ex, "OutputReadyChanged subscriber threw"); }
    }

    private void SetOutputReady(bool ready)
    {
        if (_outputReady == ready) return;
        _outputReady = ready;
        NotifyOutputReady(ready);
    }

    private void WorkerMain()
    {
        while (true)
        {
            bool active;
            long myGen;
            IntPtr mpvHwnd, presenterHwnd;
            int initW, initH;
            GpuInterpBackendKind reqBackend;
            string reqMode;

            bool isMonitor;
            lock (_controlLock)
            {
                if (_disposing) break;
                active = _desiredActive;
                myGen = _sessionGen;
                mpvHwnd = _desiredMpvHwnd;
                presenterHwnd = _desiredPresenterHwnd;
                isMonitor = _desiredCaptureIsMonitor;
                initW = _desiredSwapW;
                initH = _desiredSwapH;
                reqBackend = _requestedBackend;
                reqMode = _targetMode;
            }

            if (!active || mpvHwnd == IntPtr.Zero || presenterHwnd == IntPtr.Zero)
            {
                _activeBackendName = "已停止";
                _controlEvent.WaitOne(200);
                continue;
            }

            try
            {
                Interlocked.Exchange(ref _capturedFrames, 0);
                Interlocked.Exchange(ref _presentedFrames, 0);
                Interlocked.Exchange(ref _captureExceptions, 0);
                SetOutputReady(false);

                EnsureDevices();
                _captureIsMonitor = isMonitor;
                EnsureCaptureStarted(mpvHwnd, isMonitor);
                EnsureSwapChain(presenterHwnd, initW, initH);

                _sessionStopEvent.Reset();
                _isRunning = true;
                _logger?.LogInformation("GPU interpolation presenter started ({Backend}, mode={Mode})", reqBackend, reqMode);

                RunSessionLoop(myGen);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _logger?.LogError(ex, "GPU interpolation presenter session failed");
                lock (_controlLock)
                {
                    if (_sessionGen == myGen)
                        _desiredActive = false;
                }
            }
            finally
            {
                SetOutputReady(false);
                StopCapture();
                ReleaseSwapChain();
                ClearPairState();
                DrainRetiredRings(waitIdle: true);

                lock (_controlLock)
                {
                    if (_sessionGen == myGen || !_desiredActive)
                        _isRunning = false;
                }
            }
        }
    }

    internal static int SelectFrameKind(bool hasPrevFrame, bool paused, bool isSceneCut, float phase)
    {
        if (!hasPrevFrame || paused || isSceneCut || phase >= 0.95f)
            return 1; // tex1 (end of interval)
        if (phase <= 0.05f)
            return 0; // tex0 (start of interval, keeps motion strictly monotonic)
        return 2; // interpolate between tex0 and tex1
    }

    private void RunSessionLoop(long myGen)
    {
        var freq = (double)Stopwatch.Frequency;
        var fpsWindowStart = Stopwatch.GetTimestamp();
        var fpsFrames = 0;
        var inferAccumMs = 0.0;
        var inferSamples = 0;
        var sessionStartTicks = Stopwatch.GetTimestamp();
        var warnedNoCapture = false;
        long nextPresentTicks = 0;

        while (true)
        {
            lock (_controlLock)
            {
                if (_disposing || !_desiredActive || _sessionGen != myGen)
                    break;
            }

            if (_desiredSwapW != _swapW || _desiredSwapH != _swapH)
            {
                EnsureSwapChain(_swapHwnd, _desiredSwapW, _desiredSwapH);
            }

            DrainRetiredRings(waitIdle: true);

            if (_resetRequested)
            {
                _resetRequested = false;
                ClearPairState();
                _dtSrcSec = 1.0 / Math.Clamp(_sourceFpsHint, 10.0, 120.0);
                nextPresentTicks = 0;
            }

            // 1. Consume newly captured WGC frame if available
            RingBufferSet? incRing = null;
            int incSlot = -1;
            long incTicks = 0;
            ulong incFence = 0;
            lock (_stateGate)
            {
                if (_pendingIncomingSlot >= 0 && _pendingIncomingRing != null)
                {
                    incRing = _pendingIncomingRing;
                    incSlot = _pendingIncomingSlot;
                    incTicks = _pendingIncomingTicks;
                    incFence = _pendingIncomingFence;
                    _pendingIncomingSlot = -1;
                    _pendingIncomingRing = null;
                    _inFlightIncomingSlot = incSlot;
                }
            }

            try
            {
                if (incRing != null && incSlot >= 0 && incRing.D3d12[incSlot] is { } incTex)
                {
                    _d3d12Queue!.Wait(_d3d11ToD3d12Fence12!, incFence).CheckError();

                    RingBufferSet? prevRingSnap;
                    int prevSlotSnap;
                    long prevTicksSnap;
                    lock (_stateGate)
                    {
                        prevRingSnap = _pairRing;
                        prevSlotSnap = _slot1;
                        prevTicksSnap = _ts1Ticks;
                    }

                    var baseDtSec = 1.0 / Math.Clamp(_sourceFpsHint, 10.0, 120.0);
                    if (prevRingSnap != incRing || prevSlotSnap < 0)
                    {
                        lock (_stateGate)
                        {
                            if (incRing == _activeRing)
                            {
                                _pairRing = incRing;
                                _slot0 = -1;
                                _slot1 = incSlot;
                                _ts1Ticks = incTicks;
                                _dtSrcSec = baseDtSec;
                                _isSceneCut = false;
                            }
                        }
                    }
                    else
                    {
                        var prevTex = incRing.D3d12[prevSlotSnap]!;
                        var diff = _sceneDetector!.Evaluate(_d3d12Device!, _d3d12Queue!, prevTex, incTex, Format.B8G8R8A8_UNorm);
                        if (!diff.IsDuplicate)
                        {
                            lock (_stateGate)
                            {
                                if (incRing == _activeRing)
                                {
                                    // Smooth frame-arrival PLL absorbs DWM/WGC 3:2 pulldown jitter
                                    var expectedTicks = prevTicksSnap + (long)(_dtSrcSec * freq);
                                    var errTicks = incTicks - expectedTicks;
                                    long smoothT1;
                                    double smoothDt;
                                    if (Math.Abs(errTicks) < _dtSrcSec * freq * 0.65)
                                    {
                                        smoothT1 = expectedTicks + (long)(errTicks * 0.25);
                                        var rawDt = (incTicks - prevTicksSnap) / freq;
                                        smoothDt = (rawDt > baseDtSec * 0.5 && rawDt < baseDtSec * 2.0)
                                            ? _dtSrcSec * 0.92 + rawDt * 0.08
                                            : _dtSrcSec;
                                    }
                                    else
                                    {
                                        smoothT1 = incTicks;
                                        smoothDt = baseDtSec;
                                    }

                                    _pairRing = incRing;
                                    _slot0 = prevSlotSnap;
                                    _ts0Ticks = prevTicksSnap;
                                    _slot1 = incSlot;
                                    _ts1Ticks = smoothT1;
                                    _dtSrcSec = smoothDt;
                                    _isSceneCut = diff.IsSceneCut;
                                    if (_isSceneCut) _sceneCutCount++;
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (incSlot >= 0)
                {
                    lock (_stateGate)
                    {
                        _inFlightIncomingSlot = -1;
                    }
                }
            }

            RingBufferSet? activeRing;
            int s0, s1;
            long t1;
            bool cut;
            double dtSrc;
            lock (_stateGate)
            {
                activeRing = _pairRing;
                s0 = _slot0;
                s1 = _slot1;
                t1 = _ts1Ticks;
                cut = _isSceneCut;
                dtSrc = _dtSrcSec;
            }

            if (activeRing == null || s1 < 0)
            {
                if (!warnedNoCapture && (Stopwatch.GetTimestamp() - sessionStartTicks) / freq > 3.0)
                {
                    warnedNoCapture = true;
                    var msg = $"WGC 3秒内未捕获到画面帧 (captures={Interlocked.Read(ref _capturedFrames)}, err={_lastError ?? "none"})";
                    _lastError ??= msg;
                    _logger?.LogWarning("{Msg}", msg);
                }
                _wakeEvent.WaitOne(8);
                continue;
            }

            var tex1 = activeRing.D3d12[s1];
            var tex0 = s0 >= 0 ? activeRing.D3d12[s0] : null;
            var frameW = activeRing.Width;
            var frameH = activeRing.Height;

            var targetFps = ResolveTargetFps();
            var frameBudgetMs = 1000.0 / Math.Max(24.0, targetFps);

            var now = Stopwatch.GetTimestamp();
            var phase = dtSrc > 1e-4 ? (float)((now - t1) / freq / dtSrc) : 1.0f;
            phase = Math.Clamp(phase, 0.0f, 1.0f);

            var frameKind = SelectFrameKind(tex0 != null, _paused, cut, phase);
            ID3D12Resource presentSource;
            if (frameKind == 0)
            {
                ResolveActiveBackendLabel();
                presentSource = tex0!;
            }
            else if (frameKind == 1)
            {
                ResolveActiveBackendLabel();
                presentSource = tex1;
            }
            else
            {
                var backend = ResolveActiveInterpolator();
                EnsureInterpOutTexture(frameW, frameH);

                var effScale = _inferScale;
                if (backend is DirectMlRifeInterpolator)
                {
                    var maxRifeScale = Math.Min(1.0f, 1280f / Math.Max(1, Math.Max(frameW, frameH)));
                    effScale = Math.Min(effScale, maxRifeScale);
                }

                var tInferStart = Stopwatch.GetTimestamp();
                var ok = backend.Interpolate(
                    _d3d12Device!,
                    _d3d12Queue!,
                    tex0!,
                    tex1,
                    frameW,
                    frameH,
                    phase,
                    _interpOutTex!,
                    effScale);
                var inferMs = (Stopwatch.GetTimestamp() - tInferStart) * 1000.0 / freq;

                if (ok)
                {
                    presentSource = _interpOutTex!;
                    inferAccumMs += inferMs;
                    inferSamples++;
                    if (inferSamples >= 6)
                    {
                        _avgInferMs = inferAccumMs / inferSamples;
                        inferAccumMs = 0;
                        inferSamples = 0;
                        // Dynamic resolution scaling to keep frame pacing fluid
                        if (_avgInferMs > frameBudgetMs * 0.92 && _inferScale > 0.51f)
                            _inferScale = _inferScale > 0.8f ? 0.75f : 0.5f;
                    }
                }
                else
                {
                    presentSource = phase < 0.5f ? tex0! : tex1;
                }
            }

            BlitAndPresent(presentSource);

            var relVal = ++_d3d12ToD3d11Seq;
            _d3d12Queue!.Signal(_d3d12ToD3d11Fence12!, relVal).CheckError();
            if (s0 >= 0) activeRing.ReleaseFence[s0] = relVal;
            activeRing.ReleaseFence[s1] = relVal;

            var renderVal = ++_renderFenceVal;
            _d3d12Queue.Signal(_renderFence!, renderVal).CheckError();

            var presented = Interlocked.Increment(ref _presentedFrames);
            if (presented == 1)
            {
                _logger?.LogInformation("GPU interpolation first frame presented to SwapChain ({W}x{H})", _swapW, _swapH);
                SetOutputReady(true);
            }

            fpsFrames++;
            var fpsNow = Stopwatch.GetTimestamp();
            var fpsElapsed = (fpsNow - fpsWindowStart) / freq;
            if (fpsElapsed >= 0.5)
            {
                _measuredOutFps = fpsFrames / fpsElapsed;
                fpsFrames = 0;
                fpsWindowStart = fpsNow;
            }

            // VSync Present(1) handles display-rate targets; sub-refresh targets use monotonic cadence not woken by WGC arrivals
            var dispFps = _displayFpsHint > 24.0 ? _displayFpsHint : 60.0;
            if (targetFps < dispFps - 2.0)
            {
                var frameTargetTicks = (long)(freq / Math.Max(24.0, targetFps));
                if (nextPresentTicks == 0 || now - nextPresentTicks > frameTargetTicks * 2)
                    nextPresentTicks = now + frameTargetTicks;
                else
                    nextPresentTicks += frameTargetTicks;

                var remainMs = (nextPresentTicks - Stopwatch.GetTimestamp()) * 1000.0 / freq;
                if (remainMs > 1.5)
                    _sessionStopEvent.Wait((int)Math.Min(25, remainMs - 0.5));
            }
            else
            {
                nextPresentTicks = 0;
            }
        }
    }

    private void ClearPairState()
    {
        lock (_stateGate)
        {
            _pairRing = null;
            _slot0 = -1;
            _slot1 = -1;
            _pendingIncomingSlot = -1;
            _inFlightIncomingSlot = -1;
            _pendingIncomingRing = null;
            _isSceneCut = false;
        }
    }

    private void EnsureDevices()
    {
        if (_d3d12Device != null && _d3d11Device != null) return;

        _dxgiFactory = CreateDXGIFactory2<IDXGIFactory4>(false);

        _dxgiFactory.EnumAdapters1(0, out var adapter).CheckError();
        using (adapter)
        {
            _d3d12Device = D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);
            _d3d12Queue = _d3d12Device.CreateCommandQueue(CommandListType.Direct, CommandQueuePriority.High, CommandQueueFlags.None, 0);
            _dmlDevice = DirectMlOrtInterop.CreateDmlDevice(_d3d12Device.NativePointer);

            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
            D3D11CreateDevice(
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _d3d11Device,
                out _d3d11Context).CheckError();

            _d3d11Device5 = _d3d11Device!.QueryInterface<ID3D11Device5>();
            _d3d11Context4 = _d3d11Context!.QueryInterface<ID3D11DeviceContext4>();
            try
            {
                using var mt = _d3d11Device.QueryInterface<ID3D11Multithread>();
                mt.SetMultithreadProtected(true);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "ID3D11Multithread.SetMultithreadProtected failed");
            }

            using var dxgiDev = _d3d11Device.QueryInterface<IDXGIDevice>();
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDev.NativePointer, out var winrtPtr);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            try
            {
                _winrtD3dDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(winrtPtr);
            }
            finally
            {
                Marshal.Release(winrtPtr);
            }

            // Two independent unidirectional fences between D3D11 and D3D12
            _d3d11ToD3d12Fence12 = _d3d12Device.CreateFence(0, Vortice.Direct3D12.FenceFlags.Shared);
            _d3d11ToD3d12Handle = _d3d12Device.CreateSharedHandle(_d3d11ToD3d12Fence12, null, null!);
            _d3d11ToD3d12Fence11 = _d3d11Device5.OpenSharedFence(_d3d11ToD3d12Handle);

            _d3d12ToD3d11Fence12 = _d3d12Device.CreateFence(0, Vortice.Direct3D12.FenceFlags.Shared);
            _d3d12ToD3d11Handle = _d3d12Device.CreateSharedHandle(_d3d12ToD3d11Fence12, null, null!);
            _d3d12ToD3d11Fence11 = _d3d11Device5.OpenSharedFence(_d3d12ToD3d11Handle);

            InitBlitPipeline(_d3d12Device);
            _sceneDetector = new GpuSceneDetector(_d3d12Device);
            _opticalFlow = new HlslOpticalFlowInterpolator(_d3d12Device);
        }
    }

    private void InitBlitPipeline(ID3D12Device device)
    {
        var vsBc = D3D12ComputeHelper.CompileShader(BlitHlsl, "BlitVS", "vs_5_0");
        var psBc = D3D12ComputeHelper.CompileShader(BlitHlsl, "BlitPS", "ps_5_0");

        var srvRange = new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0);
        var rootParam = new RootParameter(new RootDescriptorTable(srvRange), ShaderVisibility.Pixel);
        var sampler = new StaticSamplerDescription(
            0, Vortice.Direct3D12.Filter.MinMagMipLinear,
            Vortice.Direct3D12.TextureAddressMode.Clamp,
            Vortice.Direct3D12.TextureAddressMode.Clamp,
            Vortice.Direct3D12.TextureAddressMode.Clamp,
            0f, 1, Vortice.Direct3D12.ComparisonFunction.Never,
            StaticBorderColor.OpaqueBlack, 0f, float.MaxValue,
            ShaderVisibility.Pixel, 0);
        var rsDesc = new RootSignatureDescription(RootSignatureFlags.AllowInputAssemblerInputLayout, [rootParam], [sampler]);
        _blitRootSig = device.CreateRootSignature(rsDesc, RootSignatureVersion.Version10);

        var psoDesc = new GraphicsPipelineStateDescription
        {
            RootSignature = _blitRootSig,
            VertexShader = vsBc,
            PixelShader = psBc,
            BlendState = Vortice.Direct3D12.BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = Vortice.Direct3D12.RasterizerDescription.CullNone,
            DepthStencilState = Vortice.Direct3D12.DepthStencilDescription.None,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [Format.B8G8R8A8_UNorm],
            SampleDescription = new SampleDescription(1, 0)
        };
        _blitPso = device.CreateGraphicsPipelineState(psoDesc);

        var rtvDesc = new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 3, DescriptorHeapFlags.None, 0);
        _rtvHeap = device.CreateDescriptorHeap(rtvDesc);
        _rtvInc = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);

        _blitSrvHeap = D3D12ComputeHelper.CreateShaderVisibleSrvUavHeap(device, 2);
        _blitAlloc = D3D12ComputeHelper.CreateComputeAllocator(device, CommandListType.Direct);
        _blitCmdList = D3D12ComputeHelper.CreateCommandList(device, _blitAlloc, CommandListType.Direct);
        _renderFence = D3D12ComputeHelper.CreateFence(device);
        _renderFenceEvent = new AutoResetEvent(false);
    }

    private void EnsureCaptureStarted(IntPtr targetHandle, bool isMonitor)
    {
        lock (_captureGate)
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            var iid = IID_IGraphicsCaptureItem;
            var itemPtr = isMonitor
                ? interop.CreateForMonitor(targetHandle, in iid)
                : interop.CreateForWindow(targetHandle, in iid);
            if (itemPtr == IntPtr.Zero)
                throw new InvalidOperationException("GraphicsCaptureItem interop returned null.");
            try
            {
                _captureItem = MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(itemPtr);
            }

            var size = _captureItem.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                _captureItem = null;
                throw new InvalidOperationException($"WGC capture item returned {size.Width}x{size.Height} size (window not composited by DWM).");
            }

            _framePoolW = Math.Max(64, size.Width);
            _framePoolH = Math.Max(64, size.Height);
            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtD3dDevice!,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                new SizeInt32(_framePoolW, _framePoolH));
            _framePool.FrameArrived += OnWgcFrameArrived;

            _captureSession = _framePool.CreateCaptureSession(_captureItem);
            _captureSession.IsCursorCaptureEnabled = false;
            var setBorderOff = false;
            try
            {
                if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
                {
                    _captureSession.IsBorderRequired = false;
                    setBorderOff = true;
                }
            }
            catch
            {
                // Older Windows builds or missing capability: ignore gracefully.
            }

            try
            {
                _captureSession.StartCapture();
            }
            catch (COMException ex) when (setBorderOff)
            {
                _logger?.LogWarning(
                    ex,
                    "WGC StartCapture failed with IsBorderRequired=false (target=0x{Target:X}, isMon={IsMon}, visible={Visible}, size={W}x{H}, apt={Apt}); retrying without IsBorderRequired",
                    targetHandle.ToInt64(),
                    isMonitor,
                    !isMonitor && IsWindowVisible(targetHandle),
                    size.Width,
                    size.Height,
                    Thread.CurrentThread.GetApartmentState());

                try { _captureSession.Dispose(); } catch { }
                try { _framePool.FrameArrived -= OnWgcFrameArrived; } catch { }
                try { _framePool.Dispose(); } catch { }

                _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _winrtD3dDevice!,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    new SizeInt32(_framePoolW, _framePoolH));
                _framePool.FrameArrived += OnWgcFrameArrived;
                _captureSession = _framePool.CreateCaptureSession(_captureItem);
                _captureSession.IsCursorCaptureEnabled = false;
                _captureSession.StartCapture();
            }
            catch (Exception ex)
            {
                _logger?.LogError(
                    ex,
                    "WGC StartCapture failed (target=0x{Target:X}, isMon={IsMon}, visible={Visible}, size={W}x{H}, apt={Apt})",
                    targetHandle.ToInt64(),
                    isMonitor,
                    !isMonitor && IsWindowVisible(targetHandle),
                    size.Width,
                    size.Height,
                    Thread.CurrentThread.GetApartmentState());
                throw;
            }
        }
    }

    private void StopCapture()
    {
        lock (_captureGate)
        {
            if (_framePool != null)
            {
                try { _framePool.FrameArrived -= OnWgcFrameArrived; } catch { }
            }
            try { _captureSession?.Dispose(); } catch { }
            try { _framePool?.Dispose(); } catch { }
            _captureSession = null;
            _framePool = null;
            _captureItem = null;
            _framePoolW = 0;
            _framePoolH = 0;
        }
    }

    private static ID3D11Texture2D ExtractD3D11Texture(IDirect3DSurface surface)
    {
        var surfPtr = MarshalInspectable<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var iidAccess = IID_IDirect3DDxgiInterfaceAccess;
            var qiHr = Marshal.QueryInterface(surfPtr, ref iidAccess, out var accessPtr);
            if (qiHr < 0 || accessPtr == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(qiHr < 0 ? qiHr : unchecked((int)0x80004002));
            try
            {
                var vtbl = *(IntPtr**)accessPtr;
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];
                var iidTex = IID_ID3D11Texture2D;
                IntPtr texPtr = IntPtr.Zero;
                var hr = getInterface(accessPtr, &iidTex, &texPtr);
                if (hr < 0 || texPtr == IntPtr.Zero)
                    Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004002));
                return new ID3D11Texture2D(texPtr);
            }
            finally
            {
                Marshal.Release(accessPtr);
            }
        }
        finally
        {
            if (surfPtr != IntPtr.Zero)
                Marshal.Release(surfPtr);
        }
    }

    private void OnWgcFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_isRunning || _disposed || _disposing) return;

        SizeInt32 recreateSize = default;
        bool needRecreate = false;

        try
        {
            using (var frame = sender.TryGetNextFrame())
            {
                if (frame == null) return;

                var contentSize = frame.ContentSize;
                if (contentSize.Width < 16 || contentSize.Height < 16) return;

                if (contentSize.Width != _framePoolW || contentSize.Height != _framePoolH)
                {
                    needRecreate = true;
                    recreateSize = contentSize;
                }

                using var capturedTex = ExtractD3D11Texture(frame.Surface);
                var desc = capturedTex.Description;
                var copyW = Math.Min(contentSize.Width, (int)desc.Width);
                var copyH = Math.Min(contentSize.Height, (int)desc.Height);
                if (_captureIsMonitor)
                {
                    copyW = Math.Min(copyW, 1920);
                    copyH = Math.Min(copyH, 1080);
                }
                if (copyW < 16 || copyH < 16) return;

                var ring = GetOrCreateRing(copyW, copyH);
                int slot;
                lock (_stateGate)
                {
                    slot = PickFreeSlot(ring);
                }

                ulong seq;
                lock (_d3d11Lock)
                {
                    var waitVal = ring.ReleaseFence[slot];
                    if (waitVal > 0 && _d3d12ToD3d11Fence11 != null)
                        _d3d11Context4!.Wait(_d3d12ToD3d11Fence11, waitVal);

                    _d3d11Context4!.CopySubresourceRegion(
                        ring.D3d11[slot],
                        0,
                        0,
                        0,
                        0,
                        capturedTex,
                        0,
                        new Box(0, 0, 0, copyW, copyH, 1));

                    seq = (ulong)Interlocked.Increment(ref _d3d11ToD3d12Seq);
                    _d3d11Context4.Signal(_d3d11ToD3d12Fence11!, seq);
                    _d3d11Context4.Flush();
                }

                var nowTicks = Stopwatch.GetTimestamp();
                lock (_stateGate)
                {
                    _pendingIncomingRing = ring;
                    _pendingIncomingSlot = slot;
                    _pendingIncomingTicks = nowTicks;
                    _pendingIncomingFence = seq;
                }
                if (Interlocked.Increment(ref _capturedFrames) == 1)
                    _logger?.LogInformation("GPU interpolation first WGC frame captured ({W}x{H})", copyW, copyH);
                _wakeEvent.Set();
            }

            if (needRecreate && _isRunning && !_disposing)
            {
                lock (_captureGate)
                {
                    if (_framePool == sender && recreateSize.Width >= 16 && recreateSize.Height >= 16)
                    {
                        _framePoolW = recreateSize.Width;
                        _framePoolH = recreateSize.Height;
                        sender.Recreate(_winrtD3dDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, recreateSize);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            var errCount = Interlocked.Increment(ref _captureExceptions);
            if (errCount == 1 || errCount % 60 == 0)
            {
                _lastError = $"WGC capture error: {ex.Message}";
                _logger?.LogWarning(ex, "WGC frame copy failed (count={Count})", errCount);
            }
        }
    }

    private int PickFreeSlot(RingBufferSet ring)
    {
        for (var i = 0; i < RingSlots; i++)
        {
            var idx = (_writeCursor + i) % RingSlots;
            var inPair = _pairRing == ring && (idx == _slot0 || idx == _slot1 || idx == _inFlightIncomingSlot);
            var inPending = _pendingIncomingRing == ring && idx == _pendingIncomingSlot;
            if (!inPair && !inPending)
            {
                _writeCursor = (idx + 1) % RingSlots;
                return idx;
            }
        }
        for (var i = 0; i < RingSlots; i++)
        {
            var idx = (_writeCursor + i) % RingSlots;
            if (_pairRing != ring || (idx != _slot0 && idx != _slot1 && idx != _inFlightIncomingSlot))
            {
                _writeCursor = (idx + 1) % RingSlots;
                return idx;
            }
        }
        return 0;
    }

    private RingBufferSet GetOrCreateRing(int w, int h)
    {
        lock (_ringLock)
        {
            if (_activeRing != null && _activeRing.Width == w && _activeRing.Height == h)
                return _activeRing;

            var newRing = new RingBufferSet(_d3d12Device!, _d3d11Device5!, w, h);
            if (_activeRing != null)
                _retiredRings.Enqueue(_activeRing);
            _activeRing = newRing;

            lock (_stateGate)
            {
                _pairRing = null;
                _slot0 = -1;
                _slot1 = -1;
                _pendingIncomingSlot = -1;
                _inFlightIncomingSlot = -1;
                _pendingIncomingRing = null;
                _isSceneCut = false;
            }
            return newRing;
        }
    }

    private void DrainRetiredRings(bool waitIdle)
    {
        List<RingBufferSet>? toDispose = null;
        lock (_ringLock)
        {
            if (_retiredRings.Count == 0) return;
            toDispose = new List<RingBufferSet>(_retiredRings.Count);
            while (_retiredRings.Count > 0)
                toDispose.Add(_retiredRings.Dequeue());
        }

        if (waitIdle)
            WaitRenderIdle();

        foreach (var old in toDispose)
            old.Dispose();
    }

    private void EnsureSwapChain(IntPtr presenterHwnd, int w, int h)
    {
        w = Math.Max(64, w);
        h = Math.Max(64, h);
        if (_swapChain != null && _swapHwnd == presenterHwnd && _swapW == w && _swapH == h) return;

        if (_swapChain != null && _swapHwnd != presenterHwnd)
            ReleaseSwapChain();

        WaitRenderIdle();
        for (var i = 0; i < 3; i++)
        {
            _backBuffers[i]?.Dispose();
            _backBuffers[i] = null;
        }

        if (_swapChain == null)
        {
            var scDesc = new SwapChainDescription1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 3,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.FrameLatencyWaitableObject
            };
            using var sc1 = _dxgiFactory!.CreateSwapChainForHwnd(_d3d12Queue!, presenterHwnd, scDesc, null, null);
            _dxgiFactory.MakeWindowAssociation(presenterHwnd, WindowAssociationFlags.IgnoreAltEnter);
            _swapChain = sc1.QueryInterface<IDXGISwapChain3>();
            _swapChain.MaximumFrameLatency = 1;
            _waitableSwapChainObj = _swapChain.FrameLatencyWaitableObject;
            _swapHwnd = presenterHwnd;
        }
        else
        {
            _swapChain.ResizeBuffers(3, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
        }

        var rtvStart = _rtvHeap!.GetCPUDescriptorHandleForHeapStart();
        for (uint i = 0; i < 3; i++)
        {
            _backBuffers[i] = _swapChain.GetBuffer<ID3D12Resource>(i);
            var hRtv = rtvStart;
            hRtv.Ptr += _rtvInc * i;
            _d3d12Device!.CreateRenderTargetView(_backBuffers[i]!, null, hRtv);
        }
        _swapW = w;
        _swapH = h;
    }

    private void EnsureInterpOutTexture(int w, int h)
    {
        if (_interpOutTex != null && _interpOutW == w && _interpOutH == h) return;
        WaitRenderIdle();
        _interpOutTex?.Dispose();
        _interpOutTex = D3D12ComputeHelper.CreateTexture2D(
            _d3d12Device!,
            Format.R8G8B8A8_UNorm,
            w,
            h,
            ResourceFlags.AllowUnorderedAccess,
            ResourceStates.UnorderedAccess);
        _interpOutW = w;
        _interpOutH = h;
    }

    private void ResolveActiveBackendLabel()
    {
        _activeBackendName = _requestedBackend == GpuInterpBackendKind.DirectMlRife && !string.IsNullOrWhiteSpace(_onnxModelPath)
            ? $"DirectML RIFE ({Path.GetFileNameWithoutExtension(_onnxModelPath)})"
            : _opticalFlow?.Name ?? "GPU 极速光流 (D3D12 HLSL)";
    }

    private IGpuFrameInterpolator ResolveActiveInterpolator()
    {
        if (_requestedBackend == GpuInterpBackendKind.DirectMlRife && !string.IsNullOrWhiteSpace(_onnxModelPath) && File.Exists(_onnxModelPath))
        {
            if (_rifeDml == null || !string.Equals(_loadedRifeModelPath, _onnxModelPath, StringComparison.OrdinalIgnoreCase))
            {
                WaitRenderIdle();
                _rifeDml?.Dispose();
                _rifeDml = null;
                try
                {
                    _rifeDml = new DirectMlRifeInterpolator(_d3d12Device!, _d3d12Queue!, _dmlDevice, _onnxModelPath);
                    _loadedRifeModelPath = _onnxModelPath;
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    _lastError = $"DirectML RIFE 初始化失败，已自动回退光流: {ex.Message}";
                    _logger?.LogWarning(ex, "DirectML RIFE init failed; falling back to HLSL optical flow");
                    _rifeDml = null;
                    _loadedRifeModelPath = null;
                }
            }

            if (_rifeDml is { IsReady: true })
            {
                _activeBackendName = _rifeDml.Name;
                return _rifeDml;
            }
        }

        _activeBackendName = _opticalFlow!.Name;
        return _opticalFlow!;
    }

    private double ResolveTargetFps()
    {
        var disp = _displayFpsHint > 24.0 ? _displayFpsHint : 60.0;
        var src = _sourceFpsHint > 1.0 ? _sourceFpsHint : 24.0;
        return _targetMode switch
        {
            "2x" => Math.Min(disp, src * 2.0),
            "60" => 60.0,
            "120" => 120.0,
            "144" => 144.0,
            "display" => disp,
            _ => double.TryParse(_targetMode, out var f) && f > 10.0 ? f : Math.Min(disp, src * 2.0)
        };
    }

    private void BlitAndPresent(ID3D12Resource sourceTex)
    {
        if (_swapChain == null || _blitAlloc == null || _blitCmdList == null) return;

        if (_waitableSwapChainObj != IntPtr.Zero)
            WaitForSingleObjectEx(_waitableSwapChainObj, 50, false);

        WaitRenderIdle();

        var backIdx = _swapChain.CurrentBackBufferIndex;
        var backBuf = _backBuffers[backIdx]!;
        var rtv = _rtvHeap!.GetCPUDescriptorHandleForHeapStart();
        rtv.Ptr += _rtvInc * (uint)backIdx;

        var srcFmt = sourceTex.Description.Format;
        D3D12ComputeHelper.CreateTexture2DSrv(_d3d12Device!, sourceTex, srcFmt, _blitSrvHeap!.GetCPUDescriptorHandleForHeapStart());

        _blitAlloc.Reset();
        _blitCmdList.Reset(_blitAlloc, _blitPso);

        var srcBefore = sourceTex == _interpOutTex ? ResourceStates.UnorderedAccess : ResourceStates.Common;
        D3D12ComputeHelper.Transition(_blitCmdList, sourceTex, srcBefore, ResourceStates.PixelShaderResource);
        D3D12ComputeHelper.Transition(_blitCmdList, backBuf, ResourceStates.Present, ResourceStates.RenderTarget);

        _blitCmdList.SetDescriptorHeaps(1, [_blitSrvHeap]);
        _blitCmdList.SetGraphicsRootSignature(_blitRootSig);
        _blitCmdList.SetGraphicsRootDescriptorTable(0, _blitSrvHeap.GetGPUDescriptorHandleForHeapStart());

        _blitCmdList.RSSetViewport(0f, 0f, _swapW, _swapH, 0f, 1f);
        _blitCmdList.RSSetScissorRect(_swapW, _swapH);
        _blitCmdList.OMSetRenderTargets(1, &rtv, false, null);
        _blitCmdList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _blitCmdList.DrawInstanced(3, 1, 0, 0);

        D3D12ComputeHelper.Transition(_blitCmdList, backBuf, ResourceStates.RenderTarget, ResourceStates.Present);
        D3D12ComputeHelper.Transition(_blitCmdList, sourceTex, ResourceStates.PixelShaderResource, srcBefore);

        _blitCmdList.Close();
        _d3d12Queue!.ExecuteCommandLists(1, [_blitCmdList]);
        _swapChain.Present(1, PresentFlags.None);
    }

    private void WaitRenderIdle()
    {
        if (_renderFence != null && _renderFenceVal > 0 && _renderFenceEvent != null)
            D3D12ComputeHelper.WaitForFence(_renderFence, _renderFenceVal, _renderFenceEvent, 2000);
    }

    private void ReleaseAllRings()
    {
        RingBufferSet? active;
        lock (_ringLock)
        {
            active = _activeRing;
            _activeRing = null;
        }
        DrainRetiredRings(waitIdle: false);
        active?.Dispose();
    }

    private void ReleaseSwapChain()
    {
        WaitRenderIdle();
        for (var i = 0; i < 3; i++)
        {
            _backBuffers[i]?.Dispose();
            _backBuffers[i] = null;
        }
        if (_waitableSwapChainObj != IntPtr.Zero)
        {
            CloseHandle(_waitableSwapChainObj);
            _waitableSwapChainObj = IntPtr.Zero;
        }
        _swapChain?.Dispose();
        _swapChain = null;
        _swapHwnd = IntPtr.Zero;
        _swapW = _swapH = 0;
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_controlLock)
        {
            if (_disposed) return;
            _disposed = true;
            _disposing = true;
            _desiredActive = false;
            _sessionGen++;
            _isRunning = false;
            _outputReady = false;
            worker = _workerThread;
            _sessionStopEvent.Set();
            _controlEvent.Set();
            _wakeEvent.Set();
        }

        if (worker != null && worker.IsAlive)
            worker.Join(TimeSpan.FromMilliseconds(2000));
        _workerThread = null;

        StopCapture();
        ReleaseSwapChain();
        ClearPairState();
        ReleaseAllRings();

        _interpOutTex?.Dispose(); _interpOutTex = null;
        _rifeDml?.Dispose(); _rifeDml = null;
        _opticalFlow?.Dispose(); _opticalFlow = null;
        _sceneDetector?.Dispose(); _sceneDetector = null;

        _renderFenceEvent?.Dispose();
        _renderFence?.Dispose();
        _blitCmdList?.Dispose();
        _blitAlloc?.Dispose();
        _blitSrvHeap?.Dispose();
        _rtvHeap?.Dispose();
        _blitPso?.Dispose();
        _blitRootSig?.Dispose();

        _d3d11ToD3d12Fence11?.Dispose();
        _d3d11ToD3d12Fence12?.Dispose();
        if (_d3d11ToD3d12Handle != IntPtr.Zero) CloseHandle(_d3d11ToD3d12Handle);

        _d3d12ToD3d11Fence11?.Dispose();
        _d3d12ToD3d11Fence12?.Dispose();
        if (_d3d12ToD3d11Handle != IntPtr.Zero) CloseHandle(_d3d12ToD3d11Handle);

        _winrtD3dDevice?.Dispose();
        _d3d11Context4?.Dispose();
        _d3d11Context?.Dispose();
        _d3d11Device5?.Dispose();
        _d3d11Device?.Dispose();

        if (_dmlDevice != IntPtr.Zero)
        {
            Marshal.Release(_dmlDevice);
            _dmlDevice = IntPtr.Zero;
        }
        _d3d12Queue?.Dispose();
        _d3d12Device?.Dispose();
        _dxgiFactory?.Dispose();

        _sessionStopEvent.Dispose();
        _controlEvent.Dispose();
        _wakeEvent.Dispose();
    }

    [ComImport, System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, in Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, in Guid iid);
    }

    [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObjectEx(IntPtr hHandle, uint dwMilliseconds, bool bAlertable);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
