using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.DownloadHelper;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 实时语音所需两个 audio.cpp 模型包（流式 VAD 与语义判停）的安装状态与下载
/// </summary>
public partial class RealtimeVoiceSettingsViewData
{
    private static readonly RealtimeModelSlot[] ModelSlots =
    [
        new("firered_vad", "firered_stream_vad_f32", "FireRed Stream-VAD"),
        new("smart_turn", "smart_turn_v3_2_f32", "Smart Turn v3.2")
    ];

    private readonly Dictionary<DownloadJob, JobTracking> _trackedJobs = []; //在途下载项与回调
    private AudioCppEngine? _engine;
    private IAudioCppPackageStore? _store;
    private Action<Action> _post = action => UiDispatcher.FireAndForget(action);
    private RealtimeModelState[] _modelStates = [];
    private bool _hasRefreshed;
    private bool _isEnqueueing;
    private bool _isDisposed;
    private int _stateVersion; //并发刷新/安装回调只让最新一次状态落地

    /// <summary>FireRed Stream-VAD 的安装状态文案</summary>
    public string VadModelStatus => ModelStatusText(0);

    /// <summary>Smart Turn v3.2 的安装状态文案</summary>
    public string SmartTurnModelStatus => ModelStatusText(1);

    /// <summary>下载按钮文案：下载 / 下载中… / 已安装</summary>
    public string RealtimeModelActionText
    {
        get
        {
            if (AllRealtimeModelsInstalled) return Loc.Text(LangKey.RealtimeModelsInstalled);
            return IsRealtimeModelsDownloading
                ? Loc.Text(LangKey.RealtimeModelsDownloading)
                : Loc.Text(LangKey.RealtimeModelsDownload);
        }
    }

    /// <summary>是否正在入队或还有实时语音模型包在下载</summary>
    public bool IsRealtimeModelsDownloading => _isEnqueueing || _trackedJobs.Count > 0;

    /// <summary>两个包未装齐且没有在下载时可点下载</summary>
    public bool CanDownloadRealtimeModels =>
        _engine != null && _store != null && !IsRealtimeModelsDownloading && !AllRealtimeModelsInstalled;

    private bool AllRealtimeModelsInstalled =>
        _modelStates.Length == ModelSlots.Length && _modelStates.All(x => x.Package != null && x.IsInstalled);

    private void InitializeRealtimeModels(AudioCppEngine? engine, IAudioCppPackageStore? store, Action<Action>? post)
    {
        _engine = engine;
        _store = store;
        if (post != null) _post = post;
        _modelStates = ModelSlots
            .Select(x => new RealtimeModelState(x.Family, x.PackageId, x.Label, null, false))
            .ToArray();
        NotifyModelState();
    }

    /// <summary>
    /// 重新读引擎 spec 与本机安装状态；进入设置页时调一次
    /// </summary>
    public async Task RefreshAsync()
    {
        if (_engine == null || _store == null)
        {
            _hasRefreshed = true;
            NotifyModelState();
            return;
        }

        AudioCppEngine engine = _engine;
        IAudioCppPackageStore store = _store;
        int version = ++_stateVersion;
        try
        {
            (AudioCppPackage? Package, bool Installed)[] resolved = await Task.Run(async () =>
            {
                if (engine.Distribution.CurrentVersion == null)
                    await engine.Distribution.ScanAsync().ConfigureAwait(false);
                IReadOnlyList<AudioCppFamily> families = engine.Models.GetFamilies();
                string? specsDirectory = engine.Models.GetSpecsDirectory();
                (AudioCppPackage? Package, bool Installed)[] result = new (AudioCppPackage?, bool)[ModelSlots.Length];
                for (int i = 0; i < ModelSlots.Length; i++)
                {
                    RealtimeModelSlot slot = ModelSlots[i];
                    AudioCppPackage? package = families.FirstOrDefault(x => x.Family == slot.Family)?
                        .Packages.FirstOrDefault(x => x.Id == slot.PackageId);
                    if (package == null && specsDirectory != null)
                        package = AudioCppModelCatalog.FindPackage(specsDirectory, slot.Family, slot.PackageId);
                    result[i] = (package, package != null && store.IsInstalled(package));
                }

                return result;
            });

            if (_isDisposed || version != _stateVersion) return;
            for (int i = 0; i < _modelStates.Length; i++)
                _modelStates[i] = _modelStates[i] with { Package = resolved[i].Package, IsInstalled = resolved[i].Installed };
            _hasRefreshed = true;
            NotifyModelState();
        }
        catch (Exception e)
        {
            Log.Warning($"Refresh realtime voice models failed: {e.Message}");
            if (_isDisposed || version != _stateVersion) return;
            _hasRefreshed = true;
            NotifyModelState();
        }
    }

    /// <summary>
    /// 下载尚未安装的实时语音模型包；已装好的跳过，缺包或下载失败弹出提示
    /// </summary>
    [RelayCommand]
    private async Task DownloadRealtimeModelsAsync()
    {
        if (_engine == null || _store == null || _isEnqueueing || IsRealtimeModelsDownloading) return;
        _isEnqueueing = true;
        NotifyModelState();
        try
        {
            await RefreshAsync();
            if (AllRealtimeModelsInstalled) return;

            string[] missing = _modelStates.Where(x => x.Package == null).Select(x => x.Label).ToArray();
            if (missing.Length > 0)
            {
                Log.Warning($"Realtime voice model packages missing in engine spec: {string.Join(", ", missing)}");
                _messages?.ShowNotification(
                    Loc.Text(LangKey.RealtimeModelsMissingPackage, string.Join(", ", missing)),
                    severity: MessageSeverity.Error);
            }

            foreach (RealtimeModelState state in _modelStates.Where(x => x.Package != null && !x.IsInstalled).ToArray())
            {
                AudioCppPackage package = state.Package!;
                string family = state.Family;
                try
                {
                    IReadOnlyList<DownloadJob> jobs = await _store.EnqueueAsync(package, () =>
                    {
                        _post(() => OnModelInstalled(family));
                        return Task.CompletedTask;
                    });
                    TrackJobs(family, jobs);
                    RefreshSlotInstalled(family);
                }
                catch (Exception e)
                {
                    Log.Warning($"Download realtime voice model failed: {package.Id}, {e.Message}");
                    _messages?.ShowNotification(
                        Loc.Text(LangKey.RealtimeModelsDownloadFailed, state.Label, e.Message),
                        severity: MessageSeverity.Error);
                }
            }
        }
        finally
        {
            _isEnqueueing = false;
            NotifyModelState();
        }
    }

    private void TrackJobs(string family, IReadOnlyList<DownloadJob> jobs)
    {
        foreach (DownloadJob job in jobs)
        {
            if (job.State == EDownloadJobState.Failed)
            {
                ReportJobFailed(family, job);
                continue;
            }
            if (job.State == EDownloadJobState.Completed || _trackedJobs.ContainsKey(job)) continue;
            PropertyChangedEventHandler handler = (_, e) =>
            {
                if (e.PropertyName == nameof(DownloadJob.State))
                    _post(() => OnJobStateChanged(family, job));
            };
            job.PropertyChanged += handler;
            _trackedJobs.Add(job, new JobTracking(family, handler));
        }

        NotifyModelState();
    }

    private void OnJobStateChanged(string family, DownloadJob job)
    {
        if (_isDisposed || !_trackedJobs.ContainsKey(job)) return;
        if (job.State == EDownloadJobState.Failed)
        {
            DetachJob(job);
            ReportJobFailed(family, job);
            NotifyModelState();
        }
        else if (job.State == EDownloadJobState.Completed)
        {
            DetachJob(job);
            RefreshSlotInstalled(family);
            NotifyModelState();
        }
    }

    private void ReportJobFailed(string family, DownloadJob job)
    {
        Log.Warning($"Realtime voice model download failed: {job.Name}, {job.Error?.Message}");
        _messages?.ShowNotification(
            Loc.Text(LangKey.RealtimeModelsDownloadFailed, LabelOf(family), job.Error?.Message ?? ""),
            severity: MessageSeverity.Error);
    }

    private void OnModelInstalled(string family)
    {
        if (_isDisposed) return;
        RefreshSlotInstalled(family);
    }

    private void RefreshSlotInstalled(string family)
    {
        int index = Array.FindIndex(ModelSlots, x => x.Family == family);
        if (index < 0 || _store == null || _modelStates.Length <= index) return;
        RealtimeModelState state = _modelStates[index];
        if (state.Package == null) return;
        bool installed = _store.IsInstalled(state.Package);
        if (installed == state.IsInstalled) return;
        _modelStates[index] = state with { IsInstalled = installed };
        _stateVersion++;
        NotifyModelState();
    }

    private string ModelStatusText(int index)
    {
        if (!_hasRefreshed) return Loc.Text(LangKey.RealtimeModelsChecking);
        if (index >= _modelStates.Length) return Loc.Text(LangKey.RealtimeModelsMissing);
        RealtimeModelState state = _modelStates[index];
        if (state.IsInstalled) return Loc.Text(LangKey.RealtimeModelsInstalled);
        if (state.Package == null) return Loc.Text(LangKey.RealtimeModelsMissing);
        return IsJobFor(state.Family) ? Loc.Text(LangKey.RealtimeModelsDownloading) : Loc.Text(LangKey.RealtimeModelsNotInstalled);
    }

    private bool IsJobFor(string family) => _trackedJobs.Values.Any(x => x.Family == family);

    private static string LabelOf(string family) =>
        ModelSlots.FirstOrDefault(x => x.Family == family)?.Label ?? family;

    private void DetachJob(DownloadJob job)
    {
        if (!_trackedJobs.Remove(job, out JobTracking tracking)) return;
        job.PropertyChanged -= tracking.Handler;
    }

    private void NotifyModelState()
    {
        OnPropertyChanged(nameof(VadModelStatus));
        OnPropertyChanged(nameof(SmartTurnModelStatus));
        OnPropertyChanged(nameof(RealtimeModelActionText));
        OnPropertyChanged(nameof(IsRealtimeModelsDownloading));
        OnPropertyChanged(nameof(CanDownloadRealtimeModels));
    }

    /// <summary>
    /// 解绑仍在下载的队列事件；页面数据销毁时调用
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        foreach (DownloadJob job in _trackedJobs.Keys.ToArray()) DetachJob(job);
    }

    private sealed record RealtimeModelSlot(string Family, string PackageId, string Label);

    private sealed record RealtimeModelState(
        string Family, string PackageId, string Label, AudioCppPackage? Package, bool IsInstalled);

    private sealed record JobTracking(string Family, PropertyChangedEventHandler Handler);
}
