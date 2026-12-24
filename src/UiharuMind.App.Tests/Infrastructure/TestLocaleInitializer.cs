using System.Runtime.CompilerServices;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Infrastructure;

/// <summary>
/// 固定测试进程的界面语言为简体中文。
///
/// 测试里大量中文文案断言（确认框、状态栏、提示语）取自 <see cref="Loc.Text(string)"/>，
/// 其默认语言跟随系统 <see cref="System.Globalization.CultureInfo.CurrentCulture"/>：
/// 开发者本机是中文、CI（ubuntu-latest）是英文，同一份测试会得出两种结果。
/// 在模块初始化阶段钉成 zh-CN，让断言与运行机器无关；
/// 显式切换语言做本地化验证的测试自行 ApplyLanguage 并恢复，不受影响。
/// </summary>
internal static class TestLocaleInitializer
{
    [ModuleInitializer]
    internal static void Initialize() =>
        LocalizationManager.Instance.ApplyLanguage("zh-CN", save: false);
}
