using GasM.Core.Localization;

namespace GasM.Core.Update;

/// <summary>
/// 语义版本号（major.minor.patch[-prerelease]）：可比较、可解析。
/// 解析接受可选 v/V 前缀（GitHub tag 惯例）与省略 patch（"1.2" 等价 "1.2.0"）。
/// </summary>
public readonly record struct UpdateVersion(int Major, int Minor, int Patch, string? Prerelease)
    : IComparable<UpdateVersion>
{
    /// <summary>尝试解析版本字符串；任何非法输入返回 false 且不抛异常。</summary>
    public static bool TryParse(string? text, out UpdateVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s[1..];

        string? prerelease = null;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = s[(dash + 1)..];
            s = s[..dash];
            if (prerelease.Length == 0) return false; // "1.0.0-" 非法
        }

        string[] parts = s.Split('.');
        if (parts.Length is < 1 or > 3) return false;

        int[] nums = new int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int n) || n < 0) return false;
            nums[i] = n;
        }

        version = new UpdateVersion(nums[0], nums[1], nums[2], prerelease);
        return true;
    }

    /// <summary>解析版本字符串；非法输入抛出 FormatException（用于已知合法的场合）。</summary>
    public static UpdateVersion Parse(string text) =>
        TryParse(text, out UpdateVersion v) ? v : throw new FormatException(L10n.F("Msg_Update_InvalidVersion", text));

    /// <summary>语义化比较：major → minor → patch → 预发布（正式版高于预发布，预发布间按字符串序）。</summary>
    public int CompareTo(UpdateVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (Prerelease is null && other.Prerelease is null) return 0;
        if (Prerelease is null) return 1;  // 正式版 > 预发布
        if (other.Prerelease is null) return -1;
        return string.CompareOrdinal(Prerelease, other.Prerelease);
    }

    public override string ToString() =>
        Prerelease is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Prerelease}";
}
