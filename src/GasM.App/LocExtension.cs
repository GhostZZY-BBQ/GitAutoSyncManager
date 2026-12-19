using System.Windows.Data;
using System.Windows.Markup;
using GasM.Core.Localization;

namespace GasM.App;

/// <summary>
/// XAML 本地化标记扩展：{loc:Loc Key} 绑定到 L10n.Instance 的索引器。
/// 语言切换时 L10n 触发 PropertyChanged("Item[]")，所有使用该扩展的界面文本即时刷新，无需重建窗口。
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        // UseWindowsForms 会全局引入 System.Windows.Forms，其 Binding 与 WPF 的 System.Windows.Data.Binding 同名，故全限定。
        var binding = new System.Windows.Data.Binding($"[{Key}]")
        {
            Source = L10n.Instance,
            Mode = System.Windows.Data.BindingMode.OneWay,
        };
        return binding.ProvideValue(serviceProvider);
    }
}
