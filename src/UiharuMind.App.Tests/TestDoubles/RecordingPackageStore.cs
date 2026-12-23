using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Models.Sources;
using UiharuMind.Core.Core.DownloadHelper;

namespace UiharuMind.App.Tests.TestDoubles;

/// <summary>
/// 包存储替身：记下每次 Enqueue 请求，可按预设宣称装好了哪些包或让 Enqueue 抛错；不碰磁盘与下载队列
/// </summary>
internal sealed class RecordingPackageStore : IAudioCppPackageStore
{
    private readonly HashSet<string> _installed = new(StringComparer.Ordinal);

    /// <summary>按先后记下请求入队的包</summary>
    public List<AudioCppPackage> EnqueueCalls { get; } = [];

    /// <summary>非 null 时 EnqueueAsync 抛它</summary>
    public Exception? EnqueueError { get; set; }

    /// <summary>自定义入队行为（如返回下载项）；不给返回空列表</summary>
    public Func<AudioCppPackage, Func<Task>?, Task<IReadOnlyList<DownloadJob>>>? OnEnqueue { get; set; }

    public string RootDirectory => "";

    public string PackageDirectory(AudioCppPackage package) => package.TargetDirectory;

    public bool IsInstalled(AudioCppPackage package) => _installed.Contains(package.Id);

    /// <summary>把包标成已安装</summary>
    /// <param name="packageIds">包 id</param>
    public void MarkInstalled(params string[] packageIds)
    {
        foreach (string id in packageIds) _installed.Add(id);
    }

    public Task<IReadOnlyList<ModelRepoFile>> GetFilesAsync(AudioCppPackage package,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelRepoFile>>([]);

    public Task<IReadOnlyList<DownloadJob>> EnqueueAsync(AudioCppPackage package, Func<Task>? onInstalled = null,
        CancellationToken cancellationToken = default)
    {
        EnqueueCalls.Add(package);
        if (EnqueueError != null) return Task.FromException<IReadOnlyList<DownloadJob>>(EnqueueError);
        return OnEnqueue != null
            ? OnEnqueue(package, onInstalled)
            : Task.FromResult<IReadOnlyList<DownloadJob>>([]);
    }

    public IReadOnlyList<string> Delete(AudioCppPackage package) => [];

    public IReadOnlyList<string> DeleteContaining(string modelPath) => [];
}
