using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace QQPlayer.Playback.Interpolation;

/// <summary>
/// Low-level P/Invoke &amp; vtable bridge to onnxruntime.dll (ORT_API_VERSION 24) and DirectML.dll
/// for zero-copy D3D12 resource binding via OrtDmlApi::CreateGPUAllocationFromD3DResource.
/// </summary>
internal static unsafe class DirectMlOrtInterop
{
    // Verified against microsoft.ml.onnxruntime.directml 1.24.4 onnxruntime_c_api.h:
    // #define ORT_API_VERSION 24
    public const uint OrtApiVersion = 24;

    public static readonly Guid IidIdmlDevice = new("6dbd6437-96fd-423f-a98c-ae5e7c2a573f");

    public const int OrtLoggingLevelWarning = 2;
    public const int OrtLoggingLevelError = 3;
    public const int OrtSequential = 0;
    public const int OrtEnableAll = 99;
    public const int OrtDeviceAllocator = 0;
    public const int OrtMemTypeDefault = 0;

    public const int OnnxTypeFloat = 1;
    public const int OnnxTypeFloat16 = 10;

    [DllImport("onnxruntime.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern OrtApiBase* OrtGetApiBase();

    [DllImport("DirectML.dll", CallingConvention = CallingConvention.StdCall)]
    public static extern int DMLCreateDevice(
        IntPtr d3d12Device,
        uint flags,
        in Guid riid,
        out IntPtr dmlDevice);

    [StructLayout(LayoutKind.Sequential)]
    private struct OrtApiBase
    {
        public delegate* unmanaged[Stdcall]<uint, IntPtr> GetApi;
        public delegate* unmanaged[Stdcall]<IntPtr> GetVersionString;
    }

    // Exact OrtApi slot indices from onnxruntime_c_api.h (ORT 1.24.4, ORT_API_VERSION = 24):
    private const int IdxGetErrorCode = 1;
    private const int IdxGetErrorMessage = 2;
    private const int IdxCreateEnv = 3;
    private const int IdxCreateSession = 7;
    private const int IdxCreateSessionOptions = 10;
    private const int IdxSetSessionExecutionMode = 13;
    private const int IdxDisableMemPattern = 17;
    private const int IdxSetSessionGraphOptimizationLevel = 23;
    private const int IdxSessionGetInputCount = 30;
    private const int IdxSessionGetOutputCount = 31;
    private const int IdxSessionGetInputTypeInfo = 33;
    private const int IdxSessionGetOutputTypeInfo = 34;
    private const int IdxSessionGetInputName = 36;
    private const int IdxSessionGetOutputName = 37;
    private const int IdxCreateTensorWithDataAsOrtValue = 49;
    private const int IdxCastTypeInfoToTensorInfo = 55;
    private const int IdxGetTensorElementType = 60;
    private const int IdxGetDimensionsCount = 61;
    private const int IdxGetDimensions = 62;
    private const int IdxCreateMemoryInfo = 68;
    private const int IdxAllocatorFree = 76;
    private const int IdxGetAllocatorWithDefaultOptions = 78;
    private const int IdxReleaseEnv = 92;
    private const int IdxReleaseStatus = 93;
    private const int IdxReleaseMemoryInfo = 94;
    private const int IdxReleaseSession = 95;
    private const int IdxReleaseValue = 96;
    private const int IdxReleaseTypeInfo = 98;
    private const int IdxReleaseSessionOptions = 100;
    private const int IdxRunWithBinding = 133;
    private const int IdxCreateIoBinding = 134;
    private const int IdxReleaseIoBinding = 135;
    private const int IdxBindInput = 136;
    private const int IdxBindOutput = 137;
    private const int IdxClearBoundInputs = 141;
    private const int IdxClearBoundOutputs = 142;
    private const int IdxGetExecutionProviderApi = 195;
    private const int IdxSynchronizeBoundOutputs = 203;

    // OrtDmlApi indices from dml_provider_factory.h:
    private const int DmlIdxAppendEpDml1 = 1;
    private const int DmlIdxCreateGpuAllocationFromD3DResource = 2;
    private const int DmlIdxFreeGpuAllocation = 3;

    private static IntPtr* _api;
    private static IntPtr* _dmlApi;
    private static readonly object _initLock = new();

    public static void EnsureInitialized()
    {
        if (_api != null && _dmlApi != null) return;
        lock (_initLock)
        {
            if (_api != null && _dmlApi != null) return;
            var basePtr = OrtGetApiBase();
            if (basePtr == null)
                throw new InvalidOperationException("OrtGetApiBase returned null.");

            var apiPtr = basePtr->GetApi(OrtApiVersion);
            if (apiPtr == IntPtr.Zero)
                apiPtr = basePtr->GetApi(20);
            if (apiPtr == IntPtr.Zero)
                throw new InvalidOperationException("OrtGetApiBase()->GetApi failed.");

            _api = (IntPtr*)apiPtr;

            var dmlName = Encoding.ASCII.GetBytes("DML\0");
            fixed (byte* pName = dmlName)
            {
                var fn = (delegate* unmanaged[Stdcall]<byte*, uint, out IntPtr, IntPtr>)_api[IdxGetExecutionProviderApi];
                var status = fn(pName, OrtApiVersion, out var dmlPtr);
                if (status != IntPtr.Zero)
                {
                    var msg = ConsumeStatusError(status);
                    throw new InvalidOperationException($"GetExecutionProviderApi(DML) failed: {msg}");
                }
                if (dmlPtr == IntPtr.Zero)
                    throw new InvalidOperationException("OrtDmlApi pointer is null.");
                _dmlApi = (IntPtr*)dmlPtr;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckStatus(IntPtr status, string op)
    {
        if (status == IntPtr.Zero) return;
        var msg = ConsumeStatusError(status);
        throw new InvalidOperationException($"{op} failed: {msg}");
    }

    private static string ConsumeStatusError(IntPtr status)
    {
        try
        {
            var getMsg = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)_api[IdxGetErrorMessage];
            var msgPtr = getMsg(status);
            return msgPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(msgPtr) ?? "unknown ORT error" : "unknown ORT error";
        }
        finally
        {
            var release = (delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseStatus];
            release(status);
        }
    }

    public static IntPtr CreateDmlDevice(IntPtr d3d12DevicePtr)
    {
        var hr = DMLCreateDevice(d3d12DevicePtr, 0, in IidIdmlDevice, out var dmlDevice);
        if (hr < 0 || dmlDevice == IntPtr.Zero)
            Marshal.ThrowExceptionForHR(hr);
        return dmlDevice;
    }

    public static IntPtr CreateEnv(string logId = "QplayerRife")
    {
        EnsureInitialized();
        var bytes = Encoding.UTF8.GetBytes(logId + "\0");
        fixed (byte* p = bytes)
        {
            var fn = (delegate* unmanaged[Stdcall]<int, byte*, out IntPtr, IntPtr>)_api[IdxCreateEnv];
            CheckStatus(fn(OrtLoggingLevelError, p, out var env), nameof(CreateEnv));
            return env;
        }
    }

    public static void ReleaseEnv(IntPtr env)
    {
        if (env == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseEnv])(env);
    }

    public static IntPtr CreateSessionOptions()
    {
        EnsureInitialized();
        var fn = (delegate* unmanaged[Stdcall]<out IntPtr, IntPtr>)_api[IdxCreateSessionOptions];
        CheckStatus(fn(out var opts), nameof(CreateSessionOptions));
        return opts;
    }

    public static void ConfigureDmlSessionOptions(IntPtr opts, IntPtr dmlDevice, IntPtr d3d12CommandQueue)
    {
        var setExec = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)_api[IdxSetSessionExecutionMode];
        CheckStatus(setExec(opts, OrtSequential), "SetSessionExecutionMode");

        var disableMem = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)_api[IdxDisableMemPattern];
        CheckStatus(disableMem(opts), "DisableMemPattern");

        var setOpt = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)_api[IdxSetSessionGraphOptimizationLevel];
        CheckStatus(setOpt(opts, OrtEnableAll), "SetSessionGraphOptimizationLevel");

        var appendDml1 = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr>)_dmlApi[DmlIdxAppendEpDml1];
        CheckStatus(appendDml1(opts, dmlDevice, d3d12CommandQueue), "SessionOptionsAppendExecutionProvider_DML1");
    }

    public static void ReleaseSessionOptions(IntPtr opts)
    {
        if (opts == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseSessionOptions])(opts);
    }

    public static IntPtr CreateSession(IntPtr env, string modelPath, IntPtr opts)
    {
        EnsureInitialized();
        fixed (char* pPath = modelPath)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, out IntPtr, IntPtr>)_api[IdxCreateSession];
            CheckStatus(fn(env, pPath, opts, out var session), nameof(CreateSession));
            return session;
        }
    }

    public static void ReleaseSession(IntPtr session)
    {
        if (session == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseSession])(session);
    }

    public static (string InputName, int InputElemType, long[] InputShape, string OutputName, int OutputElemType, long[] OutputShape)
        InspectSingleIoSession(IntPtr session)
    {
        var getAlloc = (delegate* unmanaged[Stdcall]<out IntPtr, IntPtr>)_api[IdxGetAllocatorWithDefaultOptions];
        CheckStatus(getAlloc(out var alloc), "GetAllocatorWithDefaultOptions");

        var getInCount = (delegate* unmanaged[Stdcall]<IntPtr, out nuint, IntPtr>)_api[IdxSessionGetInputCount];
        CheckStatus(getInCount(session, out var inCount), "SessionGetInputCount");
        if (inCount < 1) throw new InvalidDataException("ONNX model has no inputs.");

        var getOutCount = (delegate* unmanaged[Stdcall]<IntPtr, out nuint, IntPtr>)_api[IdxSessionGetOutputCount];
        CheckStatus(getOutCount(session, out var outCount), "SessionGetOutputCount");
        if (outCount < 1) throw new InvalidDataException("ONNX model has no outputs.");

        var inName = ReadNameAndFree(session, alloc, IdxSessionGetInputName, 0);
        var outName = ReadNameAndFree(session, alloc, IdxSessionGetOutputName, 0);
        var (inType, inShape) = ReadTensorInfo(session, IdxSessionGetInputTypeInfo, 0);
        var (outType, outShape) = ReadTensorInfo(session, IdxSessionGetOutputTypeInfo, 0);
        return (inName, inType, inShape, outName, outType, outShape);
    }

    private static string ReadNameAndFree(IntPtr session, IntPtr alloc, int fnIdx, nuint index)
    {
        var getName = (delegate* unmanaged[Stdcall]<IntPtr, nuint, IntPtr, out IntPtr, IntPtr>)_api[fnIdx];
        CheckStatus(getName(session, index, alloc, out var namePtr), "SessionGetName");
        try
        {
            return Marshal.PtrToStringUTF8(namePtr) ?? string.Empty;
        }
        finally
        {
            var freeFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr>)_api[IdxAllocatorFree];
            freeFn(alloc, namePtr);
        }
    }

    private static (int ElemType, long[] Shape) ReadTensorInfo(IntPtr session, int fnIdx, nuint index)
    {
        var getTypeInfo = (delegate* unmanaged[Stdcall]<IntPtr, nuint, out IntPtr, IntPtr>)_api[fnIdx];
        CheckStatus(getTypeInfo(session, index, out var typeInfo), "SessionGetTypeInfo");
        try
        {
            var castFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, IntPtr>)_api[IdxCastTypeInfoToTensorInfo];
            CheckStatus(castFn(typeInfo, out var tensorInfo), "CastTypeInfoToTensorInfo");

            var getElemType = (delegate* unmanaged[Stdcall]<IntPtr, out int, IntPtr>)_api[IdxGetTensorElementType];
            CheckStatus(getElemType(tensorInfo, out var elemType), "GetTensorElementType");

            var getDimCount = (delegate* unmanaged[Stdcall]<IntPtr, out nuint, IntPtr>)_api[IdxGetDimensionsCount];
            CheckStatus(getDimCount(tensorInfo, out var dimCount), "GetDimensionsCount");

            var dims = new long[(int)dimCount];
            if (dimCount > 0)
            {
                fixed (long* pDims = dims)
                {
                    var getDims = (delegate* unmanaged[Stdcall]<IntPtr, long*, nuint, IntPtr>)_api[IdxGetDimensions];
                    CheckStatus(getDims(tensorInfo, pDims, dimCount), "GetDimensions");
                }
            }
            return (elemType, dims);
        }
        finally
        {
            var rel = (delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseTypeInfo];
            rel(typeInfo);
        }
    }

    public static IntPtr CreateDmlMemoryInfo(int deviceId = 0)
    {
        EnsureInitialized();
        var name = Encoding.ASCII.GetBytes("DML\0");
        fixed (byte* pName = name)
        {
            var fn = (delegate* unmanaged[Stdcall]<byte*, int, int, int, out IntPtr, IntPtr>)_api[IdxCreateMemoryInfo];
            CheckStatus(fn(pName, OrtDeviceAllocator, deviceId, OrtMemTypeDefault, out var memInfo), nameof(CreateDmlMemoryInfo));
            return memInfo;
        }
    }

    public static void ReleaseMemoryInfo(IntPtr memInfo)
    {
        if (memInfo == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseMemoryInfo])(memInfo);
    }

    public static IntPtr CreateGpuAllocationFromD3DResource(IntPtr d3d12ResourcePtr)
    {
        EnsureInitialized();
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, IntPtr>)_dmlApi[DmlIdxCreateGpuAllocationFromD3DResource];
        CheckStatus(fn(d3d12ResourcePtr, out var dmlAlloc), nameof(CreateGpuAllocationFromD3DResource));
        return dmlAlloc;
    }

    public static void FreeGpuAllocation(IntPtr dmlAlloc)
    {
        if (dmlAlloc == IntPtr.Zero || _dmlApi == null) return;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)_dmlApi[DmlIdxFreeGpuAllocation];
        var status = fn(dmlAlloc);
        if (status != IntPtr.Zero)
        {
            var rel = (delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseStatus];
            rel(status);
        }
    }

    public static IntPtr CreateTensorWithDmlAllocation(
        IntPtr dmlMemInfo,
        IntPtr dmlAllocation,
        nuint byteSize,
        long[] shape,
        int onnxElemType)
    {
        fixed (long* pShape = shape)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, nuint, long*, nuint, int, out IntPtr, IntPtr>)
                _api[IdxCreateTensorWithDataAsOrtValue];
            CheckStatus(
                fn(dmlMemInfo, dmlAllocation, byteSize, pShape, (nuint)shape.Length, onnxElemType, out var val),
                nameof(CreateTensorWithDmlAllocation));
            return val;
        }
    }

    public static void ReleaseValue(IntPtr value)
    {
        if (value == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseValue])(value);
    }

    public static IntPtr CreateIoBinding(IntPtr session)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, IntPtr>)_api[IdxCreateIoBinding];
        CheckStatus(fn(session, out var binding), nameof(CreateIoBinding));
        return binding;
    }

    public static void ReleaseIoBinding(IntPtr binding)
    {
        if (binding == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxReleaseIoBinding])(binding);
    }

    public static void ClearBindings(IntPtr binding)
    {
        if (binding == IntPtr.Zero || _api == null) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxClearBoundInputs])(binding);
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)_api[IdxClearBoundOutputs])(binding);
    }

    public static void BindInput(IntPtr binding, byte[] utf8NullTerminatedName, IntPtr ortValue)
    {
        fixed (byte* pName = utf8NullTerminatedName)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr, IntPtr>)_api[IdxBindInput];
            CheckStatus(fn(binding, pName, ortValue), nameof(BindInput));
        }
    }

    public static void BindOutput(IntPtr binding, byte[] utf8NullTerminatedName, IntPtr ortValue)
    {
        fixed (byte* pName = utf8NullTerminatedName)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr, IntPtr>)_api[IdxBindOutput];
            CheckStatus(fn(binding, pName, ortValue), nameof(BindOutput));
        }
    }

    public static void RunWithBinding(IntPtr session, IntPtr binding)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr>)_api[IdxRunWithBinding];
        CheckStatus(fn(session, IntPtr.Zero, binding), nameof(RunWithBinding));
    }

    public static void SynchronizeBoundOutputs(IntPtr binding)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)_api[IdxSynchronizeBoundOutputs];
        CheckStatus(fn(binding), nameof(SynchronizeBoundOutputs));
    }
}
