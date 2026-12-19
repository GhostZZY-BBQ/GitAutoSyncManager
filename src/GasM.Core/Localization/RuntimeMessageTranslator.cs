using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GasM.Core.Localization;

/// <summary>
/// 运行时消息翻译器：把 Core 生成并可能已持久化（历史表/设置表）的消息模板，
/// 从任一支持语言转换为当前语言。只识别 <c>Msg_</c> 前缀的受控模板；
/// 用户数据、路径、仓库名、数字、时间与 Git 原始输出作为占位符原样保留，
/// 无法识别的文本原样返回（绝不改写）。
/// </summary>
internal static class RuntimeMessageTranslator
{
    private sealed record TemplateRule(string Key, TemplatePattern Zh, TemplatePattern En, int Weight);

    private sealed class TemplatePattern
    {
        public required string Text { get; init; }
        public required Regex Regex { get; init; }
        public required int[] PlaceholderIndexes { get; init; }
    }

    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Lazy<TemplateRule[]> Rules = new(BuildRules, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Translate(string? message, string targetLanguage) => Translate(message, targetLanguage, depth: 2);

    private static string Translate(string? message, string targetLanguage, int depth)
    {
        if (string.IsNullOrEmpty(message)) return message ?? string.Empty;

        // 已是目标语言的模板：直接返回原文（避免不必要重建与格式漂移）。
        if (MatchesAny(message, targetLanguage)) return message;

        string other = targetLanguage == L10n.English ? L10n.Chinese : L10n.English;
        foreach (TemplateRule rule in Rules.Value)
        {
            TemplatePattern? source = other == L10n.English ? rule.En : rule.Zh;
            if (!source.Regex.IsMatch(message)) continue;
            Match m = source.Regex.Match(message);
            string[] args = new string[MaxPlaceholder(source.PlaceholderIndexes) + 1];
            for (int i = 0; i < source.PlaceholderIndexes.Length; i++)
                args[source.PlaceholderIndexes[i]] = m.Groups[i + 1].Value;
            if (depth > 0)
            {
                for (int i = 0; i < args.Length; i++)
                    args[i] = Translate(args[i], targetLanguage, depth - 1);
            }
            string template = targetLanguage == L10n.English ? rule.En.Text : rule.Zh.Text;
            return FormatTemplate(template, args);
        }
        return message;
    }

    private static bool MatchesAny(string message, string language)
    {
        foreach (TemplateRule rule in Rules.Value)
        {
            TemplatePattern pattern = language == L10n.English ? rule.En : rule.Zh;
            if (pattern.Regex.IsMatch(message)) return true;
        }
        return false;
    }

    private static int MaxPlaceholder(int[] indexes)
    {
        int max = -1;
        foreach (int i in indexes) if (i > max) max = i;
        return max;
    }

    private static TemplateRule[] BuildRules()
    {
        var rules = new List<TemplateRule>();
        foreach (var pair in L10nZhCn.Strings)
        {
            if (!pair.Key.StartsWith("Msg_", StringComparison.Ordinal)) continue;
            if (!L10nEn.Strings.TryGetValue(pair.Key, out string? en)) continue;
            rules.Add(new TemplateRule(pair.Key, Compile(pair.Value), Compile(en), LiteralWeight(pair.Value + en)));
        }
        // 更具体的模板（字面量更长）优先，避免泛化模板抢先吞掉具体消息。
        return rules.OrderByDescending(r => r.Weight).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();
    }

    private static int LiteralWeight(string text) => PlaceholderRegex.Replace(text, "").Length;

    private static TemplatePattern Compile(string template)
    {
        var literals = new List<string>();
        var indexes = new List<int>();
        var regex = new StringBuilder("^");
        int last = 0;
        foreach (Match m in PlaceholderRegex.Matches(template))
        {
            literals.Add(template[last..m.Index]);
            int idx = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            indexes.Add(idx);
            regex.Append(Regex.Escape(template[last..m.Index]));
            regex.Append("(.+?)");
            last = m.Index + m.Length;
        }
        regex.Append(Regex.Escape(template[last..]));
        regex.Append('$');
        return new TemplatePattern
        {
            Text = template,
            Regex = new Regex(regex.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant),
            PlaceholderIndexes = indexes.ToArray(),
        };
    }

    private static string FormatTemplate(string template, string[] args)
    {
        return PlaceholderRegex.Replace(template, m =>
        {
            int idx = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return idx >= 0 && idx < args.Length ? args[idx] ?? string.Empty : m.Value;
        });
    }
}
