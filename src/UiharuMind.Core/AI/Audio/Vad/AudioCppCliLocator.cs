using UiharuMind.Core.AI.Runtime.Backends;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 定位 audio.cpp CLI 可执行文件与 firered VAD 模型。两者都在在用引擎的安装目录 / 模型目录里；
/// 不改动 VAD 的模型注册（VAD 跑在 CLI 子进程，不进 server.json），定位逻辑收敛在这里。
/// </summary>
public static class AudioCppCliLocator
{
    /// <summary>CLI 相对安装目录的名字（按平台加扩展名）</summary>
    public static string CliFileName =>
        OperatingSystem.IsWindows() ? "audiocpp_cli.exe" : "audiocpp_cli";

    /// <summary>在用引擎安装目录里的 CLI 路径；找不到返回 null</summary>
    public static string? LocateCli(AudioCppEngine engine)
    {
        string? install = engine.Distribution.CurrentVersion?.InstallDirectory;
        if (string.IsNullOrEmpty(install) || !Directory.Exists(install)) return null;
        string candidate = Path.Combine(install, CliFileName);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// 本机 firered VAD gguf 路径（文件名含 firered 且含 vad，忽略大小写）；没有返回 null。
    /// 扫描 audio.cpp 模型根（引擎设置里的模型目录）与安装目录的常见子目录。
    /// </summary>
    public static string? LocateVadModel(AudioCppEngine engine)
    {
        string? root = ModelSettingConfig.Current.LocalModelPath;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        return Directory.EnumerateFiles(root, "*.gguf", SearchOption.AllDirectories)
            .FirstOrDefault(IsFireredVad);
    }

    private static bool IsFireredVad(string path)
    {
        string name = Path.GetFileName(path);
        return name.Contains("firered", StringComparison.OrdinalIgnoreCase) &&
               name.Contains("vad", StringComparison.OrdinalIgnoreCase);
    }
}
