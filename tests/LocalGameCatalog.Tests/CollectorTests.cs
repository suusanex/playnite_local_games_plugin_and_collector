using System.Text.Json;
using DlsiteCollector;
using LocalGameCatalog.Core;
using Xunit;

namespace LocalGameCatalog.Tests;

public class CollectorTests
{
    [Theory]
    [InlineData(" rj01234567 ", "RJ01234567")]
    [InlineData("VJ00000012", "VJ00000012")]
    public void NormalizesPrefixCaseOnly(string raw, string expected)
    {
        Assert.True(DlsiteIds.TryNormalize(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NOID-1")]
    [InlineData("RJ")]
    [InlineData("RJ0123-45")]
    public void RejectsNonProductIds(string raw)
    {
        Assert.False(DlsiteIds.TryNormalize(raw, out _));
    }

    [Fact]
    public void CsvReadsKeyColumnAndQuotedCommas()
    {
        var text = "title,key\r\n\"名前,カンマ\",rj01041722\r\n声,VJ1\r\n";
        var rows = CsvTable.Parse(text);
        Assert.Equal(new[] { "title", "key" }, rows[0]);
        Assert.Equal("名前,カンマ", rows[1][0]);
        Assert.Equal("rj01041722", rows[1][1]);
    }

    [Fact]
    public void ParserReadsPublicProductShape()
    {
        const string json = """
            [{
              "workno": "RJ01041722",
              "work_name": "サンプル",
              "maker_name": "Circle",
              "site_id": "home",
              "regist_date": "2023-03-23 16:00:00",
              "image_main": { "url": "//img.example.test/cover.jpg", "extension": "jpg" }
            }]
            """;

        Assert.True(DlsiteProductParser.TryParse(json, "RJ01041722", "maniax", out var product));
        Assert.NotNull(product);
        Assert.Equal("サンプル", product!.Name);
        Assert.Equal("Circle", product.MakerName);
        Assert.Equal("2023-03-23", product.ReleaseDate);
        Assert.Equal("https://img.example.test/cover.jpg", product.ImageUrl);
        Assert.Equal("https://img.example.test/cover.jpg", product.BackgroundImageUrl);
        Assert.Equal("https://www.dlsite.com/home/work/=/product_id/RJ01041722.html", product.ProductUrl);

        const string withSamples = """
            [{
              "workno": "RJ01799631",
              "work_name": "サンプルゲーム",
              "site_id": "home",
              "image_main": { "url": "//img.example.test/main.jpg", "extension": "jpg" },
              "image_samples": [
                { "url": "//img.example.test/smp1.png", "extension": "png" },
                { "url": "//img.example.test/smp2.jpg", "extension": "jpg" }
              ]
            }]
            """;
        Assert.True(DlsiteProductParser.TryParse(withSamples, "RJ01799631", "maniax", out var sampled));
        Assert.Equal("https://img.example.test/main.jpg", sampled!.ImageUrl);
        Assert.Equal("https://img.example.test/smp1.png", sampled.BackgroundImageUrl);
        Assert.Equal("png", sampled.BackgroundImageExtension);

        Assert.False(DlsiteProductParser.TryParse("<html>not json</html>", "RJ01041722", "maniax", out _));

        const string impossibleDate = """
            [{
              "workno": "RJ01041722",
              "work_name": "サンプル",
              "regist_date": "2024-02-31 00:00:00"
            }]
            """;
        Assert.True(DlsiteProductParser.TryParse(impossibleDate, "RJ01041722", "home", out var undated));
        Assert.Null(undated!.ReleaseDate);
    }

    [Fact]
    public async Task RerunKeepsStableIdAndPreservesFailedRecord()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(input, "key,title\nRJ01234567,ignored\nNOID-1,ignored\n");
        var fetcher = new FakeFetcher();

        var first = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, fetcher, TextWriter.Null, new StringWriter(), CancellationToken.None);
        var firstText = await File.ReadAllTextAsync(output);

        await File.WriteAllTextAsync(input, "key\nRJ01234567\nRJ07654321\n");
        fetcher.Fail.Add("RJ07654321");
        var second = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, fetcher, TextWriter.Null, new StringWriter(), CancellationToken.None);
        var secondText = await File.ReadAllTextAsync(output);

        Assert.Equal(1, first);
        Assert.Equal(1, second);
        Assert.Contains("\"id\":\"dlsite:RJ01234567\"", firstText, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"dlsite:RJ01234567\"", secondText, StringComparison.Ordinal);
        Assert.Contains("media/dlsite/RJ01234567/cover.jpg", secondText, StringComparison.Ordinal);
        Assert.DoesNotContain("RJ07654321", secondText, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "cover.jpg")));
    }

    [Fact]
    public async Task DuplicateKeyStopsWithoutReplacingCatalog()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(output, "{\"schemaVersion\":1}\n");
        await File.WriteAllTextAsync(input, "key\nRJ01234567\nrj01234567\n");
        var stderr = new StringWriter();

        var code = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, new FakeFetcher(), TextWriter.Null, stderr, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("duplicate", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{\"schemaVersion\":1}\n", await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task MalformedFetchDoesNotAbortOtherProducts()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(input, "key\nRJ01234567\nRJ07654321\n");
        var fetcher = new FakeFetcher();
        fetcher.ThrowJson.Add("RJ07654321");

        var code = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, fetcher, TextWriter.Null, new StringWriter(), CancellationToken.None);
        var text = await File.ReadAllTextAsync(output);

        Assert.Equal(1, code);
        Assert.Contains("dlsite:RJ01234567", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RJ07654321", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatalogWriteFailureKeepsPreviousCover()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(input, "key\nRJ01234567\n");
        var previous = new CatalogGame
        {
            SchemaVersion = 1,
            Source = "dlsite",
            SourceId = "RJ01234567",
            Id = "dlsite:RJ01234567",
            Name = "古い",
            ProductUrl = "https://example.test/old",
            CoverImage = "media/dlsite/RJ01234567/cover.png"
        };
        CatalogJsonl.WriteAtomic(output, new[] { previous });
        var cover = Path.Combine(root, "media", "dlsite", "RJ01234567", "cover.png");
        Directory.CreateDirectory(Path.GetDirectoryName(cover)!);
        await File.WriteAllBytesAsync(cover, new byte[] { 9, 9, 9 });
        var attributes = File.GetAttributes(output);
        File.SetAttributes(output, attributes | FileAttributes.ReadOnly);
        try
        {
            var fetcher = new FakeFetcher();
            var code = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, fetcher, TextWriter.Null, new StringWriter(), CancellationToken.None);
            Assert.Equal(2, code);
            Assert.Equal(new byte[] { 9, 9, 9 }, await File.ReadAllBytesAsync(cover));
            Assert.False(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "cover.jpg")));
            Assert.False(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "cover.jpg.new")));
            Assert.False(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "background.png")));
            Assert.False(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "background.png.new")));
        }
        finally
        {
            File.SetAttributes(output, attributes);
        }
    }

    [Fact]
    public async Task BackgroundImageSavesSampleSeparatelyAndReusesSameCover()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var input = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(input, "key\nRJ01234567\nRJ07654321\n");
        var fetcher = new FakeFetcher();
        fetcher.SeparateSample.Add("RJ01234567");

        var code = await CollectorApp.RunAsync(new[] { "--input", input, "--output", output }, fetcher, TextWriter.Null, new StringWriter(), CancellationToken.None);
        var loaded = CatalogJsonl.Read(output);

        Assert.Equal(0, code);
        Assert.Equal("media/dlsite/RJ01234567/cover.jpg", loaded[0].CoverImage);
        Assert.Equal("media/dlsite/RJ01234567/background.png", loaded[0].BackgroundImage);
        Assert.True(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "cover.jpg")));
        Assert.True(File.Exists(Path.Combine(root, "media", "dlsite", "RJ01234567", "background.png")));
        Assert.Equal("media/dlsite/RJ07654321/cover.jpg", loaded[1].CoverImage);
        Assert.Equal("media/dlsite/RJ07654321/cover.jpg", loaded[1].BackgroundImage);
        Assert.False(File.Exists(Path.Combine(root, "media", "dlsite", "RJ07654321", "background.jpg")));
    }

    [Fact]
    public void DmmIdsAndProductParserHandleDoujinAndDlsoftShapes()
    {
        Assert.True(DmmIds.TryNormalize(" D_833343 ", out var doujinId));
        Assert.Equal("d_833343", doujinId);
        Assert.True(DmmIds.TryExtractFromUrl("https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_833343/", out var fromCid));
        Assert.Equal("d_833343", fromCid);
        Assert.True(DmmIds.TryExtractFromUrl("https://dlsoft.dmm.com/detail/silkysall_0047/", out var fromDlsoft));
        Assert.Equal("silkysall_0047", fromDlsoft);
        Assert.False(DmmIds.TryNormalize("bad/id", out _));

        const string doujinHtml = """
            <html><head>
            <script type="application/ld+json">
            {
              "@context": "http://schema.org",
              "@type": "Product",
              "name": "テスト同人漫画",
              "image": [
                "https://doujin-assets.dmm.co.jp/digital/comic/d_833343/d_833343pr.jpg",
                "https://doujin-assets.dmm.co.jp/digital/comic/d_833343/d_833343pr.jpg",
                "https://doujin-assets.dmm.co.jp/digital/comic/d_833343/d_833343jp-001.jpg"
              ],
              "brand": { "@type": "Brand", "name": "テストサークル" },
              "offers": { "url": "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_833343/" }
            }
            </script>
            <script type="application/ld+json">//<![CDATA[
              {"@context":"https://schema.org","@type":"BreadcrumbList","itemListElement":[{"@type":"ListItem","position":1,"item":{"@id":"https://www.dmm.co.jp/dc/doujin/","name":"FANZA同人"}}]};
            //]]></script>
            </head><body><dt>配信開始日</dt><dd>2026/12/23 00:00</dd></body></html>
            """;

        Assert.True(DmmProductParser.TryParse(doujinHtml, "d_833343", "https://fallback.test/", out var doujin));
        Assert.Equal("テスト同人漫画", doujin!.Name);
        Assert.Equal("テストサークル", doujin.MakerName);
        Assert.Equal("2026-12-23", doujin.ReleaseDate);
        Assert.Equal("https://doujin-assets.dmm.co.jp/digital/comic/d_833343/d_833343pr.jpg", doujin.ImageUrl);
        Assert.Equal("https://doujin-assets.dmm.co.jp/digital/comic/d_833343/d_833343jp-001.jpg", doujin.BackgroundImageUrl);

        const string dlsoftHtml = """
            <html><head>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"BreadcrumbList","itemListElement":[{"@type":"ListItem","position":2,"name":"PCゲームサークル","item":"https://dlsoft.dmm.com/list/?maker=12345&sort=ranking"}]}
            </script>
            <script type="application/ld+json">
            {"@context":"https://schema.org/","@type":"Product","name":"テストPCゲーム","image":"https://pics.dmm.com/digital/pcgame/silkysall_0047/silkysall_0047pl.jpg","offers":{"url":"https://dlsoft.dmm.com/detail/silkysall_0047/"}}
            </script>
            </head><body>
            <img src="https://pics.dmm.com/digital/pcgame/silkysall_0047/silkysall_0047jp-001.jpg" />
            <p>配信開始日</p><span>2023/08/25 00:00</span>
            </body></html>
            """;

        Assert.True(DmmProductParser.TryParse(dlsoftHtml, "silkysall_0047", "https://fallback.test/", out var dlsoft));
        Assert.Equal("テストPCゲーム", dlsoft!.Name);
        Assert.Equal("PCゲームサークル", dlsoft.MakerName);
        Assert.Equal("2023-08-25", dlsoft.ReleaseDate);
        Assert.Equal("https://pics.dmm.com/digital/pcgame/silkysall_0047/silkysall_0047pl.jpg", dlsoft.ImageUrl);
        Assert.Equal("https://pics.dmm.com/digital/pcgame/silkysall_0047/silkysall_0047jp-001.jpg", dlsoft.BackgroundImageUrl);
    }

    [Fact]
    public async Task MultiStoreMigrationAndIncrementalMergeWorkEndToEnd()
    {
        var root = Path.Combine(Path.GetTempPath(), "collector-multi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var localCover = Path.Combine(root, "booth-cover.png");
        await File.WriteAllBytesAsync(localCover, new byte[] { 7, 8, 9 });
        var initialCsv = Path.Combine(root, "initial.csv");
        var deltaCsv = Path.Combine(root, "delta.csv");
        var output = Path.Combine(root, "games.jsonl");

        await File.WriteAllTextAsync(
            initialCsv,
            "source,key,purchase_date,rating,favorite,categories,tags,title,product_url,developer,cover_image\n"
            + "dlsite,RJ01234567,2024-03-01,5,true,ゲーム;特選,短編,,,,\n"
            + "fanza,d_833343,2024/06/15,4,false,漫画,連載,,,,\n"
            + $"booth,item42,2024-07-20,,true,CG集,カラー,BOOTH CG集,https://booth.pm/ja/items/42,Boothサークル,\"{localCover}\"\n");

        var dlsiteFetcher = new FakeFetcher();
        var dmmFetcher = new FakeDmmFetcher();
        var firstCode = await CollectorApp.RunAsync(
            new[] { "--input", initialCsv, "--output", output },
            dlsiteFetcher,
            dmmFetcher,
            TextWriter.Null,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, firstCode);
        var initialLoaded = CatalogJsonl.Read(output);
        Assert.Equal(3, initialLoaded.Count);
        Assert.Equal("dlsite:RJ01234567", initialLoaded[0].Id);
        Assert.Equal(100, initialLoaded[0].InitialUserScore);
        Assert.True(initialLoaded[0].InitialFavorite);
        Assert.Equal("2024-03-01", initialLoaded[0].PurchaseDate);
        Assert.Equal("dmm:d_833343", initialLoaded[1].Id);
        Assert.Equal(80, initialLoaded[1].InitialUserScore);
        Assert.Equal("2024-06-15", initialLoaded[1].PurchaseDate);
        Assert.Equal("media/dmm/d_833343/background.png", initialLoaded[1].BackgroundImage);
        Assert.Equal("booth:item42", initialLoaded[2].Id);
        Assert.Null(initialLoaded[2].InitialUserScore);
        Assert.Equal("media/booth/item42/cover.png", initialLoaded[2].CoverImage);
        Assert.Equal("media/booth/item42/cover.png", initialLoaded[2].BackgroundImage);

        // 追加差分 CSV を --merge でマージ（既存 3 件を保持し、新規 1 件を追記）
        await File.WriteAllTextAsync(
            deltaCsv,
            "source,key,purchase_date,rating,categories\n"
            + "dlsite,RJ07654321,2026-12-20,3,CG集\n");

        var mergeCode = await CollectorApp.RunAsync(
            new[] { "--input", deltaCsv, "--output", output, "--merge" },
            dlsiteFetcher,
            dmmFetcher,
            TextWriter.Null,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(0, mergeCode);
        var mergedLoaded = CatalogJsonl.Read(output);
        Assert.Equal(4, mergedLoaded.Count);
        Assert.Equal(
            new[] { "dlsite:RJ01234567", "dmm:d_833343", "booth:item42", "dlsite:RJ07654321" },
            mergedLoaded.Select(g => g.Id).ToArray());
        Assert.Equal(60, mergedLoaded[3].InitialUserScore);
    }

    [Fact]
    public async Task RejectsDmmUrlIdMismatchAndInvalidManualFilenameId()
    {
        const string mismatchedSkuHtml = """
            <html><head>
            <script type="application/ld+json">
            {"@context":"http://schema.org","@type":"Product","name":"別作品","sku":"d_999999","offers":{"url":"https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_999999/"}}
            </script>
            </head></html>
            """;
        Assert.False(DmmProductParser.TryParse(mismatchedSkuHtml, "d_1", "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_1/", out _, out var isMismatch));
        Assert.True(isMismatch);

        var root = Path.Combine(Path.GetTempPath(), "collector-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var localCover = Path.Combine(root, "cover.png");
        await File.WriteAllBytesAsync(localCover, new byte[] { 1, 2, 3 });
        var csv = Path.Combine(root, "input.csv");
        var output = Path.Combine(root, "games.jsonl");
        await File.WriteAllTextAsync(
            csv,
            "source,key,title,product_url,cover_image\n"
            + "dmm,d_1,別URL作品,https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_2/,\n"
            + $"booth,bad*id?,不正ID作品,https://booth.pm/ja/items/1,\"{localCover}\"\n"
            + $"booth,ok_item,正常作品,https://booth.pm/ja/items/2,\"{localCover}\"\n");

        var stderr = new StringWriter();
        var code = await CollectorApp.RunAsync(
            new[] { "--input", csv, "--output", output },
            new FakeFetcher(),
            new FakeDmmFetcher(),
            TextWriter.Null,
            stderr,
            CancellationToken.None);

        Assert.Equal(1, code);
        var loaded = CatalogJsonl.Read(output);
        Assert.Single(loaded);
        Assert.Equal("booth:ok_item", loaded[0].Id);
        Assert.Contains("does not match key", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

        // Fetcher が ID 不一致を返した場合は手動フォールバックで誤登録しないこと
        await File.WriteAllTextAsync(
            csv,
            "source,key,title,product_url\n"
            + "dmm,d_1,誤登録防止,https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_1/\n");
        var mismatchCode = await CollectorApp.RunAsync(
            new[] { "--input", csv, "--output", output },
            new FakeFetcher(),
            new MismatchDmmFetcher(),
            TextWriter.Null,
            new StringWriter(),
            CancellationToken.None);
        Assert.Equal(1, mismatchCode);
        Assert.Empty(CatalogJsonl.Read(output));
    }

    private sealed class MismatchDmmFetcher : IDmmFetcher
    {
        public Task<DmmFetchResult> FetchAsync(string contentId, string? explicitProductUrl, CancellationToken cancellationToken)
        {
            return Task.FromResult(new DmmFetchResult { Error = "id mismatch", IsIdMismatch = true });
        }
    }

    private sealed class FakeDmmFetcher : IDmmFetcher
    {
        public Task<DmmFetchResult> FetchAsync(string contentId, string? explicitProductUrl, CancellationToken cancellationToken)
        {
            var product = new DmmProduct(
                contentId,
                "DMM Title " + contentId,
                "DMM Circle",
                "2024-05-01",
                "https://doujin-assets.dmm.co.jp/digital/comic/" + contentId + "/cover.jpg",
                "jpg",
                "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=" + contentId + "/",
                "https://doujin-assets.dmm.co.jp/digital/comic/" + contentId + "/sample1.png",
                "png");
            return Task.FromResult(new DmmFetchResult
            {
                Product = product,
                CoverBytes = new byte[] { 10, 11, 12 },
                CoverExtension = "jpg",
                BackgroundBytes = new byte[] { 13, 14, 15 },
                BackgroundExtension = "png"
            });
        }
    }

    private sealed class FakeFetcher : IDlsiteFetcher
    {
        public HashSet<string> Fail { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ThrowJson { get; } = new(StringComparer.Ordinal);

        public HashSet<string> SeparateSample { get; } = new(StringComparer.Ordinal);

        public Task<DlsiteFetchResult> FetchAsync(string productId, CancellationToken cancellationToken)
        {
            if (ThrowJson.Contains(productId))
            {
                throw new JsonException("malformed");
            }

            if (Fail.Contains(productId))
            {
                return Task.FromResult(new DlsiteFetchResult { Error = "simulated failure" });
            }

            var coverUrl = "https://img.example.test/" + productId + "_main.jpg";
            var hasSample = SeparateSample.Contains(productId);
            var backgroundUrl = hasSample ? "https://img.example.test/" + productId + "_smp1.png" : coverUrl;
            var backgroundExtension = hasSample ? "png" : "jpg";
            var product = new DlsiteProduct(
                productId,
                "Title " + productId,
                "Maker",
                "home",
                "2020-01-01",
                coverUrl,
                "jpg",
                "https://www.dlsite.com/home/work/=/product_id/" + productId + ".html",
                backgroundUrl,
                backgroundExtension);
            return Task.FromResult(new DlsiteFetchResult
            {
                Product = product,
                CoverBytes = new byte[] { 1, 2, 3 },
                CoverExtension = "jpg",
                BackgroundBytes = hasSample ? new byte[] { 4, 5, 6 } : new byte[] { 1, 2, 3 },
                BackgroundExtension = backgroundExtension
            });
        }
    }
}
