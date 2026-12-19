using System.ComponentModel;
using System.Globalization;
using GasM.Core.Data;

namespace GasM.Core.Localization;

/// <summary>
/// 本地化通知源（供 WPF 绑定使用）：索引器返回当前语言的文本。
/// 语言切换时由 <see cref="L10n"/> 触发 PropertyChanged("Item[]")，所有 XAML 绑定即时刷新。
/// </summary>
public sealed class L10nNotifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => L10n.T(key);

    internal void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
}

/// <summary>
/// GasM 统一本地化入口：简体中文（默认）与 English。
/// 资源集中在 L10nZhCn / L10nEn；UI 与 Core 运行时消息都经由此处取文本，
/// 不在各处散落语言判断。无效语言值一律回退简体中文。
/// </summary>
public static class L10n
{
    public const string Chinese = "zh-CN";
    public const string English = "en";

    /// <summary>设置表中保存界面语言的键（SettingsRepository）。</summary>
    public const string LanguageSettingKey = "ui.language";

    private static readonly object Gate = new();
    private static string _current = Chinese;

    /// <summary>WPF 绑定源：{Binding [Key], Source={x:Static loc:L10n.Instance}}。</summary>
    public static L10nNotifier Instance { get; } = new();

    /// <summary>语言实际发生变化时触发（UI 刷新动态文本用）。</summary>
    public static event Action? LanguageChanged;

    public static string Current
    {
        get { lock (Gate) return _current; }
    }

    public static bool IsEnglish => Current == English;

    /// <summary>
    /// 规范化语言值：仅接受简体中文与 English 的已知写法；其余（null/空/未知）一律回退中文。
    /// 返回 false 表示输入无效（已被回退）。
    /// </summary>
    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = Chinese;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string v = value.Trim();
        if (v.Equals("en", StringComparison.OrdinalIgnoreCase) ||
            v.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
        {
            normalized = English;
            return true;
        }
        if (v.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("zh-cn", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("zh-hans", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("zh-hans-cn", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("zh-sg", StringComparison.OrdinalIgnoreCase))
        {
            normalized = Chinese;
            return true;
        }
        return false;
    }

    public static string Normalize(string? value) =>
        TryNormalize(value, out string normalized) ? normalized : Chinese;

    /// <summary>切换到指定语言（无效值回退中文）；返回最终生效的语言代码。</summary>
    public static string SetLanguage(string? value)
    {
        string normalized = Normalize(value);
        bool changed;
        lock (Gate)
        {
            changed = _current != normalized;
            _current = normalized;
        }
        ApplyCulture(normalized);
        if (changed)
        {
            try { LanguageChanged?.Invoke(); } catch { /* 订阅者异常不影响语言切换 */ }
            Instance.RaiseAll();
        }
        return normalized;
    }

    private static void ApplyCulture(string code)
    {
        try
        {
            var culture = new CultureInfo(code);
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }
        catch { /* 区域文化不可用时仅使用字典语言，不影响功能 */ }
    }

    /// <summary>按当前语言返回文本；键缺失时返回键名本身（便于发现遗漏）。</summary>
    public static string T(string key) =>
        TryLookup(key, Current, out string value) ? value : key;

    /// <summary>按当前语言取模板并格式化（InvariantCulture，保证数字与占位符稳定）。</summary>
    public static string F(string key, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, T(key), args);

    /// <summary>键是否存在于两种语言资源中。</summary>
    public static bool HasKey(string key) =>
        L10nZhCn.Strings.ContainsKey(key) && L10nEn.Strings.ContainsKey(key);

    /// <summary>全部语言资源键（测试与维护用）。</summary>
    public static IReadOnlyCollection<string> Keys => L10nZhCn.Strings.Keys;

    internal static bool TryLookup(string key, string language, out string value)
    {
        if (language == English)
            return L10nEn.Strings.TryGetValue(key, out value!);
        return L10nZhCn.Strings.TryGetValue(key, out value!);
    }

    /// <summary>读取设置表中的语言并应用；缺失或无效值回退简体中文。</summary>
    public static string LoadFromSettings(SettingsRepository settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return SetLanguage(settings.Get(LanguageSettingKey));
    }

    /// <summary>保存语言选择（规范化后写入设置表）并立即应用。</summary>
    public static string SaveToSettings(SettingsRepository settings, string? value)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string normalized = SetLanguage(value);
        settings.Set(LanguageSettingKey, normalized);
        return normalized;
    }

    /// <summary>
    /// 本地化运行时消息：把按任一支持语言生成的消息模板转换为当前语言；
    /// 无法识别的内容（用户数据、路径、Git 原始输出等）原样返回，绝不改写。
    /// </summary>
    public static string Runtime(string? message) =>
        RuntimeMessageTranslator.Translate(message, Current);
}
