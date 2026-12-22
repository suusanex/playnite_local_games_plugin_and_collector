using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LocalGameCatalog.Core;
using LocalGameCatalog.PlaynitePlugin;
using Playnite;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using Xunit;

namespace LocalGameCatalog.Tests;

public class PluginIntegrationTests
{
    [Fact]
    public void MigrationBackfillsPreExistingWorkProtectsEditsAndExportsStoreFreeCsv()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "playnite-plugin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var coverDir = Path.Combine(tempRoot, "media", "dlsite", "RJ01000001");
            Directory.CreateDirectory(coverDir);
            var coverPath = Path.Combine(coverDir, "cover.jpg");
            File.WriteAllBytes(coverPath, new byte[] { 1, 2, 3 });
            var bgPath = Path.Combine(coverDir, "background.png");
            File.WriteAllBytes(bgPath, new byte[] { 4, 5, 6 });

            var installDir = Path.Combine(tempRoot, "installed-game");
            Directory.CreateDirectory(installDir);

            var api = new FakePlayniteApi(Path.Combine(tempRoot, "ext-data"));
            var savedSnapshots = new List<List<string>>();
            var plugin = new LocalCatalogPlugin(api, s => savedSnapshots.Add(new List<string>(s.MigratedGameIds)));
            var catalogPath = Path.Combine(tempRoot, "games.jsonl");
            ((LocalCatalogSettingsViewModel)plugin.GetSettings(false)).Settings.CatalogPath = catalogPath;

            // PR #2 時点で既に登録されていた作品（追加日は取込時刻、評価未設定、既存タグあり）
            var existingSource = new GameSource("DLsite");
            api.Database.Sources.Add(existingSource);
            var existingTag = new Tag("既設タグ");
            api.Database.Tags.Add(existingTag);
            var pr2Game = new Game("旧タイトル")
            {
                GameId = "dlsite:RJ01000001",
                PluginId = plugin.Id,
                SourceId = existingSource.Id,
                Added = new DateTime(2026, 12, 22, 10, 0, 0),
                UserScore = null,
                Favorite = false,
                TagIds = new List<Guid> { existingTag.Id }
            };
            api.Database.Games.Add(pr2Game);

            // 初回移行カタログ: PR #2 登録済み DLsite ゲーム + 新規 DMM 漫画 + 重複のため後で Hidden にする作品
            var initialGames = new[]
            {
                new CatalogGame
                {
                    SchemaVersion = 1,
                    Source = "dlsite",
                    SourceId = "RJ01000001",
                    Id = "dlsite:RJ01000001",
                    Name = "DLsiteゲーム",
                    ProductUrl = "https://www.dlsite.com/maniax/work/=/product_id/RJ01000001.html",
                    CoverImage = "media/dlsite/RJ01000001/cover.jpg",
                    BackgroundImage = "media/dlsite/RJ01000001/background.png",
                    Developer = "CircleOne",
                    ReleaseDate = "2023-05-01",
                    PurchaseDate = "2023-06-10",
                    InitialUserScore = 100,
                    InitialFavorite = true,
                    InitialCategories = new[] { "ゲーム", "特選" },
                    InitialTags = new[] { "短編", "DLsite購入" },
                    InitialInstallDirectory = installDir
                },
                new CatalogGame
                {
                    SchemaVersion = 1,
                    Source = "dmm",
                    SourceId = "d_833343",
                    Id = "dmm:d_833343",
                    Name = "DMM漫画",
                    ProductUrl = "https://www.dmm.co.jp/dc/doujin/-/detail/=/cid=d_833343/",
                    CoverImage = "",
                    BackgroundImage = "",
                    Developer = "CircleTwo",
                    ReleaseDate = "2024-01-20",
                    PurchaseDate = "2024-02-01",
                    InitialUserScore = 80,
                    InitialFavorite = false,
                    InitialCategories = new[] { "漫画", "DMM購入" },
                    InitialTags = new[] { "連載" }
                }
            };
            CatalogJsonl.WriteAtomic(catalogPath, initialGames);

            // 明示的な初回移行補完を実行
            var summary = plugin.ApplyInitialMigration(catalogPath);
            Assert.Equal(1, summary.Added);
            Assert.Equal(1, summary.Updated);

            var allGames = api.Database.Games.ToList();
            Assert.Equal(2, allGames.Count);

            var migratedPr2 = allGames.Single(g => g.GameId == "dlsite:RJ01000001");
            Assert.Equal("DLsiteゲーム", migratedPr2.Name);
            Assert.Equal(new DateTime(2023, 6, 10), migratedPr2.Added);
            Assert.Equal(100, migratedPr2.UserScore);
            Assert.True(migratedPr2.Favorite);
            Assert.Equal(installDir, migratedPr2.InstallDirectory);
            Assert.True(migratedPr2.IsInstalled);
            Assert.Contains(existingTag.Id, migratedPr2.TagIds); // PR #2 既設タグ保持
            Assert.NotEmpty(migratedPr2.CoverImage);
            Assert.NotEmpty(migratedPr2.BackgroundImage);
            Assert.Contains(migratedPr2.Links, l => l.Name == "Product page" && l.Url == "https://www.dlsite.com/maniax/work/=/product_id/RJ01000001.html");

            var newDmm = allGames.Single(g => g.GameId == "dmm:d_833343");
            Assert.Equal("DMM", api.Database.Sources.Get(newDmm.SourceId).Name);
            Assert.Equal(new DateTime(2024, 2, 1), newDmm.Added);
            Assert.Equal(80, newDmm.UserScore);

            // PUR-004: GetGameMenuItems には「インストール先フォルダを開く」のみ（ストアページ重複なし）
            var menuItemsInstalled = plugin.GetGameMenuItems(new GetGameMenuItemsArgs { Games = new List<Game> { migratedPr2 } }).ToList();
            Assert.Single(menuItemsInstalled);
            Assert.Equal("インストール先フォルダを開く", menuItemsInstalled[0].Description);
            var menuItemsUninstalled = plugin.GetGameMenuItems(new GetGameMenuItemsArgs { Games = new List<Game> { newDmm } }).ToList();
            Assert.Empty(menuItemsUninstalled);

            // ユーザーが Playnite 上で評価消去・お気に入り解除・タグ/カテゴリ編集・メモ記入・非表示化を実施
            migratedPr2.UserScore = null;
            migratedPr2.Favorite = false;
            migratedPr2.Notes = "https://www.dlsite.com/private-note";
            var userTag = new Tag("プレイ済み");
            api.Database.Tags.Add(userTag);
            migratedPr2.TagIds = new List<Guid> { userTag.Id };
            migratedPr2.CategoryIds = new List<Guid>();
            newDmm.Hidden = true;

            // 差分作品を追加して通常 ImportGames を再実行
            var deltaGames = initialGames.Concat(new[]
            {
                new CatalogGame
                {
                    SchemaVersion = 1,
                    Source = "dmm",
                    SourceId = "silkysall_0047",
                    Id = "dmm:silkysall_0047",
                    Name = "DMM追加ゲーム",
                    ProductUrl = "https://dlsoft.dmm.com/detail/silkysall_0047/",
                    Developer = "CircleThree",
                    PurchaseDate = "2026-12-23",
                    InitialUserScore = 60,
                    InitialCategories = new[] { "CG集" }
                }
            }).ToList();
            CatalogJsonl.WriteAtomic(catalogPath, deltaGames);

            var imported = plugin.ImportGames(new LibraryImportGamesArgs()).ToList();
            Assert.Equal(3, imported.Count);
            Assert.Equal(3, api.Database.Games.Count); // 重複なし

            // 通常更新後、ユーザーの値削除・編集・Hidden が完全に維持されていること
            Assert.Null(migratedPr2.UserScore);
            Assert.False(migratedPr2.Favorite);
            Assert.Equal(new DateTime(2023, 6, 10), migratedPr2.Added);
            Assert.Equal(new List<Guid> { userTag.Id }, migratedPr2.TagIds);
            Assert.Empty(migratedPr2.CategoryIds);
            Assert.Equal(installDir, migratedPr2.InstallDirectory);
            Assert.True(newDmm.Hidden);

            var addedDelta = api.Database.Games.Single(g => g.GameId == "dmm:silkysall_0047");
            Assert.Equal(new DateTime(2026, 12, 23), addedDelta.Added);
            Assert.Equal(60, addedDelta.UserScore);

            // 再実行ガード: 移行後に Added や評価を変更してから ApplyInitialMigration を誤って再実行しても上書きされないこと
            migratedPr2.Added = new DateTime(2022, 1, 5);
            addedDelta.Added = new DateTime(2026, 12, 25);
            addedDelta.UserScore = null;
            var secondMigration = plugin.ApplyInitialMigration(catalogPath);
            Assert.Equal(0, secondMigration.Added);
            Assert.Equal(0, secondMigration.Updated);
            Assert.Equal(new DateTime(2022, 1, 5), migratedPr2.Added);
            Assert.Equal(new DateTime(2026, 12, 25), addedDelta.Added);
            Assert.Null(addedDelta.UserScore);
            Assert.Equal(2, savedSnapshots.Count);
            Assert.Equal(new[] { "dlsite:RJ01000001", "dmm:d_833343", "dmm:silkysall_0047" }, savedSnapshots[1]);

            // 非 d_ DMM 商品 ID（silkysall_0047）をタグに付けた場合も AI CSV から除外されること
            var leakTag = new Tag("silkysall_0047");
            api.Database.Tags.Add(leakTag);
            addedDelta.TagIds = new List<Guid> { leakTag.Id };

            // カタログ JSONL と同じパスへの CSV 書き出しは拒否し、既存カタログを壊さないこと
            var originalCatalogText = File.ReadAllText(catalogPath);
            Assert.Throws<ArgumentException>(() => plugin.ExportPersonalDataCsv(catalogPath));
            Assert.Equal(originalCatalogText, File.ReadAllText(catalogPath));

            // AI パーソナルデータ CSV 書き出し（Hidden 除外、ストア情報・メモなし、購入順）
            var exportPath = Path.Combine(tempRoot, "ai-export.csv");
            var exportedCount = plugin.ExportPersonalDataCsv(exportPath);
            Assert.Equal(2, exportedCount);

            var csvText = File.ReadAllText(exportPath);
            var lines = csvText.TrimEnd('\n').Split('\n');
            Assert.Equal(PersonalDataCsvExporter.HeaderLine, lines[0]);
            Assert.Equal("DLsiteゲーム,CircleOne,2023-05-01,2022-01-05,,false,,,プレイ済み", lines[1]);
            Assert.Equal("DMM追加ゲーム,CircleThree,,2026-12-25,,false,,CG集,", lines[2]);
            Assert.DoesNotContain("DMM漫画", csvText, StringComparison.Ordinal);
            Assert.DoesNotContain("private-note", csvText, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", csvText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(installDir, csvText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RJ01000001", csvText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("silkysall_0047", csvText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class FakePlayniteApi : IPlayniteAPI
    {
        public FakePlayniteApi(string extensionsDataPath)
        {
            Database = new FakeGameDatabaseApi();
            Paths = new FakePathsApi(extensionsDataPath);
        }

        public IMainViewAPI MainView => throw new NotSupportedException();
        public IGameDatabaseAPI Database { get; }
        public IDialogsFactory Dialogs => throw new NotSupportedException();
        public IPlaynitePathsAPI Paths { get; }
        public INotificationsAPI Notifications => throw new NotSupportedException();
        public IPlayniteInfoAPI ApplicationInfo => throw new NotSupportedException();
        public IWebViewFactory WebViews => throw new NotSupportedException();
        public IResourceProvider Resources => throw new NotSupportedException();
        public IUriHandlerAPI UriHandler => throw new NotSupportedException();
        public IPlayniteSettingsAPI ApplicationSettings => throw new NotSupportedException();
        public IAddons Addons => throw new NotSupportedException();
        public IEmulationAPI Emulation => throw new NotSupportedException();

        public string ExpandGameVariables(Game game, string inputString) => throw new NotSupportedException();
        public string ExpandGameVariables(Game game, string inputString, string emulatorDir) => throw new NotSupportedException();
        public GameAction ExpandGameVariables(Game game, GameAction action) => throw new NotSupportedException();
        public void StartGame(Guid gameId) => throw new NotSupportedException();
        public void StartGameAction(Guid gameId, GameAction action) => throw new NotSupportedException();
        public void InstallGame(Guid gameId) => throw new NotSupportedException();
        public void UninstallGame(Guid gameId) => throw new NotSupportedException();
        public void AddCustomElementSupport(Plugin source, AddCustomElementSupportArgs args) => throw new NotSupportedException();
        public void AddSettingsSupport(Plugin source, AddSettingsSupportArgs args) => throw new NotSupportedException();
        public void AddConvertersSupport(Plugin source, AddConvertersSupportArgs args) => throw new NotSupportedException();
        public List<GamepadController> GetConnectedControllers() => throw new NotSupportedException();
        public IReadOnlyList<IGamepad> GetConnectedControllers2() => throw new NotSupportedException();
    }

    private sealed class FakePathsApi : IPlaynitePathsAPI
    {
        public FakePathsApi(string extensionsDataPath)
        {
            ExtensionsDataPath = extensionsDataPath;
            Directory.CreateDirectory(extensionsDataPath);
        }

        public bool IsPortable => true;
        public string ApplicationPath => "";
        public string ConfigurationPath => "";
        public string ExtensionsDataPath { get; }
    }

    private sealed class FakeGameDatabaseApi : IGameDatabaseAPI
    {
        private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);

        public string DatabasePath => "";
        public IItemCollection<Game> Games { get; } = new FakeItemCollection<Game>(g => g.Id, g => g.Name, n => new Game(n));
        public IItemCollection<Platform> Platforms { get; } = new FakeItemCollection<Platform>(x => x.Id, x => x.Name, n => new Platform(n));
        public IItemCollection<Emulator> Emulators { get; } = new FakeItemCollection<Emulator>(x => x.Id, x => x.Name, n => new Emulator(n));
        public IItemCollection<Genre> Genres { get; } = new FakeItemCollection<Genre>(x => x.Id, x => x.Name, n => new Genre(n));
        public IItemCollection<Company> Companies { get; } = new FakeItemCollection<Company>(x => x.Id, x => x.Name, n => new Company(n));
        public IItemCollection<Tag> Tags { get; } = new FakeItemCollection<Tag>(x => x.Id, x => x.Name, n => new Tag(n));
        public IItemCollection<Category> Categories { get; } = new FakeItemCollection<Category>(x => x.Id, x => x.Name, n => new Category(n));
        public IItemCollection<Series> Series { get; } = new FakeItemCollection<Series>(x => x.Id, x => x.Name, n => new Series(n));
        public IItemCollection<AgeRating> AgeRatings { get; } = new FakeItemCollection<AgeRating>(x => x.Id, x => x.Name, n => new AgeRating(n));
        public IItemCollection<Region> Regions { get; } = new FakeItemCollection<Region>(x => x.Id, x => x.Name, n => new Region(n));
        public IItemCollection<GameSource> Sources { get; } = new FakeItemCollection<GameSource>(x => x.Id, x => x.Name, n => new GameSource(n));
        public IItemCollection<GameFeature> Features { get; } = new FakeItemCollection<GameFeature>(x => x.Id, x => x.Name, n => new GameFeature(n));
        public IItemCollection<GameScannerConfig> GameScanners { get; } = new FakeItemCollection<GameScannerConfig>(x => x.Id, x => x.Name, n => new GameScannerConfig());
        public IItemCollection<CompletionStatus> CompletionStatuses { get; } = new FakeItemCollection<CompletionStatus>(x => x.Id, x => x.Name, n => new CompletionStatus(n));
        public IItemCollection<ImportExclusionItem> ImportExclusions { get; } = new FakeItemCollection<ImportExclusionItem>(x => x.Id, x => x.Name, n => new ImportExclusionItem());
        public IItemCollection<FilterPreset> FilterPresets { get; } = new FakeItemCollection<FilterPreset>(x => x.Id, x => x.Name, n => new FilterPreset());
        public bool IsOpen => true;
        public event EventHandler? DatabaseOpened { add { } remove { } }

        public string AddFile(string path, Guid parentId)
        {
            var id = parentId.ToString("N") + "/" + Guid.NewGuid().ToString("N") + Path.GetExtension(path);
            files[id] = path;
            return id;
        }

        public void SaveFile(string id, string path) => throw new NotSupportedException();
        public void RemoveFile(string id) => files.Remove(id);
        public IDisposable BufferedUpdate() => new NoopDisposable();
        public void BeginBufferUpdate() { }
        public void EndBufferUpdate() { }
        public string GetFileStoragePath(Guid parentId) => "";
        public string GetFullFilePath(string databasePath) => files.TryGetValue(databasePath, out var path) ? path : "";
        public Game ImportGame(GameMetadata game) => throw new NotSupportedException();
        public Game ImportGame(GameMetadata game, LibraryPlugin sourcePlugin) => throw new NotSupportedException();
        public bool GetGameMatchesFilter(Game game, FilterPresetSettings filterSettings) => false;
        public IEnumerable<Game> GetFilteredGames(FilterPresetSettings filterSettings) => Enumerable.Empty<Game>();
        public bool GetGameMatchesFilter(Game game, FilterPresetSettings filterSettings, bool useFuzzyNameMatch) => false;
        public IEnumerable<Game> GetFilteredGames(FilterPresetSettings filterSettings, bool useFuzzyNameMatch) => Enumerable.Empty<Game>();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class FakeItemCollection<T> : IItemCollection<T> where T : DatabaseObject
    {
        private readonly List<T> items = new();
        private readonly Func<T, Guid> getId;
        private readonly Func<T, string> getName;
        private readonly Func<string, T> create;

        public FakeItemCollection(Func<T, Guid> getId, Func<T, string> getName, Func<string, T> create)
        {
            this.getId = getId;
            this.getName = getName;
            this.create = create;
        }

        public T this[Guid id]
        {
            get => Get(id) ?? throw new KeyNotFoundException();
            set => Update(value);
        }

        public int Count => items.Count;
        public bool IsReadOnly => false;
        public GameDatabaseCollection CollectionType => GameDatabaseCollection.Games;
        public event EventHandler<ItemCollectionChangedEventArgs<T>>? ItemCollectionChanged { add { } remove { } }
        public event EventHandler<ItemUpdatedEventArgs<T>>? ItemUpdated { add { } remove { } }
        public bool ContainsItem(Guid id) => items.Any(x => getId(x) == id);

        public void Add(T item)
        {
            if (item.Id == Guid.Empty)
            {
                item.Id = Guid.NewGuid();
            }

            if (item is Game game)
            {
                // Playnite 本体が Games.Add で Added を現在時刻へ上書きする挙動を再現する。
                game.Added = new DateTime(2099, 1, 1);
            }

            items.Add(item);
        }

        public T Add(string itemName)
        {
            var existing = items.FirstOrDefault(x => getName(x) == itemName);
            if (existing != null)
            {
                return existing;
            }

            var created = create(itemName);
            Add(created);
            return created;
        }

        public T Add(string itemName, Func<T, string, bool> existingComparer) => Add(itemName);
        public IEnumerable<T> Add(List<string> items) => items.Select(Add).ToList();
        public T Add(MetadataProperty property) => throw new NotSupportedException();
        public IEnumerable<T> Add(IEnumerable<MetadataProperty> properties) => throw new NotSupportedException();
        public IEnumerable<T> Add(List<string> items, Func<T, string, bool> existingComparer) => Add(items);
        public void Add(IEnumerable<T> newItems)
        {
            foreach (var item in newItems)
            {
                Add(item);
            }
        }

        public void Clear() => items.Clear();
        public bool Contains(T item) => items.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => items.CopyTo(array, arrayIndex);
        public T Get(Guid id) => items.FirstOrDefault(x => getId(x) == id)!;
        public List<T> Get(IList<Guid> ids) => items.Where(x => ids.Contains(getId(x))).ToList();
        public IEnumerable<T> GetClone() => items.ToList();
        public IEnumerator<T> GetEnumerator() => items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool Remove(T item) => items.Remove(item);
        public bool Remove(Guid id)
        {
            var found = Get(id);
            return found != null && items.Remove(found);
        }

        public bool Remove(IEnumerable<T> removeItems)
        {
            var removedAny = false;
            foreach (var item in removeItems.ToList())
            {
                removedAny |= Remove(item);
            }

            return removedAny;
        }

        public void Update(T item)
        {
            var index = items.FindIndex(x => getId(x) == getId(item));
            if (index >= 0)
            {
                items[index] = item;
            }
        }

        public void Update(IEnumerable<T> updateItems)
        {
            foreach (var item in updateItems)
            {
                Update(item);
            }
        }

        public IDisposable BufferedUpdate() => new NoopDisposable();
        public void BeginBufferUpdate() { }
        public void EndBufferUpdate() { }
        public void Dispose() { }
    }
}
