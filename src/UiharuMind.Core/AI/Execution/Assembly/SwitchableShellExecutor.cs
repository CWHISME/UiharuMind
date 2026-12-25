/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 每次调用现取工作目录、再委托给 <see cref="LocalShellExecutor"/> 的执行器。
/// 上游的工作目录在构造时定死、无运行时切换口子；本仓选 Stateless，每条命令本就是新进程，
/// 按目录缓存执行器即可，既无常驻 shell 残留，工具名与 schema 又与上游逐字一致（前缀缓存不失效）。
/// </summary>
internal sealed class SwitchableShellExecutor : ShellExecutor
{
    private readonly Func<string> _workingDirectorySource; //活的有效工作目录源
    private readonly IReadOnlyDictionary<string, string?>? _environment; //追加环境变量
    private readonly string? _shellBinaryPath; //显式 shell 路径；空则跟随系统默认
    private readonly ConcurrentDictionary<string, LocalShellExecutor> _byDirectory; //按工作目录缓存的内层执行器
    private readonly string _resolvedShellBinary; //解析出的 shell；不随工作目录变

    /// <summary>按活目录源构造</summary>
    /// <param name="workingDirectorySource">每次现取的有效工作目录</param>
    /// <param name="environment">追加环境变量，可空</param>
    /// <param name="shellBinaryPath">显式 shell 路径；空则跟随系统默认</param>
    public SwitchableShellExecutor(Func<string> workingDirectorySource,
        IReadOnlyDictionary<string, string?>? environment, string? shellBinaryPath = null)
    {
        _workingDirectorySource = workingDirectorySource;
        _environment = environment;
        _shellBinaryPath = shellBinaryPath;
        _byDirectory = new ConcurrentDictionary<string, LocalShellExecutor>(DirectoryComparer);
        LocalShellExecutor probe = Create(workingDirectorySource());
        _resolvedShellBinary = probe.ResolvedShellBinary;
    }

    /// <summary>实际解析出来的 shell 可执行路径（与工具描述同源）</summary>
    public string ResolvedShellBinary => _resolvedShellBinary;

    /// <inheritdoc />
    public override Task<ShellResult> RunAsync(string command, CancellationToken cancellationToken = default) =>
        ExecutorForCurrentDirectory().RunAsync(command, cancellationToken);

    /// <summary>
    /// 与 <see cref="LocalShellExecutor.AsAIFunction"/> 逐字同形：参数名、参数描述与审批包装都不变，
    /// 差别只在调用时经 <see cref="RunAsync"/> 现取目录
    /// </summary>
    /// <param name="name">工具名</param>
    /// <param name="description">工具描述</param>
    /// <param name="requireApproval">是否套审批</param>
    /// <returns>模型可调用的 shell 工具</returns>
    public override AIFunction AsAIFunction(string name = "run_shell", string? description = null,
        bool requireApproval = true)
    {
        AIFunction fn = AIFunctionFactory.Create(
            async ([Description("The shell command to execute.")] string command,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    ShellResult result = await RunAsync(command, cancellationToken).ConfigureAwait(false);
                    return result.FormatForModel();
                }
                catch (ShellCommandRejectedException ex)
                {
                    return ex.Message;
                }
            },
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description ?? string.Empty,
            });
        return requireApproval ? new ApprovalRequiredAIFunction(fn) : fn;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        foreach (LocalShellExecutor executor in _byDirectory.Values)
            await executor.DisposeAsync().ConfigureAwait(false);
        _byDirectory.Clear();
    }

    private LocalShellExecutor ExecutorForCurrentDirectory() =>
        _byDirectory.GetOrAdd(_workingDirectorySource(), Create);

    private LocalShellExecutor Create(string directory) => new(new LocalShellExecutorOptions
    {
        Mode = ShellMode.Stateless,
        WorkingDirectory = directory,
        Environment = ShellExecutorFactory.BuildEnvironment(_environment),
        Timeout = ShellExecutorFactory.CommandTimeout,
        Shell = string.IsNullOrWhiteSpace(_shellBinaryPath) ? null : _shellBinaryPath,
    });

    private static StringComparer DirectoryComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
