using LocalGameCatalog.Core;
using Xunit;

namespace LocalGameCatalog.Tests;

public class CatalogTests
{
    [Fact]
    public void StableIdUsesSourceAndSourceIdWithoutRewritingDigits()
    {
        Assert.Equal("dlsite:RJ01234567", CatalogIds.Create("dlsite", "RJ01234567"));
        Assert.Equal("dlsite:RJ01234567", CatalogIds.Create("DLSITE", "RJ01234567"));
        Assert.Equal("DLsite", CatalogSources.DisplayName("dlsite"));
        Assert.Equal("DMM", CatalogSources.DisplayName("dmm"));
        Assert.Equal("FANZA", CatalogSources.DisplayName("fanza"));
        Assert.Equal("BOOTH", CatalogSources.DisplayName("booth"));
        Assert.Equal("other", CatalogSources.DisplayName("other"));
    }

    [Fact]
    public void InitialMigrationFieldsRoundTripAndValidate()
    {
        var path = Path.Combine(Path.GetTempPath(), "catalog-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var game = Game("RJ01234567", "移行作品", "https://example.test/rj", "media/dlsite/RJ01234567/cover.jpg", "", "サークル", "2024-01-02");
            game.PurchaseDate = "2024-05-06T12:34:56";
            game.InitialUserScore = UserScoreMapping.FromFiveStarRating(4);
            game.InitialFavorite = true;
            game.InitialCategories = new[] { "ゲーム", "特選" };
            game.InitialTags = new[] { "短編", "お気に入り\"メモ\"" };
            game.InitialInstallDirectory = @"D:\Games\RJ01234567";

            CatalogJsonl.WriteAtomic(path, new[] { game });
            var loaded = CatalogJsonl.Read(path);

            Assert.Single(loaded);
            Assert.Equal("2024-05-06T12:34:56", loaded[0].PurchaseDate);
            Assert.Equal(80, loaded[0].InitialUserScore);
            Assert.True(loaded[0].InitialFavorite);
            Assert.Equal(new[] { "ゲーム", "特選" }, loaded[0].InitialCategories);
            Assert.Equal(new[] { "短編", "お気に入り\"メモ\"" }, loaded[0].InitialTags);
            Assert.Equal(@"D:\Games\RJ01234567", loaded[0].InitialInstallDirectory);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        Assert.Equal(20, UserScoreMapping.FromFiveStarRating(1));
        Assert.Equal(100, UserScoreMapping.FromFiveStarRating(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => UserScoreMapping.FromFiveStarRating(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UserScoreMapping.FromFiveStarRating(6));

        var badScore = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, null);
        badScore.InitialUserScore = 101;
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(badScore));

        var badPurchaseDate = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, null);
        badPurchaseDate.PurchaseDate = "2024/05/06";
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(badPurchaseDate));

        var dupTag = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, null);
        dupTag.InitialTags = new[] { "A", "A" };
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(dupTag));

        var untrimmedCategory = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, null);
        untrimmedCategory.InitialCategories = new[] { " ゲーム " };
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(untrimmedCategory));
    }

    [Fact]
    public void MergeIncrementalKeepsUnmentionedRecordsAndInitialSeedFields()
    {
        var existing = Game("RJ01234567", "旧題", "https://example.test/old", "media/dlsite/RJ01234567/cover.jpg", "", "旧サークル", "2024-01-01");
        existing.PurchaseDate = "2024-02-01";
        existing.InitialUserScore = 80;
        existing.InitialFavorite = true;
        existing.InitialCategories = new[] { "ゲーム" };
        existing.InitialTags = new[] { "RPG" };
        existing.InitialInstallDirectory = @"D:\Games\Old";

        var untouched = Game("RJ00000001", "未指定", "https://example.test/untouched", "", "", null, null);

        var refreshed = Game("RJ01234567", "新題", "https://example.test/new", "media/dlsite/RJ01234567/cover.jpg", "", "新サークル", "2024-01-01");
        var added = new CatalogGame
        {
            SchemaVersion = 1,
            Source = "dmm",
            SourceId = "d_123456",
            Id = "dmm:d_123456",
            Name = "DMM漫画",
            ProductUrl = "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_123456/",
            CoverImage = "media/dmm/d_123456/cover.jpg",
            PurchaseDate = "2026-12-01"
        };

        var succeeded = new Dictionary<string, CatalogGame>
        {
            [refreshed.Id] = refreshed,
            [added.Id] = added
        };
        var merged = CatalogMerge.MergeIncremental(
            new[] { existing, untouched },
            succeeded,
            new[] { refreshed.Id, added.Id },
            new HashSet<string>());

        Assert.Equal(new[] { "dlsite:RJ01234567", "dlsite:RJ00000001", "dmm:d_123456" }, merged.Select(g => g.Id).ToArray());
        Assert.Equal("新題", merged[0].Name);
        Assert.Equal("2024-02-01", merged[0].PurchaseDate);
        Assert.Equal(80, merged[0].InitialUserScore);
        Assert.True(merged[0].InitialFavorite);
        Assert.Equal(new[] { "ゲーム" }, merged[0].InitialCategories);
        Assert.Equal(new[] { "RPG" }, merged[0].InitialTags);
        Assert.Equal(@"D:\Games\Old", merged[0].InitialInstallDirectory);
        Assert.Equal("未指定", merged[1].Name);
        Assert.Equal("DMM漫画", merged[2].Name);
    }

    [Fact]
    public void PersonalDataCsvExcludesStoreLabelsAndSortsByPurchaseOrder()
    {
        var csv = PersonalDataCsvExporter.FormatCsv(
            new[]
            {
                new PersonalDataGameRecord
                {
                    Title = "後から買った作品",
                    Developer = "サークルB",
                    AddedDate = "2025-02-01",
                    UserScore = 80,
                    Favorite = false,
                    Categories = new[] { "CG集", "DMM購入", "ＤＬｓｉｔｅ", "FANZA同人" },
                    Tags = new[] { "高画質", "BOOTH購入", "https://example.test/x", "RJ01234567", "d_833343", "silkysall_0047", "item42", "独自ストア名" }
                },
                new PersonalDataGameRecord
                {
                    Title = "日付なし作品",
                    Developer = "サークルC",
                    AddedDate = null
                },
                new PersonalDataGameRecord
                {
                    Title = "最初に買った作品, \"改訂\"",
                    Developer = "サークルA",
                    ReleaseDate = "2023-03-01",
                    AddedDate = "2024-01-10",
                    UserScore = 100,
                    Favorite = true,
                    CompletionStatus = "Completed",
                    Categories = new[] { "ゲーム", "特選" },
                    Tags = new[] { "短編", "周回" }
                }
            },
            additionalStoreNames: new[] { "独自ストア名" },
            additionalStoreIds: new[] { "item42" });

        var lines = csv.TrimEnd('\n').Split('\n');
        Assert.Equal("title,developer,release_date,added_date,user_score,favorite,completion_status,categories,tags", lines[0]);
        Assert.Equal("\"最初に買った作品, \"\"改訂\"\"\",サークルA,2023-03-01,2024-01-10,100,true,Completed,ゲーム;特選,周回;短編", lines[1]);
        Assert.Equal("後から買った作品,サークルB,,2025-02-01,80,false,,CG集,高画質", lines[2]);
        Assert.Equal("日付なし作品,サークルC,,,,false,,,", lines[3]);
        Assert.DoesNotContain("dmm", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dlsite", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fanza", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("booth", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("silkysall_0047", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("item42", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("独自ストア名", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("notes", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("source", lines[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsUnsafeFilenameCharactersInSourceId()
    {
        var wildcard = new CatalogGame
        {
            SchemaVersion = 1,
            Source = "booth",
            SourceId = "bad*id?",
            Id = "booth:bad*id?",
            Name = "不正ID",
            ProductUrl = "https://booth.pm/ja/items/1"
        };
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(wildcard));

        var dotdot = new CatalogGame
        {
            SchemaVersion = 1,
            Source = "booth",
            SourceId = "..",
            Id = "booth:..",
            Name = "不正ID",
            ProductUrl = "https://booth.pm/ja/items/2"
        };
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(dotdot));
    }

    [Fact]
    public void JsonlRoundTripPreservesTextAndOptionalFields()
    {
        var path = Path.Combine(Path.GetTempPath(), "catalog-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var games = new[]
            {
                Game("RJ01234567", "線と\"改行\"\n", "https://example.test/rj", "media/dlsite/RJ01234567/cover.jpg", "media/dlsite/RJ01234567/background.jpg", "サークル", "2024-01-02"),
                Game("VJ000001", "声", "https://example.test/vj", "", "", null, null)
            };

            CatalogJsonl.WriteAtomic(path, games);
            var loaded = CatalogJsonl.Read(path);

            Assert.Equal(2, loaded.Count);
            Assert.Equal("線と\"改行\"\n", loaded[0].Name);
            Assert.Equal("media/dlsite/RJ01234567/background.jpg", loaded[0].BackgroundImage);
            Assert.Equal("サークル", loaded[0].Developer);
            Assert.Equal("2024-01-02", loaded[0].ReleaseDate);
            Assert.Equal("", loaded[1].CoverImage);
            Assert.Equal("", loaded[1].BackgroundImage);
            Assert.Null(loaded[1].Developer);
            Assert.Equal(games[0].Id, loaded[0].Id);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void RejectsUnsafeCoverAndMismatchedId()
    {
        var escaped = Game("RJ01234567", "名前", "https://example.test/rj", "media/../secret.jpg", "", null, null);
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(escaped));

        var escapedBackground = Game("RJ01234567", "名前", "https://example.test/rj", "media/dlsite/RJ01234567/cover.jpg", "media/../secret.jpg", null, null);
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(escapedBackground));

        var mismatched = Game("RJ01234567", "名前", "https://example.test/rj", "media/dlsite/RJ01234567/cover.jpg", "", null, null);
        mismatched.Id = "dlsite:RJ00000000";
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(mismatched));

        var impossibleDay = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, "2024-02-31");
        Assert.Throws<CatalogValidationException>(() => CatalogValidation.EnsureValid(impossibleDay));

        var leapDay = Game("RJ01234567", "名前", "https://example.test/rj", "", "", null, "2024-02-29");
        CatalogValidation.EnsureValid(leapDay);
    }

    [Fact]
    public void ResolveCoverStaysUnderCatalogDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var catalog = Path.Combine(directory, "games.jsonl");
        var resolved = CatalogPaths.ResolveCover(catalog, "media/dlsite/RJ01234567/cover.jpg");
        Assert.StartsWith(directory, resolved, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("media/dlsite/RJ01234567/background.png", CatalogPaths.BackgroundRelativePath("dlsite", "RJ01234567", ".PNG"));
        Assert.Throws<InvalidDataException>(() => CatalogPaths.ResolveCover(catalog, "media/../../outside.jpg"));
    }

    [Fact]
    public void MergeKeepsFailedPreviousRecordAndDropsRemovedIds()
    {
        var kept = Game("RJ01234567", "古い", "https://example.test/old", "media/dlsite/RJ01234567/cover.jpg", "", null, null);
        var removed = Game("RJ00000001", "消える", "https://example.test/gone", "", "", null, null);
        var updated = Game("VJ000001", "新しい", "https://example.test/new", "media/dlsite/VJ000001/cover.jpg", "", null, null);
        var succeeded = new Dictionary<string, CatalogGame> { [updated.Id] = updated };
        var failed = new HashSet<string> { kept.Id };
        var requested = new[] { updated.Id, kept.Id };

        var merged = CatalogMerge.PreserveFailures(new[] { kept, removed }, succeeded, requested, failed);

        Assert.Equal(new[] { updated.Id, kept.Id }, merged.Select(game => game.Id).ToArray());
        Assert.Equal("古い", merged[1].Name);
        Assert.Equal("新しい", merged[0].Name);
    }

    private static CatalogGame Game(string sourceId, string name, string url, string cover, string background, string? developer, string? releaseDate)
    {
        return new CatalogGame
        {
            SchemaVersion = 1,
            Source = "dlsite",
            SourceId = sourceId,
            Id = CatalogIds.Create("dlsite", sourceId),
            Name = name,
            ProductUrl = url,
            CoverImage = cover,
            BackgroundImage = background,
            Developer = developer,
            ReleaseDate = releaseDate
        };
    }
}
