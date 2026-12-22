using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalGameCatalog.Core;

namespace DlsiteCollector;

internal static class CollectorApp
{
    private static readonly string[] IdAliases = ["source_id", "dlsite_id", "work_code"];

    private static readonly string[] PurchaseDateFormats =
    [
        "yyyy-MM-dd",
        "yyyy/MM/dd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy/MM/dd'T'HH:mm:ss"
    ];

    public static int Run(string[] args)
    {
        return RunAsync(args, new DlsiteHttpFetcher(), new DmmHttpFetcher(), Console.Out, Console.Error, CancellationToken.None).GetAwaiter().GetResult();
    }

    public static Task<int> RunAsync(
        string[] args,
        IDlsiteFetcher fetcher,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        return RunAsync(args, fetcher, new DmmHttpFetcher(), stdout, stderr, cancellationToken);
    }

    public static async Task<int> RunAsync(
        string[] args,
        IDlsiteFetcher dlsiteFetcher,
        IDmmFetcher dmmFetcher,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (!TryParseArgs(args, out var input, out var output, out var mergeMode, out var usageError))
        {
            stderr.WriteLine("ERROR " + usageError);
            return 2;
        }

        CsvTable table;
        try
        {
            table = CsvTable.Read(input);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CollectorInputException)
        {
            stderr.WriteLine("ERROR " + exception.Message);
            return 2;
        }

        if (!TryResolveColumns(table.Header, out var columns, out var columnError))
        {
            stderr.WriteLine("ERROR " + columnError);
            return 2;
        }

        var rows = new List<ParsedCsvRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rowFailures = new List<string>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var rowNumber = i + 2;
            var rawRow = table.Rows[i];
            if (!TryParseRow(rawRow, columns, rowNumber, out var parsedRow, out var rowError))
            {
                rowFailures.Add("row " + rowNumber.ToString(CultureInfo.InvariantCulture));
                stderr.WriteLine("ERROR row " + rowNumber.ToString(CultureInfo.InvariantCulture) + " " + rowError);
                continue;
            }

            if (!seen.Add(parsedRow.CatalogId))
            {
                stderr.WriteLine("ERROR duplicate catalog id " + parsedRow.CatalogId + ".");
                return 2;
            }

            rows.Add(parsedRow);
        }

        IReadOnlyList<CatalogGame> previous = Array.Empty<CatalogGame>();
        if (File.Exists(output))
        {
            try
            {
                previous = CatalogJsonl.Read(output);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                stderr.WriteLine("ERROR existing catalog cannot be read: " + exception.Message);
                return 2;
            }
        }

        var succeeded = new Dictionary<string, CatalogGame>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var pendingMedia = new List<PendingMedia>();

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CatalogGame? record = null;
            string? error = null;

            if (string.Equals(row.Source, "dlsite", StringComparison.Ordinal))
            {
                (record, error) = await FetchDlsiteRowAsync(row, output, dlsiteFetcher, pendingMedia, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(row.Source, "dmm", StringComparison.Ordinal))
            {
                (record, error) = await FetchDmmRowAsync(row, output, dmmFetcher, pendingMedia, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (record, error) = CreateManualRow(row, output, pendingMedia);
            }

            if (record is null)
            {
                failed.Add(row.CatalogId);
                stderr.WriteLine("ERROR " + row.CatalogId + " " + (error ?? "fetch failed"));
                continue;
            }

            try
            {
                CatalogValidation.EnsureValid(record);
                succeeded[row.CatalogId] = record;
            }
            catch (CatalogValidationException exception)
            {
                failed.Add(row.CatalogId);
                stderr.WriteLine("ERROR " + row.CatalogId + " " + exception.Message);
            }
        }

        var requestedCatalogIds = rows.Select(row => row.CatalogId).ToList();
        var merged = mergeMode
            ? CatalogMerge.MergeIncremental(previous, succeeded, requestedCatalogIds, failed)
            : CatalogMerge.PreserveFailures(previous, succeeded, requestedCatalogIds, failed);

        try
        {
            CatalogJsonl.WriteAtomic(output, merged);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DiscardMedia(pendingMedia);
            stderr.WriteLine("ERROR catalog write failed: " + exception.Message);
            return 2;
        }

        try
        {
            CommitMedia(pendingMedia);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine("ERROR cover commit failed: " + exception.Message);
            return 2;
        }

        var failureCount = failed.Count + rowFailures.Count;
        stdout.WriteLine("succeeded=" + succeeded.Count.ToString(CultureInfo.InvariantCulture) + " failed=" + failureCount.ToString(CultureInfo.InvariantCulture));
        return failureCount == 0 ? 0 : 1;
    }

    private static async Task<(CatalogGame? Record, string? Error)> FetchDlsiteRowAsync(
        ParsedCsvRow row,
        string catalogPath,
        IDlsiteFetcher fetcher,
        List<PendingMedia> pendingMedia,
        CancellationToken cancellationToken)
    {
        DlsiteFetchResult result;
        try
        {
            result = await fetcher.FetchAsync(row.SourceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or JsonException)
        {
            result = new DlsiteFetchResult { Error = exception.Message };
        }

        if (!result.Succeeded || result.Product is null)
        {
            if (HasManualFallback(row))
            {
                return CreateManualRow(row, catalogPath, pendingMedia);
            }

            return (null, result.Error ?? "fetch failed");
        }

        try
        {
            var product = result.Product;
            var coverImage = "";
            if (result.CoverBytes is { Length: > 0 })
            {
                coverImage = CatalogPaths.CoverRelativePath("dlsite", product.WorkNo, result.CoverExtension ?? "jpg");
                StageMedia(catalogPath, coverImage, result.CoverBytes, "cover.", pendingMedia);
            }

            var backgroundImage = "";
            if (result.BackgroundBytes is { Length: > 0 })
            {
                var sameAsCover = coverImage.Length > 0
                    && !string.IsNullOrWhiteSpace(product.BackgroundImageUrl)
                    && string.Equals(product.BackgroundImageUrl, product.ImageUrl, StringComparison.OrdinalIgnoreCase);
                if (sameAsCover)
                {
                    backgroundImage = coverImage;
                }
                else
                {
                    backgroundImage = CatalogPaths.BackgroundRelativePath("dlsite", product.WorkNo, result.BackgroundExtension ?? "jpg");
                    StageMedia(catalogPath, backgroundImage, result.BackgroundBytes, "background.", pendingMedia);
                }
            }

            var record = ApplyMigrationFields(new CatalogGame
            {
                SchemaVersion = CatalogSchema.CurrentVersion,
                Source = "dlsite",
                SourceId = product.WorkNo,
                Id = CatalogIds.Create("dlsite", product.WorkNo),
                Name = product.Name,
                ProductUrl = product.ProductUrl,
                CoverImage = coverImage,
                BackgroundImage = backgroundImage,
                Developer = !string.IsNullOrWhiteSpace(product.MakerName) ? product.MakerName : row.Developer,
                ReleaseDate = !string.IsNullOrWhiteSpace(product.ReleaseDate) ? product.ReleaseDate : row.ReleaseDate
            }, row);
            return (record, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return (null, exception.Message);
        }
    }

    private static async Task<(CatalogGame? Record, string? Error)> FetchDmmRowAsync(
        ParsedCsvRow row,
        string catalogPath,
        IDmmFetcher fetcher,
        List<PendingMedia> pendingMedia,
        CancellationToken cancellationToken)
    {
        DmmFetchResult result;
        try
        {
            result = await fetcher.FetchAsync(row.SourceId, row.ProductUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or JsonException)
        {
            result = new DmmFetchResult { Error = exception.Message };
        }

        if (!result.Succeeded || result.Product is null)
        {
            if (!result.IsIdMismatch && HasManualFallback(row))
            {
                return CreateManualRow(row, catalogPath, pendingMedia);
            }

            return (null, result.Error ?? "fetch failed");
        }

        try
        {
            var product = result.Product;
            var coverImage = "";
            if (result.CoverBytes is { Length: > 0 })
            {
                coverImage = CatalogPaths.CoverRelativePath("dmm", product.ContentId, result.CoverExtension ?? "jpg");
                StageMedia(catalogPath, coverImage, result.CoverBytes, "cover.", pendingMedia);
            }

            var backgroundImage = "";
            if (result.BackgroundBytes is { Length: > 0 })
            {
                var sameAsCover = coverImage.Length > 0
                    && !string.IsNullOrWhiteSpace(product.BackgroundImageUrl)
                    && string.Equals(product.BackgroundImageUrl, product.ImageUrl, StringComparison.OrdinalIgnoreCase);
                if (sameAsCover)
                {
                    backgroundImage = coverImage;
                }
                else
                {
                    backgroundImage = CatalogPaths.BackgroundRelativePath("dmm", product.ContentId, result.BackgroundExtension ?? "jpg");
                    StageMedia(catalogPath, backgroundImage, result.BackgroundBytes, "background.", pendingMedia);
                }
            }

            var record = ApplyMigrationFields(new CatalogGame
            {
                SchemaVersion = CatalogSchema.CurrentVersion,
                Source = "dmm",
                SourceId = product.ContentId,
                Id = CatalogIds.Create("dmm", product.ContentId),
                Name = product.Name,
                ProductUrl = product.ProductUrl,
                CoverImage = coverImage,
                BackgroundImage = backgroundImage,
                Developer = !string.IsNullOrWhiteSpace(product.MakerName) ? product.MakerName : row.Developer,
                ReleaseDate = !string.IsNullOrWhiteSpace(product.ReleaseDate) ? product.ReleaseDate : row.ReleaseDate
            }, row);
            return (record, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return (null, exception.Message);
        }
    }

    private static (CatalogGame? Record, string? Error) CreateManualRow(
        ParsedCsvRow row,
        string catalogPath,
        List<PendingMedia> pendingMedia)
    {
        if (string.IsNullOrWhiteSpace(row.Title))
        {
            return (null, "title is required when falling back to CSV metadata.");
        }

        if (!IsHttpUrl(row.ProductUrl))
        {
            return (null, "product_url must be an absolute http(s) URL when falling back to CSV metadata.");
        }

        try
        {
            var coverImage = "";
            string? resolvedCoverPath = null;
            if (!string.IsNullOrWhiteSpace(row.CoverImagePath))
            {
                if (!File.Exists(row.CoverImagePath))
                {
                    return (null, "cover_image file was not found: " + row.CoverImagePath);
                }

                resolvedCoverPath = Path.GetFullPath(row.CoverImagePath);
                var coverExt = Path.GetExtension(resolvedCoverPath).TrimStart('.');
                coverImage = CatalogPaths.CoverRelativePath(row.Source, row.SourceId, coverExt);
                StageMedia(catalogPath, coverImage, File.ReadAllBytes(resolvedCoverPath), "cover.", pendingMedia);
            }

            var backgroundImage = "";
            if (!string.IsNullOrWhiteSpace(row.BackgroundImagePath))
            {
                if (!File.Exists(row.BackgroundImagePath))
                {
                    return (null, "background_image file was not found: " + row.BackgroundImagePath);
                }

                var resolvedBgPath = Path.GetFullPath(row.BackgroundImagePath);
                if (resolvedCoverPath is not null && string.Equals(resolvedBgPath, resolvedCoverPath, StringComparison.OrdinalIgnoreCase))
                {
                    backgroundImage = coverImage;
                }
                else
                {
                    var bgExt = Path.GetExtension(resolvedBgPath).TrimStart('.');
                    backgroundImage = CatalogPaths.BackgroundRelativePath(row.Source, row.SourceId, bgExt);
                    StageMedia(catalogPath, backgroundImage, File.ReadAllBytes(resolvedBgPath), "background.", pendingMedia);
                }
            }
            else if (coverImage.Length > 0)
            {
                backgroundImage = coverImage;
            }

            var record = ApplyMigrationFields(new CatalogGame
            {
                SchemaVersion = CatalogSchema.CurrentVersion,
                Source = row.Source,
                SourceId = row.SourceId,
                Id = row.CatalogId,
                Name = row.Title!.Trim(),
                ProductUrl = row.ProductUrl!.Trim(),
                CoverImage = coverImage,
                BackgroundImage = backgroundImage,
                Developer = row.Developer,
                ReleaseDate = row.ReleaseDate
            }, row);
            return (record, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return (null, exception.Message);
        }
    }

    private static CatalogGame ApplyMigrationFields(CatalogGame game, ParsedCsvRow row)
    {
        game.PurchaseDate = row.PurchaseDate;
        game.InitialUserScore = row.InitialUserScore;
        game.InitialFavorite = row.InitialFavorite;
        game.InitialCategories = row.InitialCategories;
        game.InitialTags = row.InitialTags;
        game.InitialInstallDirectory = row.InitialInstallDirectory;
        return game;
    }

    private static bool HasManualFallback(ParsedCsvRow row)
    {
        return !string.IsNullOrWhiteSpace(row.Title) && IsHttpUrl(row.ProductUrl);
    }

    private static bool TryResolveColumns(IReadOnlyList<string> header, out CsvColumns columns, out string error)
    {
        columns = default;
        error = "";

        var keyIndex = IndexOf(header, "key");
        if (keyIndex < 0)
        {
            var matched = new List<(string Name, int Index)>();
            foreach (var alias in IdAliases)
            {
                var idx = IndexOf(header, alias);
                if (idx >= 0)
                {
                    matched.Add((alias, idx));
                }
            }

            if (matched.Count == 0)
            {
                error = "CSV is missing the key column (or one of source_id, dlsite_id, work_code).";
                return false;
            }

            if (matched.Count > 1)
            {
                error = "CSV contains multiple id columns without key: " + string.Join(", ", matched.Select(m => m.Name)) + ".";
                return false;
            }

            keyIndex = matched[0].Index;
        }

        columns = new CsvColumns(
            Key: keyIndex,
            Source: IndexOf(header, "source"),
            PurchaseDate: IndexOfAny(header, "purchase_date", "purchased_at"),
            Rating: IndexOfAny(header, "rating", "stars"),
            UserScore: IndexOf(header, "user_score"),
            Favorite: IndexOf(header, "favorite"),
            Categories: IndexOfAny(header, "categories", "work_type"),
            Tags: IndexOf(header, "tags"),
            InstallDirectory: IndexOf(header, "install_directory"),
            Title: IndexOfAny(header, "title", "official_title"),
            ProductUrl: IndexOfAny(header, "product_url", "url"),
            Developer: IndexOfAny(header, "developer", "circle_name"),
            ReleaseDate: IndexOf(header, "release_date"),
            CoverImage: IndexOf(header, "cover_image"),
            BackgroundImage: IndexOf(header, "background_image"));
        return true;
    }

    private static bool TryParseRow(
        IReadOnlyList<string> row,
        CsvColumns columns,
        int rowNumber,
        out ParsedCsvRow parsed,
        out string error)
    {
        parsed = default!;
        error = "";

        var rawKey = Cell(row, columns.Key);
        var rawSource = Cell(row, columns.Source);
        var rawProductUrl = NullIfEmpty(Cell(row, columns.ProductUrl));

        if (!TryNormalizeSource(rawSource, rawProductUrl, out var source, out error))
        {
            return false;
        }

        if (!TryNormalizeSourceId(source, rawKey, rawProductUrl, out var sourceId, out error))
        {
            return false;
        }

        if (!TryNormalizePurchaseDate(Cell(row, columns.PurchaseDate), out var purchaseDate, out error))
        {
            return false;
        }

        if (!TryParseInitialScore(Cell(row, columns.Rating), Cell(row, columns.UserScore), out var initialUserScore, out error))
        {
            return false;
        }

        if (!TryParseFavorite(Cell(row, columns.Favorite), out var initialFavorite, out error))
        {
            return false;
        }

        var categories = ParseLabelList(Cell(row, columns.Categories), ignoreDash: true);
        var tags = ParseLabelList(Cell(row, columns.Tags), ignoreDash: false);

        var installDir = NullIfEmpty(Cell(row, columns.InstallDirectory));
        if (installDir is not null && installDir.IndexOf('\0') >= 0)
        {
            error = "install_directory contains an invalid NUL character.";
            return false;
        }

        if (!TryNormalizeReleaseDate(Cell(row, columns.ReleaseDate), out var releaseDate, out error))
        {
            return false;
        }

        if (rawProductUrl is not null && !IsHttpUrl(rawProductUrl))
        {
            error = "product_url must be an absolute http(s) URL.";
            return false;
        }

        parsed = new ParsedCsvRow(
            Source: source,
            SourceId: sourceId,
            CatalogId: CatalogIds.Create(source, sourceId),
            PurchaseDate: purchaseDate,
            InitialUserScore: initialUserScore,
            InitialFavorite: initialFavorite,
            InitialCategories: categories,
            InitialTags: tags,
            InitialInstallDirectory: installDir,
            Title: NullIfEmpty(Cell(row, columns.Title)),
            ProductUrl: rawProductUrl,
            Developer: NullIfEmpty(Cell(row, columns.Developer)),
            ReleaseDate: releaseDate,
            CoverImagePath: NullIfEmpty(Cell(row, columns.CoverImage)),
            BackgroundImagePath: NullIfEmpty(Cell(row, columns.BackgroundImage)));
        return true;
    }

    private static bool TryNormalizeSource(string rawSource, string? productUrl, out string source, out string error)
    {
        source = "";
        error = "";
        var trimmed = rawSource.Trim().ToLowerInvariant();
        if (trimmed.Length == 0)
        {
            if (productUrl is not null && Uri.TryCreate(productUrl, UriKind.Absolute, out var uri))
            {
                var host = uri.Host.ToLowerInvariant();
                if (host == "dlsite.com" || host.EndsWith(".dlsite.com", StringComparison.Ordinal))
                {
                    source = "dlsite";
                    return true;
                }

                if (host == "dmm.co.jp" || host.EndsWith(".dmm.co.jp", StringComparison.Ordinal)
                    || host == "dmm.com" || host.EndsWith(".dmm.com", StringComparison.Ordinal))
                {
                    source = "dmm";
                    return true;
                }
            }

            source = "dlsite";
            return true;
        }

        if (trimmed == "fanza")
        {
            source = "dmm";
            return true;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            var ok = i == 0
                ? ch >= 'a' && ch <= 'z'
                : (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
            if (!ok)
            {
                error = "source must be a lowercase alphanumeric identifier.";
                return false;
            }
        }

        source = trimmed;
        return true;
    }

    private static bool TryNormalizeSourceId(string source, string rawKey, string? productUrl, out string sourceId, out string error)
    {
        sourceId = "";
        error = "";

        if (string.Equals(source, "dlsite", StringComparison.Ordinal))
        {
            if (!DlsiteIds.TryNormalize(rawKey, out sourceId))
            {
                error = "key is not a DLsite product id.";
                return false;
            }

            return true;
        }

        if (string.Equals(source, "dmm", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(rawKey))
            {
                if (!DmmIds.TryNormalize(rawKey, out sourceId))
                {
                    error = "key is not a valid DMM content id.";
                    return false;
                }

                if (DmmIds.TryExtractFromUrl(productUrl, out var urlId)
                    && !string.Equals(urlId, sourceId, StringComparison.OrdinalIgnoreCase))
                {
                    error = "product_url id (" + urlId + ") does not match key (" + sourceId + ").";
                    return false;
                }

                return true;
            }

            if (DmmIds.TryExtractFromUrl(productUrl, out sourceId))
            {
                return true;
            }

            error = "DMM row requires a valid key or product_url containing cid.";
            return false;
        }

        var trimmed = rawKey.Trim();
        if (trimmed.Length == 0)
        {
            error = "key is required.";
            return false;
        }

        if (trimmed == "." || trimmed == ".." || trimmed.EndsWith(".", StringComparison.Ordinal))
        {
            error = "key is not a valid directory name.";
            return false;
        }

        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        foreach (var ch in trimmed)
        {
            if (ch == ':' || ch == '/' || ch == '\\' || char.IsWhiteSpace(ch) || char.IsControl(ch)
                || Array.IndexOf(invalidFileNameChars, ch) >= 0)
            {
                error = "key contains characters not allowed in identifiers or file names.";
                return false;
            }
        }

        sourceId = trimmed;
        return true;
    }

    private static bool TryNormalizePurchaseDate(string raw, out string? normalized, out string error)
    {
        normalized = null;
        error = "";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (DateTime.TryParseExact(trimmed, PurchaseDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            normalized = exact.TimeOfDay == TimeSpan.Zero
                ? exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : exact.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            return true;
        }

        if (trimmed.IndexOf('T') >= 0
            && DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            var local = dto.DateTime;
            normalized = local.TimeOfDay == TimeSpan.Zero
                ? local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            return true;
        }

        error = "purchase_date is not a valid date: " + trimmed;
        return false;
    }

    private static bool TryNormalizeReleaseDate(string raw, out string? normalized, out string error)
    {
        normalized = null;
        error = "";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        string[] formats = ["yyyy-MM-dd", "yyyy/MM/dd"];
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            normalized = exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return true;
        }

        error = "release_date must be yyyy-MM-dd or yyyy/MM/dd: " + trimmed;
        return false;
    }

    private static bool TryParseInitialScore(string rawRating, string rawUserScore, out int? score, out string error)
    {
        score = null;
        error = "";
        int? fromRating = null;
        int? fromUserScore = null;

        var ratingText = rawRating.Trim();
        if (ratingText.Length > 0)
        {
            if (!int.TryParse(ratingText, NumberStyles.None, CultureInfo.InvariantCulture, out var stars) || stars < 1 || stars > 5)
            {
                error = "rating must be an integer between 1 and 5.";
                return false;
            }

            fromRating = UserScoreMapping.FromFiveStarRating(stars);
        }

        var scoreText = rawUserScore.Trim();
        if (scoreText.Length > 0)
        {
            if (!int.TryParse(scoreText, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0 || value > 100)
            {
                error = "user_score must be an integer between 0 and 100.";
                return false;
            }

            fromUserScore = value;
        }

        if (fromRating.HasValue && fromUserScore.HasValue && fromRating.Value != fromUserScore.Value)
        {
            error = "rating and user_score conflict.";
            return false;
        }

        score = fromUserScore ?? fromRating;
        return true;
    }

    private static bool TryParseFavorite(string raw, out bool? favorite, out string error)
    {
        favorite = null;
        error = "";
        var text = raw.Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return true;
        }

        if (text is "true" or "1" or "yes")
        {
            favorite = true;
            return true;
        }

        if (text is "false" or "0" or "no")
        {
            favorite = false;
            return true;
        }

        error = "favorite must be true/false, 1/0, or yes/no.";
        return false;
    }

    private static IReadOnlyList<string> ParseLabelList(string raw, bool ignoreDash)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(';'))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0 || (ignoreDash && trimmed == "-"))
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static bool IsHttpUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }

    private static void StageMedia(string catalogPath, string relativePath, byte[] bytes, string filePrefix, List<PendingMedia> pendingMedia)
    {
        var fullPath = CatalogPaths.ResolveCover(catalogPath, relativePath);
        var stagingPath = fullPath + ".new";
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(stagingPath, bytes);
        pendingMedia.Add(new PendingMedia(fullPath, stagingPath, filePrefix));
    }

    private sealed class PendingMedia
    {
        public PendingMedia(string finalPath, string stagingPath, string filePrefix)
        {
            FinalPath = finalPath;
            StagingPath = stagingPath;
            FilePrefix = filePrefix;
        }

        public string FinalPath { get; }

        public string StagingPath { get; }

        public string FilePrefix { get; }
    }

    private static void CommitMedia(List<PendingMedia> pendingMedia)
    {
        foreach (var media in pendingMedia)
        {
            if (File.Exists(media.FinalPath))
            {
                File.Replace(media.StagingPath, media.FinalPath, null);
            }
            else
            {
                File.Move(media.StagingPath, media.FinalPath);
            }

            RemoveOtherMedia(media.FinalPath, media.FilePrefix);
        }
    }

    private static void DiscardMedia(List<PendingMedia> pendingMedia)
    {
        foreach (var media in pendingMedia)
        {
            if (File.Exists(media.StagingPath))
            {
                File.Delete(media.StagingPath);
            }
        }
    }

    private static void RemoveOtherMedia(string writtenPath, string filePrefix)
    {
        var directory = Path.GetDirectoryName(writtenPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var writtenName = Path.GetFileName(writtenPath);
        foreach (var path in Directory.GetFiles(directory, filePrefix + "*"))
        {
            if (!string.Equals(Path.GetFileName(path), writtenName, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
            }
        }
    }

    private static bool TryParseArgs(string[] args, out string input, out string output, out bool mergeMode, out string error)
    {
        input = "";
        output = "";
        mergeMode = false;
        error = "";
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--input" && i + 1 < args.Length)
            {
                input = args[++i];
                continue;
            }

            if (arg == "--output" && i + 1 < args.Length)
            {
                output = args[++i];
                continue;
            }

            if (arg == "--merge")
            {
                mergeMode = true;
                continue;
            }

            error = "Usage: dotnet run --file src/DlsiteCollector/DlsiteCollector.cs -- --input <csv> --output <games.jsonl> [--merge]";
            return false;
        }

        if (input.Length == 0 || output.Length == 0)
        {
            error = "Both --input and --output are required.";
            return false;
        }

        return true;
    }

    private static string Cell(IReadOnlyList<string> row, int index)
    {
        return index >= 0 && index < row.Count ? row[index] : "";
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static int IndexOf(IReadOnlyList<string> header, string name)
    {
        for (var i = 0; i < header.Count; i++)
        {
            if (string.Equals(header[i].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfAny(IReadOnlyList<string> header, params string[] names)
    {
        foreach (var name in names)
        {
            var index = IndexOf(header, name);
            if (index >= 0)
            {
                return index;
            }
        }

        return -1;
    }

    private readonly record struct CsvColumns(
        int Key,
        int Source,
        int PurchaseDate,
        int Rating,
        int UserScore,
        int Favorite,
        int Categories,
        int Tags,
        int InstallDirectory,
        int Title,
        int ProductUrl,
        int Developer,
        int ReleaseDate,
        int CoverImage,
        int BackgroundImage);

    private sealed record ParsedCsvRow(
        string Source,
        string SourceId,
        string CatalogId,
        string? PurchaseDate,
        int? InitialUserScore,
        bool? InitialFavorite,
        IReadOnlyList<string> InitialCategories,
        IReadOnlyList<string> InitialTags,
        string? InitialInstallDirectory,
        string? Title,
        string? ProductUrl,
        string? Developer,
        string? ReleaseDate,
        string? CoverImagePath,
        string? BackgroundImagePath);
}
