using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace QQPlayer.Playback;

/// <summary>
/// Detailed runtime status of the NVIDIA TensorRT RIFE & NVOF acceleration engine.
/// </summary>
public sealed class RifeEngineStatus
{
    public bool IsNvidiaGpuDetected { get; set; }
    public string GpuName { get; set; } = "Unknown";
    public bool IsVapourSynthInstalled { get; set; }
    public bool IsVsRifeTensorRtInstalled { get; set; }
    public bool IsNvofInstalled { get; set; }
    public bool HasModelWeights { get; set; }
    public string RuntimeDirectory { get; set; } = string.Empty;
    public string ActiveModelName { get; set; } = "rife-v4.6";
    public bool IsReadyForTensorRt => IsVapourSynthInstalled && IsVsRifeTensorRtInstalled && HasModelWeights;
    public bool IsReadyForNvof => IsVapourSynthInstalled && IsNvofInstalled;
}

/// <summary>
/// Coordinates runtime detection, VapourSynth script generation, and TensorRT / NVOF parameters.
/// </summary>
public sealed class RifeTensorRtEngine : IFrameInterpolationEngine
{
    private readonly ILogger? _logger;
    private string _customDirectory = string.Empty;

    public string Name => "NVIDIA TensorRT RIFE & NVOF";
    public bool IsAvailable => CheckAvailability();
    public bool Enabled { get; set; }
    public InterpolationLevel Level { get; set; } = InterpolationLevel.Off;

    public string Model { get; set; } = "rife-v4.6";
    public string TargetMode { get; set; } = "60";
    public bool UseFp16 { get; set; } = true;
    public int GpuDeviceId { get; set; } = 0;

    private static int _nativePathReady;

    public RifeTensorRtEngine(ILogger? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Puts VapourSynth, vsmlrt-cuda (TensorRT/cuDNN) and Python on the process PATH
    /// before mpv loads vstrt.dll. Missing this is the usual UI freeze: Windows
    /// DLL search + TensorRT import run on the UI thread.
    /// </summary>
    public void PrepareProcessEnvironment()
    {
        var runtimeDir = GetPrimaryRuntimeDirectory();
        var pluginsDir = Path.Combine(runtimeDir, "plugins");
        var cudaDir = Path.Combine(pluginsDir, "vsmlrt-cuda");

        var prepend = new List<string>();
        void AddIfExists(string dir)
        {
            if (Directory.Exists(dir) && !prepend.Exists(p => p.Equals(dir, StringComparison.OrdinalIgnoreCase)))
                prepend.Add(dir);
        }

        AddIfExists(cudaDir);
        AddIfExists(pluginsDir);
        AddIfExists(runtimeDir);
        var pythonHome = FindPythonHome();
        if (!string.IsNullOrEmpty(pythonHome))
            AddIfExists(pythonHome);

        if (prepend.Count == 0) return;

        var prefix = string.Join(Path.PathSeparator, prepend);
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            Environment.SetEnvironmentVariable("PATH", prefix + Path.PathSeparator + path);

        var pythonPath = Environment.GetEnvironmentVariable("PYTHONPATH") ?? string.Empty;
        var pyParts = new[] { runtimeDir, pluginsDir };
        var pyPrefix = string.Join(Path.PathSeparator, pyParts.Where(Directory.Exists));
        if (!string.IsNullOrEmpty(pyPrefix) &&
            pythonPath.IndexOf(pyPrefix, StringComparison.OrdinalIgnoreCase) < 0)
        {
            Environment.SetEnvironmentVariable("PYTHONPATH",
                string.IsNullOrEmpty(pythonPath) ? pyPrefix : pyPrefix + Path.PathSeparator + pythonPath);
        }

        if (Interlocked.Exchange(ref _nativePathReady, 1) == 0)
        {
            foreach (var dir in prepend)
            {
                try { AddDllDirectory(dir); } catch { }
            }
        }

        _logger?.LogInformation("RIFE native search path prepared: {Prefix}", prefix);
    }

    private static string? FindPythonHome()
    {
        try
        {
            var explicitPython = Environment.GetEnvironmentVariable("QPLAYER_PYTHON");
            if (!string.IsNullOrWhiteSpace(explicitPython) && File.Exists(explicitPython))
                return Path.GetDirectoryName(Path.GetFullPath(explicitPython));

            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), "python.exe");
                if (File.Exists(candidate))
                    return Path.GetFullPath(dir.Trim());
            }
        }
        catch { }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

    public void SetCustomDirectory(string dir)
    {
        _customDirectory = dir;
    }

    public string GetPrimaryRuntimeDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_customDirectory) && Directory.Exists(_customDirectory))
            return _customDirectory;

        var env = Environment.GetEnvironmentVariable("QPLAYER_RIFE_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Qplayer", "runtimes", "rife");
    }

    public RifeEngineStatus GetStatus()
    {
        var runtimeDir = GetPrimaryRuntimeDirectory();
        var vsDll = Path.Combine(runtimeDir, "vapoursynth.dll");
        var vsAppDll = Path.Combine(AppContext.BaseDirectory, "vapoursynth.dll");

        // Only TensorRT / vsmlrt plugins count. vs-rife.dll / librife.dll are ncnn-vulkan
        // and must not be treated as TensorRT-ready — mounting a TRT script with those
        // DLLs freezes mpv then trips a GPU TDR.
        var tensorRtPlugins = new[]
        {
            Path.Combine(runtimeDir, "plugins", "vstrt.dll"),
            Path.Combine(runtimeDir, "plugins", "vs_rife_trt.dll"),
            Path.Combine(runtimeDir, "plugins", "vsmlrt.dll"),
            Path.Combine(runtimeDir, "vstrt.dll"),
            Path.Combine(runtimeDir, "vsmlrt.dll")
        };

        var nvofDll = Path.Combine(runtimeDir, "plugins", "vs_nvof.dll");
        var nvofDll2 = Path.Combine(runtimeDir, "plugins", "vapoursynth-nvof.dll");
        var ncnnDll = Path.Combine(runtimeDir, "plugins", "vsncnn.dll");
        var vsmlrtPy = Path.Combine(runtimeDir, "plugins", "vsmlrt.py");
        var modelDir = Path.Combine(runtimeDir, "models", Model);
        var defaultModelDir = Path.Combine(runtimeDir, "models");

        var hasVs = File.Exists(vsDll) || File.Exists(vsAppDll);
        var hasRifeTrt = tensorRtPlugins.Any(File.Exists);
        var hasNvof = File.Exists(nvofDll) || File.Exists(nvofDll2) || (File.Exists(ncnnDll) && File.Exists(vsmlrtPy));
        var hasModel = HasRealModelWeights(modelDir) || HasRealModelWeights(defaultModelDir);

        return new RifeEngineStatus
        {
            RuntimeDirectory = runtimeDir,
            IsVapourSynthInstalled = hasVs,
            IsVsRifeTensorRtInstalled = hasRifeTrt,
            IsNvofInstalled = hasNvof,
            HasModelWeights = hasModel,
            ActiveModelName = Model
        };
    }

    public bool CheckAvailability()
    {
        var status = GetStatus();
        return status.IsReadyForTensorRt || status.IsReadyForNvof;
    }

    public bool CheckAvailability(InterpolationLevel level)
    {
        var status = GetStatus();
        if (level == InterpolationLevel.TensorRtRife)
            return status.IsReadyForTensorRt;
        if (level == InterpolationLevel.Nvof)
            return status.IsReadyForNvof;
        return status.IsReadyForTensorRt || status.IsReadyForNvof;
    }

    /// <summary>
    /// Generates a VapourSynth .vpy script for the active interpolation mode and returns its full path.
    /// </summary>
    public string? GenerateScript(InterpolationLevel level)
    {
        if (level is not (InterpolationLevel.TensorRtRife or InterpolationLevel.Nvof))
            return null;

        try
        {
            var runtimeDir = GetPrimaryRuntimeDirectory();
            var scriptsDir = Path.Combine(runtimeDir, "scripts");
            Directory.CreateDirectory(scriptsDir);

            var scriptPath = Path.Combine(scriptsDir, level == InterpolationLevel.TensorRtRife ? "rife_trt_pipeline.vpy" : "nvof_pipeline.vpy");
            var sb = new StringBuilder();

            sb.AppendLine("# Auto-generated by Qplayer Enhancement Engine");
            sb.AppendLine("import sys");
            var pluginsDir = Path.Combine(runtimeDir, "plugins").Replace('\\', '/');
            sb.AppendLine($"sys.path.append(r'{pluginsDir}')");
            sb.AppendLine("import vapoursynth as vs");
            sb.AppendLine("core = vs.core");
            sb.AppendLine();
            sb.AppendLine("clip = video_in");
            sb.AppendLine();
            sb.AppendLine("try:");

            if (level == InterpolationLevel.TensorRtRife)
            {
                var pluginsAbs = Path.Combine(runtimeDir, "plugins");
                var cudaDir = Path.Combine(pluginsAbs, "vsmlrt-cuda").Replace('\\', '/');
                var engineDir = Path.Combine(pluginsAbs, "models", "rife").Replace('\\', '/');
                var vstrt = Path.Combine(pluginsAbs, "vstrt.dll").Replace('\\', '/');
                var fp16Str = UseFp16 ? "True" : "False";
                var modelEnum = Model.Contains("4.14", StringComparison.OrdinalIgnoreCase)
                    ? "v4_14"
                    : Model.Contains("4.26", StringComparison.OrdinalIgnoreCase)
                        ? "v4_26"
                        : "v4_6";
                var multi = TargetMode switch
                {
                    "120" => 4,
                    "144" => 6,
                    "60" => 2,
                    _ => 2
                };

                sb.AppendLine("    import os");
                sb.AppendLine($"    cuda_dir = r'{cudaDir.Replace('/', '\\')}'");
                sb.AppendLine("    if os.path.isdir(cuda_dir):");
                sb.AppendLine("        try:");
                sb.AppendLine("            os.add_dll_directory(cuda_dir)");
                sb.AppendLine("        except Exception:");
                sb.AppendLine("            pass");
                sb.AppendLine("        os.environ['PATH'] = cuda_dir + os.pathsep + os.environ.get('PATH', '')");
                sb.AppendLine();
                sb.AppendLine("    try:");
                sb.AppendLine($"        core.std.LoadPlugin(r'{vstrt}')");
                sb.AppendLine("    except Exception:");
                sb.AppendLine("        pass");
                sb.AppendLine();
                sb.AppendLine("    import vsmlrt");
                sb.AppendLine();
                sb.AppendLine("    rgb_clip = core.resize.Bilinear(clip, format=vs.RGBS, matrix_in_s='709')");
                sb.AppendLine("    w, h = rgb_clip.width, rgb_clip.height");
                sb.AppendLine("    pad_w = (32 - (w % 32)) % 32");
                sb.AppendLine("    pad_h = (32 - (h % 32)) % 32");
                sb.AppendLine("    if pad_w > 0 or pad_h > 0:");
                sb.AppendLine("        rgb_clip = core.std.AddBorders(rgb_clip, right=pad_w, bottom=pad_h)");
                sb.AppendLine("    scale = 0.5 if w >= 2560 else 1.0");
                sb.AppendLine();
                sb.AppendLine("    backend = vsmlrt.Backend.TRT()");
                sb.AppendLine($"    backend.fp16 = {fp16Str}");
                sb.AppendLine($"    backend.device_id = {GpuDeviceId}");
                sb.AppendLine("    backend.use_cuda_graph = False");
                sb.AppendLine("    backend.static_shape = True");
                sb.AppendLine("    backend.builder_optimization_level = 1");
                sb.AppendLine("    backend.num_streams = 1");
                sb.AppendLine("    backend.log = True");
                sb.AppendLine($"    backend.engine_folder = r'{engineDir.Replace('/', '\\')}'");
                sb.AppendLine();
                sb.AppendLine($"    multi = {multi}");
                sb.AppendLine($"    interp_clip = vsmlrt.RIFE(rgb_clip, multi=multi, scale=scale, model=vsmlrt.RIFEModel.{modelEnum}, backend=backend, video_player=True)");
                sb.AppendLine();
                sb.AppendLine("    if pad_w > 0 or pad_h > 0:");
                sb.AppendLine("        interp_clip = core.std.Crop(interp_clip, right=pad_w, bottom=pad_h)");
                sb.AppendLine("    clip = core.resize.Bilinear(interp_clip, format=vs.YUV420P8, matrix_s='709')");
            }
            else if (level == InterpolationLevel.Nvof)
            {
                var pluginsAbs = Path.Combine(runtimeDir, "plugins");
                var nvofPlugin = Path.Combine(pluginsAbs, "vs_nvof.dll").Replace('\\', '/');
                var nvofPlugin2 = Path.Combine(pluginsAbs, "vapoursynth-nvof.dll").Replace('\\', '/');
                var ncnnPlugin = Path.Combine(pluginsAbs, "vsncnn.dll").Replace('\\', '/');
                var modelEnum = Model.Contains("4.14", StringComparison.OrdinalIgnoreCase) ? "v4_14"
                    : Model.Contains("4.26", StringComparison.OrdinalIgnoreCase) ? "v4_26"
                    : "v4_6";

                sb.AppendLine("    import os");
                sb.AppendLine($"    nvof_dll = r'{nvofPlugin.Replace('/', '\\')}'");
                sb.AppendLine($"    nvof_dll2 = r'{nvofPlugin2.Replace('/', '\\')}'");
                sb.AppendLine($"    ncnn_dll = r'{ncnnPlugin.Replace('/', '\\')}'");
                sb.AppendLine("    nvof_path = nvof_dll if os.path.isfile(nvof_dll) else (nvof_dll2 if os.path.isfile(nvof_dll2) else '')");
                sb.AppendLine("    if nvof_path:");
                sb.AppendLine("        core.std.LoadPlugin(nvof_path)");
                sb.AppendLine("        src = clip");
                sb.AppendLine("        src8 = clip if clip.format.id == vs.YUV420P8 else core.resize.Bilinear(clip, format=vs.YUV420P8)");
                sb.AppendLine($"        flow = core.nvof.GetFlow(src8, delta=1, chroma_motion=True, speed=1, get_cost=False, gpu={GpuDeviceId})");
                sb.AppendLine("        warped = core.nvof.Compensate(src, flow, delta=1)");
                sb.AppendLine("        mid = core.std.Merge(src, warped, 0.5)");
                sb.AppendLine("        clip = core.std.Interleave([src, mid])");
                sb.AppendLine("        if src.fps_num > 0 and src.fps_den > 0:");
                sb.AppendLine("            clip = core.std.AssumeFPS(clip, fpsnum=src.fps_num * 2, fpsden=src.fps_den)");
                sb.AppendLine("    elif os.path.isfile(ncnn_dll):");
                sb.AppendLine("        core.std.LoadPlugin(ncnn_dll)");
                sb.AppendLine("        import vsmlrt");
                sb.AppendLine("        rgb_clip = core.resize.Bilinear(clip, format=vs.RGBS, matrix_in_s='709')");
                sb.AppendLine("        w, h = rgb_clip.width, rgb_clip.height");
                sb.AppendLine("        pad_w = (32 - (w % 32)) % 32");
                sb.AppendLine("        pad_h = (32 - (h % 32)) % 32");
                sb.AppendLine("        if pad_w > 0 or pad_h > 0:");
                sb.AppendLine("            rgb_clip = core.std.AddBorders(rgb_clip, right=pad_w, bottom=pad_h)");
                sb.AppendLine("        backend = vsmlrt.Backend.NCNN_VK()");
                sb.AppendLine("        backend.fp16 = True");
                sb.AppendLine($"        backend.device_id = {GpuDeviceId}");
                sb.AppendLine("        scale = 0.5 if w >= 2560 else 1.0");
                sb.AppendLine($"        interp_clip = vsmlrt.RIFE(rgb_clip, multi=2, scale=scale, model=vsmlrt.RIFEModel.{modelEnum}, backend=backend, video_player=True)");
                sb.AppendLine("        if pad_w > 0 or pad_h > 0:");
                sb.AppendLine("            interp_clip = core.std.Crop(interp_clip, right=pad_w, bottom=pad_h)");
                sb.AppendLine("        clip = core.resize.Bilinear(interp_clip, format=vs.YUV420P8, matrix_s='709')");
                sb.AppendLine("    else:");
                sb.AppendLine("        raise RuntimeError('NVOF plugin and NCNN RIFE plugin are both missing')");
            }

            sb.AppendLine("except Exception as ex:");
            sb.AppendLine("    try:");
            sb.AppendLine($"        open(r'{Path.Combine(runtimeDir, "scripts", "last_error.txt")}', 'w', encoding='utf-8').write(repr(ex))");
            sb.AppendLine("    except Exception:");
            sb.AppendLine("        pass");
            sb.AppendLine("    clip = video_in");
            sb.AppendLine();
            sb.AppendLine("clip.set_output()");

            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));
            _logger?.LogInformation("Generated VapourSynth script for {Level} at {Path}", level, scriptPath);
            return scriptPath;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to generate VapourSynth script for {Level}", level);
            return null;
        }
    }

    private static bool HasRealModelWeights(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        try
        {
            return Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).Any(f =>
            {
                var ext = Path.GetExtension(f);
                return ext.Equals(".onnx", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".engine", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".trt", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".bin", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            return false;
        }
    }
}
