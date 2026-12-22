using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalGameCatalog.Core
{
    /// <summary>
    /// AI パーソナルデータ CSV 出力用の1作品。購入元ストア・ID・URL・インストール先・自由記述メモは構造的に保持しない。
    /// </summary>
    public sealed class PersonalDataGameRecord
    {
        public string Title { get; set; } = "";

        public string? Developer { get; set; }

        public string? ReleaseDate { get; set; }

        public string? AddedDate { get; set; }

        public int? UserScore { get; set; }

        public bool Favorite { get; set; }

        public string? CompletionStatus { get; set; }

        public IReadOnlyList<string> Categories { get; set; } = Array.Empty<string>();

        public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// 購入元ストア情報を含まない 9 列の AI 向けパーソナルデータ CSV を生成する。
    /// </summary>
    public static class PersonalDataCsvExporter
    {
        public const string HeaderLine = "title,developer,release_date,added_date,user_score,favorite,completion_status,categories,tags";

        private static readonly Regex StoreProductIdPattern = new(
            "^(?:(?:rj|vj|bj)\\d{4,}|d_\\d+|[a-z][a-z0-9]*_\\d{4,})$",
            RegexOptions.CultureInvariant);

        private static readonly Regex BoothWordPattern = new(
            "(?<![a-z0-9])booth(?![a-z0-9])",
            RegexOptions.CultureInvariant);

        public static string FormatCsv(
            IEnumerable<PersonalDataGameRecord> records,
            IEnumerable<string>? additionalStoreNames = null,
            IEnumerable<string>? additionalStoreIds = null)
        {
            if (records is null)
            {
                throw new ArgumentNullException(nameof(records));
            }

            var dynamicStoreTokens = NormalizeStoreTokens(additionalStoreNames);
            var dynamicStoreIds = NormalizeExactIds(additionalStoreIds);
            var ordered = records
                .Where(record => record != null)
                .OrderBy(record => string.IsNullOrWhiteSpace(record.AddedDate) ? 1 : 0)
                .ThenBy(record => record.AddedDate ?? "", StringComparer.Ordinal)
                .ThenBy(record => record.Title ?? "", StringComparer.Ordinal)
                .ThenBy(record => record.Developer ?? "", StringComparer.Ordinal)
                .ToList();

            var builder = new StringBuilder();
            builder.Append(HeaderLine).Append('\n');
            foreach (var record in ordered)
            {
                var categories = FilterAndJoinLabels(record.Categories, dynamicStoreTokens, dynamicStoreIds);
                var tags = FilterAndJoinLabels(record.Tags, dynamicStoreTokens, dynamicStoreIds);
                var scoreText = record.UserScore.HasValue
                    ? record.UserScore.Value.ToString(CultureInfo.InvariantCulture)
                    : "";
                var favoriteText = record.Favorite ? "true" : "false";

                AppendField(builder, record.Title ?? "", first: true);
                AppendField(builder, record.Developer ?? "", first: false);
                AppendField(builder, record.ReleaseDate ?? "", first: false);
                AppendField(builder, record.AddedDate ?? "", first: false);
                AppendField(builder, scoreText, first: false);
                AppendField(builder, favoriteText, first: false);
                AppendField(builder, record.CompletionStatus ?? "", first: false);
                AppendField(builder, categories, first: false);
                AppendField(builder, tags, first: false);
                builder.Append('\n');
            }

            return builder.ToString();
        }

        public static void WriteAtomic(
            string path,
            IEnumerable<PersonalDataGameRecord> records,
            IEnumerable<string>? additionalStoreNames = null,
            IEnumerable<string>? additionalStoreIds = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Output path is required.", nameof(path));
            }

            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                throw new InvalidDataException("Output directory could not be resolved.");
            }

            Directory.CreateDirectory(directory);
            var csv = FormatCsv(records, additionalStoreNames, additionalStoreIds);
            var temporary = fullPath + ".tmp";
            try
            {
                File.WriteAllText(temporary, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (File.Exists(fullPath))
                {
                    File.Replace(temporary, fullPath, null);
                }
                else
                {
                    File.Move(temporary, fullPath);
                }
            }
            catch
            {
                if (File.Exists(temporary))
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch
                    {
                        // Best-effort cleanup of temp file.
                    }
                }

                throw;
            }
        }

        public static bool IsStoreIdentifyingLabel(
            string? label,
            IEnumerable<string>? additionalStoreNames = null,
            IEnumerable<string>? additionalStoreIds = null)
        {
            return IsStoreIdentifyingLabel(label, NormalizeStoreTokens(additionalStoreNames), NormalizeExactIds(additionalStoreIds));
        }

        private static bool IsStoreIdentifyingLabel(
            string? label,
            IReadOnlyList<string> dynamicStoreTokens,
            ISet<string> dynamicStoreIds)
        {
            if (string.IsNullOrWhiteSpace(label))
            {
                return true;
            }

            var normalized = FoldToLowerAscii(label!.Trim());
            if (normalized.Length == 0)
            {
                return true;
            }

            if (dynamicStoreIds.Contains(normalized))
            {
                return true;
            }

            if (normalized.IndexOf("http://", StringComparison.Ordinal) >= 0
                || normalized.IndexOf("https://", StringComparison.Ordinal) >= 0
                || normalized.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            if (StoreProductIdPattern.IsMatch(normalized))
            {
                return true;
            }

            if (normalized.IndexOf("dlsite", StringComparison.Ordinal) >= 0
                || normalized.IndexOf("dmm", StringComparison.Ordinal) >= 0
                || normalized.IndexOf("fanza", StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            if (normalized.IndexOf("booth.pm", StringComparison.Ordinal) >= 0
                || BoothWordPattern.IsMatch(normalized))
            {
                return true;
            }

            foreach (var token in dynamicStoreTokens)
            {
                if (normalized.IndexOf(token, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static ISet<string> NormalizeExactIds(IEnumerable<string>? additionalStoreIds)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (additionalStoreIds == null)
            {
                return ids;
            }

            foreach (var raw in additionalStoreIds)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var folded = FoldToLowerAscii(raw.Trim());
                if (folded.Length > 0)
                {
                    ids.Add(folded);
                }
            }

            return ids;
        }

        private static IReadOnlyList<string> NormalizeStoreTokens(IEnumerable<string>? additionalStoreNames)
        {
            if (additionalStoreNames == null)
            {
                return Array.Empty<string>();
            }

            var tokens = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in additionalStoreNames)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var folded = FoldToLowerAscii(raw.Trim());
                if (folded.Length >= 2 && seen.Add(folded))
                {
                    tokens.Add(folded);
                }
            }

            return tokens;
        }

        private static string FoldToLowerAscii(string value)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                char folded;
                if (ch == '\u3000')
                {
                    folded = ' ';
                }
                else if (ch >= '\uFF01' && ch <= '\uFF5E')
                {
                    folded = (char)(ch - 0xFEE0);
                }
                else
                {
                    folded = ch;
                }

                builder.Append(folded >= 'A' && folded <= 'Z' ? (char)(folded + 32) : folded);
            }

            return builder.ToString();
        }

        private static string FilterAndJoinLabels(
            IReadOnlyList<string>? labels,
            IReadOnlyList<string> dynamicStoreTokens,
            ISet<string> dynamicStoreIds)
        {
            if (labels == null || labels.Count == 0)
            {
                return "";
            }

            var kept = labels
                .Where(label => !IsStoreIdentifyingLabel(label, dynamicStoreTokens, dynamicStoreIds))
                .Select(label => label.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(label => label, StringComparer.Ordinal)
                .ToList();
            return string.Join(";", kept);
        }

        private static void AppendField(StringBuilder builder, string value, bool first)
        {
            if (!first)
            {
                builder.Append(',');
            }

            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                builder.Append('"');
                foreach (var ch in value)
                {
                    if (ch == '"')
                    {
                        builder.Append("\"\"");
                    }
                    else
                    {
                        builder.Append(ch);
                    }
                }

                builder.Append('"');
            }
            else
            {
                builder.Append(value);
            }
        }
    }
}
