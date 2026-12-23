using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// Windows 的 ROCm/HIP 引擎包（ggml-hip.dll）除自身带的 amdhip64 外，还要 ROCm 运行时的 hipblas.dll / rocblas.dll
/// 与设备 kernel（默认包不带，需另装 ROCm SDK 10.0.0 运行时）。这里把运行时 DLL 目录拼进子进程 PATH，让它能动态加载 hip 后端
/// </summary>
public static class AudioCppRocmRuntime
{
    private const string HipBackend = "hip";
    private const int MaxScanDepth = 4; //虚拟环境根 → Lib/site-packages/_rocm_sdk_xxx/bin 恰好 4 层

    private static readonly string[] VenvBinPaths = //pip 安装的 ROCm SDK 运行时（TheRock）已知布局
    [
        Path.Combine("Lib", "site-packages", "_rocm_sdk_core", "bin"),
        Path.Combine("Lib", "site-packages", "_rocm_sdk_libraries", "bin")
    ];

    /// <summary>
    /// hip 后端要注入的环境变量；其他后端或找不到运行时返回 null（找不到会记 Warning）
    /// </summary>
    /// <param name="backend">server.json 的 backend</param>
    /// <param name="configuredRoot">设置里的 ROCm 运行时目录；null 走环境变量</param>
    /// <returns>环境变量；不需要或找不到为 null</returns>
    public static IReadOnlyDictionary<string, string>? BuildEnvironment(string backend, string? configuredRoot)
    {
        if (!string.Equals(backend, HipBackend, StringComparison.OrdinalIgnoreCase)) return null;
        string[] dirs = ResolveBinDirectories(configuredRoot);
        if (dirs.Length == 0)
        {
            Log.Warning("audio.cpp hip backend selected but no ROCm runtime found " +
                        "(need amdhip64_*.dll, hipblas.dll and rocblas.dll); set RocmRuntimePath or ROCM_HOME");
            return null;
        }

        string existing = Environment.GetEnvironmentVariable("PATH") ?? "";
        string path = string.Join(Path.PathSeparator, dirs) +
                      (existing.Length == 0 ? "" : Path.PathSeparator + existing);
        return new Dictionary<string, string> { ["PATH"] = path };
    }

    /// <summary>
    /// 找含 ROCm 运行时 DLL 的目录：一组放 amdhip64，一组放 hipblas / rocblas；找不到返回空
    /// </summary>
    /// <param name="configuredRoot">设置里的目录；null 或为空时读环境变量</param>
    /// <returns>要加进 PATH 的目录</returns>
    public static string[] ResolveBinDirectories(string? configuredRoot)
    {
        foreach (string root in CandidateRoots(configuredRoot))
        {
            string[] dirs = ResolveUnderRoot(root);
            if (dirs.Length > 0) return dirs;
        }

        return [];
    }

    private static IEnumerable<string> CandidateRoots(string? configuredRoot)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        string?[] roots =
        [
            configuredRoot?.Trim().Trim('"'),
            Environment.GetEnvironmentVariable("ROCM_HOME"),
            Environment.GetEnvironmentVariable("ROCM_PATH"),
            Environment.GetEnvironmentVariable("HIP_PATH")
        ];
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(root!.Trim().Trim('"'));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(full)) yield return full;
        }
    }

    private static string[] ResolveUnderRoot(string root)
    {
        if (!Directory.Exists(root)) return [];

        //先试已知布局，避免每次启动都遍历虚拟环境
        string core = Path.Combine(root, VenvBinPaths[0]);
        string libs = Path.Combine(root, VenvBinPaths[1]);
        if (HasFile(core, "amdhip64*.dll") && HasHipBlas(libs)) return [core, libs];

        string? coreDir = null;
        string? libsDir = null;
        foreach (string dir in EnumerateDirectories(root, MaxScanDepth))
        {
            if (coreDir == null && HasFile(dir, "amdhip64*.dll")) coreDir = dir;
            if (libsDir == null && HasHipBlas(dir)) libsDir = dir;
            if (coreDir != null && libsDir != null) return coreDir == libsDir ? [coreDir] : [coreDir, libsDir];
        }

        return [];
    }

    private static bool HasHipBlas(string dir) =>
        File.Exists(Path.Combine(dir, "hipblas.dll")) && File.Exists(Path.Combine(dir, "rocblas.dll"));

    private static bool HasFile(string dir, string pattern)
    {
        try
        {
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, pattern).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateDirectories(string root, int maxDepth)
    {
        Queue<(string Path, int Depth)> queue = new();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            (string path, int depth) = queue.Dequeue();
            yield return path;
            if (depth >= maxDepth) continue;

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string child in children) queue.Enqueue((child, depth + 1));
        }
    }
}
