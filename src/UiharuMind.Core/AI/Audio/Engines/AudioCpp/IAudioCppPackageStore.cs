using UiharuMind.Core.AI.Models.Sources;
using UiharuMind.Core.Core.DownloadHelper;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// audio.cpp 模型包的本地存储与下载：判断装没装、走下载队列排队、定位与删除包目录。
/// 界面数据只依赖这组操作，应用里由 <see cref="AudioCppPackageStore"/> 实现
/// </summary>
public interface IAudioCppPackageStore
{
    /// <summary>
    /// 语音模型的根目录（模型目录下的 audio.cpp）
    /// </summary>
    string RootDirectory { get; }

    /// <summary>
    /// 包在本地的目录
    /// </summary>
    /// <param name="package">包</param>
    /// <returns>包目录</returns>
    string PackageDirectory(AudioCppPackage package);

    /// <summary>
    /// 装齐了没有：包标记在、标记里记的文件都在
    /// </summary>
    /// <param name="package">包</param>
    /// <returns>装好了为 true</returns>
    bool IsInstalled(AudioCppPackage package);

    /// <summary>
    /// 包里各文件的大小与校验值（同一仓库只列一次）
    /// </summary>
    /// <param name="package">包</param>
    /// <param name="cancellationToken">取消</param>
    /// <returns>包里的远端文件；仓库里缺的不列</returns>
    Task<IReadOnlyList<ModelRepoFile>> GetFilesAsync(AudioCppPackage package,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 排队下载一个包；已有且大小对得上的文件不排
    /// </summary>
    /// <param name="package">包</param>
    /// <param name="onInstalled">全部文件齐了、标记写好之后调一次（在下载线程上）</param>
    /// <param name="cancellationToken">取消（只管列文件这一步）</param>
    /// <returns>排进去的下载项；全都已有时为空</returns>
    Task<IReadOnlyList<DownloadJob>> EnqueueAsync(AudioCppPackage package, Func<Task>? onInstalled = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 删掉一个装好的包：标记里记的文件、标记本身，以及删空了的目录
    /// </summary>
    /// <param name="package">包</param>
    /// <returns>实际删掉的文件</returns>
    IReadOnlyList<string> Delete(AudioCppPackage package);

    /// <summary>
    /// 按扫描到的模型文件删它所在的包
    /// </summary>
    /// <param name="modelPath">gguf 文件</param>
    /// <returns>实际删掉的文件</returns>
    IReadOnlyList<string> DeleteContaining(string modelPath);
}
