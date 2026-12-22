using System;
using System.Text.RegularExpressions;

namespace DlsiteCollector;

/// <summary>
/// DMM / FANZA 作品 ID（cid）の判定と URL からの抽出。英字のみ小文字へそろえる。
/// </summary>
internal static class DmmIds
{
    private static readonly Regex IdPattern = new("^[a-z0-9_]+$", RegexOptions.CultureInvariant);
    private static readonly Regex HasAlphaNum = new("[a-z0-9]", RegexOptions.CultureInvariant);
    private static readonly Regex CidQueryPattern = new("(?:^|[/?&])cid=([A-Za-z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DlsoftPathPattern = new("dlsoft\\.dmm\\.(?:co\\.jp|com)/detail/([A-Za-z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BookPathPattern = new("book\\.dmm\\.(?:co\\.jp|com)/product/\\d+/([A-Za-z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TryNormalize(string? raw, out string normalizedId)
    {
        normalizedId = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var candidate = raw.Trim().ToLowerInvariant();
        if (!IdPattern.IsMatch(candidate) || !HasAlphaNum.IsMatch(candidate))
        {
            return false;
        }

        normalizedId = candidate;
        return true;
    }

    public static bool TryExtractFromUrl(string? url, out string normalizedId)
    {
        normalizedId = "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var match = CidQueryPattern.Match(url);
        if (!match.Success)
        {
            match = DlsoftPathPattern.Match(url);
        }

        if (!match.Success)
        {
            match = BookPathPattern.Match(url);
        }

        if (!match.Success)
        {
            return false;
        }

        return TryNormalize(match.Groups[1].Value, out normalizedId);
    }
}
