using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalGameCatalog.Core
{
    /// <summary>
    /// 共通カタログの1作品。ストア固有の取得仕様は持たない。
    /// </summary>
    public sealed class CatalogGame
    {
        public int SchemaVersion { get; set; } = CatalogSchema.CurrentVersion;

        public string Source { get; set; } = "";

        public string SourceId { get; set; } = "";

        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public string ProductUrl { get; set; } = "";

        public string CoverImage { get; set; } = "";

        public string BackgroundImage { get; set; } = "";

        public string? Developer { get; set; }

        public string? ReleaseDate { get; set; }

        /// <summary>
        /// 初回移行用の購入日（yyyy-MM-dd または yyyy-MM-ddTHH:mm:ss）。通常更新では Playnite の Added を上書きしない。
        /// </summary>
        public string? PurchaseDate { get; set; }

        /// <summary>
        /// 初回移行用のユーザースコア（0〜100）。通常更新では Playnite の UserScore を上書きしない。
        /// </summary>
        public int? InitialUserScore { get; set; }

        /// <summary>
        /// 初回移行用のお気に入り。通常更新では Playnite の Favorite を上書きしない。
        /// </summary>
        public bool? InitialFavorite { get; set; }

        /// <summary>
        /// 初回移行用のカテゴリ一覧。通常更新では Playnite の CategoryIds を上書きしない。
        /// </summary>
        public IReadOnlyList<string> InitialCategories { get; set; } = Array.Empty<string>();

        /// <summary>
        /// 初回移行用のタグ一覧。通常更新では Playnite の TagIds を上書きしない。
        /// </summary>
        public IReadOnlyList<string> InitialTags { get; set; } = Array.Empty<string>();

        /// <summary>
        /// 初回移行用のインストール先ディレクトリ。通常更新では Playnite の InstallDirectory を上書きしない。
        /// </summary>
        public string? InitialInstallDirectory { get; set; }
    }

    public static class CatalogSchema
    {
        public const int CurrentVersion = 1;
    }

    public static class CatalogSources
    {
        public static string DisplayName(string source)
        {
            if (string.Equals(source, "dlsite", StringComparison.Ordinal))
            {
                return "DLsite";
            }

            if (string.Equals(source, "dmm", StringComparison.Ordinal))
            {
                return "DMM";
            }

            if (string.Equals(source, "fanza", StringComparison.Ordinal))
            {
                return "FANZA";
            }

            if (string.Equals(source, "booth", StringComparison.Ordinal))
            {
                return "BOOTH";
            }

            return source ?? "";
        }
    }

    public static class CatalogIds
    {
        public static string Create(string source, string sourceId)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            if (sourceId is null)
            {
                throw new ArgumentNullException(nameof(sourceId));
            }

            return source.ToLowerInvariant() + ":" + sourceId;
        }
    }

    public static class UserScoreMapping
    {
        public static int FromFiveStarRating(int stars)
        {
            if (stars < 1 || stars > 5)
            {
                throw new ArgumentOutOfRangeException(nameof(stars), stars, "Five-star rating must be between 1 and 5.");
            }

            return stars * 20;
        }
    }

    public static class CatalogDates
    {
        private static readonly string[] PurchaseDateFormats =
        {
            "yyyy-MM-dd",
            "yyyy-MM-dd'T'HH:mm:ss"
        };

        public static bool TryParsePurchaseDate(string? value, out DateTime parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return DateTime.TryParseExact(
                value,
                PurchaseDateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out parsed);
        }
    }
}
