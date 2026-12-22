using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalGameCatalog.Core
{
    public sealed class CatalogValidationException : Exception
    {
        public CatalogValidationException(string message)
            : base(message)
        {
        }
    }

    public static class CatalogValidation
    {
        public static void EnsureValid(CatalogGame game)
        {
            if (game is null)
            {
                throw new ArgumentNullException(nameof(game));
            }

            if (game.SchemaVersion != CatalogSchema.CurrentVersion)
            {
                throw new CatalogValidationException("Unsupported schemaVersion.");
            }

            if (!IsSource(game.Source))
            {
                throw new CatalogValidationException("Source must be a lowercase identifier.");
            }

            if (!IsSourceId(game.SourceId))
            {
                throw new CatalogValidationException("SourceId is empty or contains a separator.");
            }

            var expectedId = CatalogIds.Create(game.Source, game.SourceId);
            if (!string.Equals(game.Id, expectedId, StringComparison.Ordinal))
            {
                throw new CatalogValidationException("Id does not match source and sourceId.");
            }

            if (string.IsNullOrWhiteSpace(game.Name))
            {
                throw new CatalogValidationException("Name is required.");
            }

            if (!IsHttpUrl(game.ProductUrl))
            {
                throw new CatalogValidationException("ProductUrl must be an absolute http(s) URL.");
            }

            if (!CatalogPaths.IsSafeRelativeCover(game.CoverImage))
            {
                throw new CatalogValidationException("CoverImage must be empty or a safe relative path.");
            }

            if (!CatalogPaths.IsSafeRelativeCover(game.BackgroundImage))
            {
                throw new CatalogValidationException("BackgroundImage must be empty or a safe relative path.");
            }

            if (game.ReleaseDate != null && game.ReleaseDate.Length > 0 && !IsReleaseDate(game.ReleaseDate))
            {
                throw new CatalogValidationException("ReleaseDate must be yyyy-MM-dd.");
            }

            if (game.PurchaseDate != null && game.PurchaseDate.Length > 0 && !CatalogDates.TryParsePurchaseDate(game.PurchaseDate, out _))
            {
                throw new CatalogValidationException("PurchaseDate must be yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss.");
            }

            if (game.InitialUserScore.HasValue && (game.InitialUserScore.Value < 0 || game.InitialUserScore.Value > 100))
            {
                throw new CatalogValidationException("InitialUserScore must be between 0 and 100.");
            }

            EnsureValidLabelList(game.InitialCategories, "InitialCategories");
            EnsureValidLabelList(game.InitialTags, "InitialTags");

            if (game.InitialInstallDirectory != null && game.InitialInstallDirectory.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(game.InitialInstallDirectory) || game.InitialInstallDirectory.IndexOf('\0') >= 0)
                {
                    throw new CatalogValidationException("InitialInstallDirectory must not be whitespace-only or contain NUL characters.");
                }
            }
        }

        private static void EnsureValidLabelList(IReadOnlyList<string>? labels, string fieldName)
        {
            if (labels == null)
            {
                throw new CatalogValidationException(fieldName + " must not be null.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var label in labels)
            {
                if (label == null || string.IsNullOrWhiteSpace(label))
                {
                    throw new CatalogValidationException(fieldName + " must not contain empty labels.");
                }

                if (!string.Equals(label, label.Trim(), StringComparison.Ordinal))
                {
                    throw new CatalogValidationException(fieldName + " labels must be trimmed.");
                }

                if (!seen.Add(label))
                {
                    throw new CatalogValidationException(fieldName + " contains duplicate label: " + label);
                }
            }
        }

        public static void EnsureUniqueIds(IEnumerable<CatalogGame> games)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var game in games)
            {
                EnsureValid(game);
                if (!seen.Add(game.Id))
                {
                    throw new CatalogValidationException("Duplicate catalog id: " + game.Id);
                }
            }
        }

        private static bool IsSource(string? source)
        {
            if (source == null || source.Length == 0)
            {
                return false;
            }

            for (var i = 0; i < source.Length; i++)
            {
                var ch = source[i];
                var ok = i == 0
                    ? ch >= 'a' && ch <= 'z'
                    : (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsSourceId(string? sourceId)
        {
            if (sourceId == null || sourceId.Length == 0)
            {
                return false;
            }

            if (sourceId == "." || sourceId == ".." || sourceId.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            for (var i = 0; i < sourceId.Length; i++)
            {
                var ch = sourceId[i];
                if (ch == ':' || ch == '/' || ch == '\\' || ch == '*' || ch == '?' || ch == '"'
                    || ch == '<' || ch == '>' || ch == '|'
                    || char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsHttpUrl(string? value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        private static bool IsReleaseDate(string value)
        {
            return DateTime.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _);
        }
    }
}
