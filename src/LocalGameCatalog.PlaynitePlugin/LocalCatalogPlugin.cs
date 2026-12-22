using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using LocalGameCatalog.Core;
using Playnite;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

[assembly: InternalsVisibleTo("LocalGameCatalog.Tests")]

namespace LocalGameCatalog.PlaynitePlugin
{
    internal sealed class MigrationImportSummary
    {
        public MigrationImportSummary(int added, int updated, int skippedExcluded)
        {
            Added = added;
            Updated = updated;
            SkippedExcluded = skippedExcluded;
        }

        public int Added { get; }

        public int Updated { get; }

        public int SkippedExcluded { get; }
    }

    public sealed class LocalCatalogPlugin : LibraryPlugin
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private const string ProductLinkName = "Product page";
        private readonly LocalCatalogSettingsViewModel settings;
        private readonly Action<LocalCatalogSettings> persistSettings;

        public LocalCatalogPlugin(IPlayniteAPI api)
            : this(api, null)
        {
        }

        internal LocalCatalogPlugin(IPlayniteAPI api, Action<LocalCatalogSettings>? persistSettings)
            : base(api)
        {
            this.persistSettings = persistSettings ?? SavePluginSettings;
            settings = new LocalCatalogSettingsViewModel(this);
            Properties = new LibraryPluginProperties
            {
                HasSettings = true,
                HasCustomizedGameImport = true
            };
        }

        public override Guid Id { get; } = new Guid("5f0c2a7e-1b44-4c9a-8e3d-7a6b9c0d1e2f");

        public override string Name => "Local Game Catalog";

        public override string LibraryIcon
        {
            get
            {
                var assemblyPath = Assembly.GetExecutingAssembly().Location;
                var directory = Path.GetDirectoryName(assemblyPath) ?? "";
                return Path.Combine(directory, "icon.png");
            }
        }

        public override ISettings GetSettings(bool firstRunSettingsView)
        {
            return settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettingsView)
        {
            return new LocalCatalogSettingsView();
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                MenuSection = "@Local Game Catalog",
                Description = "初回移行データを反映（既存作品の購入日・未設定評価等を補完）",
                Action = _ => RunInitialMigrationInteractive()
            };

            yield return new MainMenuItem
            {
                MenuSection = "@Local Game Catalog",
                Description = "AI パーソナルデータ CSV を書き出す",
                Action = _ => RunExportPersonalDataInteractive()
            };
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            // ストアページ起動は既存の Product page リンクに一本化する。
            if (args?.Games == null || args.Games.Count != 1)
            {
                yield break;
            }

            var game = args.Games[0];
            if (game == null || game.PluginId != Id || string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                yield break;
            }

            yield return new GameMenuItem
            {
                Description = "インストール先フォルダを開く",
                Action = _ => OpenInstallDirectory(game.InstallDirectory)
            };
        }

        public override IEnumerable<Game> ImportGames(LibraryImportGamesArgs args)
        {
            var catalogPath = settings.Settings.CatalogPath;
            if (!TryReadCatalog(catalogPath, out var records))
            {
                yield break;
            }

            Logger.Info("Importing local catalog from " + catalogPath);
            var migratedSet = new HashSet<string>(settings.Settings.MigratedGameIds ?? new List<string>(), StringComparer.Ordinal);
            var migratedChanged = false;
            var added = 0;
            var updated = 0;
            foreach (var record in records)
            {
                args.CancelToken.ThrowIfCancellationRequested();
                if (IsExcluded(record.Id))
                {
                    Logger.Info("Skipped excluded catalog game " + record.Id);
                    continue;
                }

                var existing = PlayniteApi.Database.Games.FirstOrDefault(game => game.PluginId == Id && game.GameId == record.Id);
                if (existing == null)
                {
                    var created = CreateAndStoreNewGame(record, catalogPath);
                    if (migratedSet.Add(record.Id))
                    {
                        migratedChanged = true;
                    }

                    added++;
                    yield return created;
                    continue;
                }

                // 通常更新では客観メタデータのみを更新し、購入日・評価・お気に入り・分類・タグ・インストール先等のユーザー状態は一切触らない。
                ApplyCatalogFields(existing, record, catalogPath);
                PlayniteApi.Database.Games.Update(existing);
                updated++;
                yield return existing;
            }

            if (migratedChanged)
            {
                settings.Settings.MigratedGameIds = migratedSet.OrderBy(id => id, StringComparer.Ordinal).ToList();
                persistSettings(settings.Settings);
            }

            Logger.Info("Local catalog import finished. added=" + added.ToString(CultureInfo.InvariantCulture) + " updated=" + updated.ToString(CultureInfo.InvariantCulture));
        }

        internal MigrationImportSummary ApplyInitialMigration(string catalogPath)
        {
            var records = CatalogJsonl.Read(catalogPath);
            var migratedSet = new HashSet<string>(settings.Settings.MigratedGameIds ?? new List<string>(), StringComparer.Ordinal);
            var migratedChanged = false;
            var added = 0;
            var updated = 0;
            var skippedExcluded = 0;
            foreach (var record in records)
            {
                if (IsExcluded(record.Id))
                {
                    skippedExcluded++;
                    continue;
                }

                var existing = PlayniteApi.Database.Games.FirstOrDefault(game => game.PluginId == Id && game.GameId == record.Id);
                if (existing == null)
                {
                    CreateAndStoreNewGame(record, catalogPath);
                    if (migratedSet.Add(record.Id))
                    {
                        migratedChanged = true;
                    }

                    added++;
                    continue;
                }

                ApplyCatalogFields(existing, record, catalogPath);
                if (migratedSet.Add(record.Id))
                {
                    // 初回移行補完は作品ごとに 1 回限りとし、再実行時にユーザーの Added 等を上書きしない。
                    ApplyInitialMigrationBackfill(existing, record);
                    migratedChanged = true;
                    updated++;
                }

                PlayniteApi.Database.Games.Update(existing);
            }

            if (migratedChanged)
            {
                settings.Settings.MigratedGameIds = migratedSet.OrderBy(id => id, StringComparer.Ordinal).ToList();
                persistSettings(settings.Settings);
            }

            Logger.Info(
                "Initial migration backfill finished. added=" + added.ToString(CultureInfo.InvariantCulture)
                + " updated=" + updated.ToString(CultureInfo.InvariantCulture)
                + " skippedExcluded=" + skippedExcluded.ToString(CultureInfo.InvariantCulture));
            return new MigrationImportSummary(added, updated, skippedExcluded);
        }

        internal int ExportPersonalDataCsv(string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("出力先パスが空です。", nameof(outputPath));
            }

            var catalogPath = settings.Settings.CatalogPath;
            if (!string.IsNullOrWhiteSpace(catalogPath)
                && string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(catalogPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("AI パーソナルデータ CSV の出力先にカタログ JSONL と同じファイルは指定できません。", nameof(outputPath));
            }

            var pluginGames = PlayniteApi.Database.Games
                .Where(game => game != null && game.PluginId == Id)
                .ToList();

            var storeNames = new HashSet<string>(StringComparer.Ordinal);
            var storeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var game in pluginGames)
            {
                if (!string.IsNullOrWhiteSpace(game.GameId))
                {
                    storeIds.Add(game.GameId);
                    var colonIndex = game.GameId.IndexOf(':');
                    if (colonIndex >= 0 && colonIndex + 1 < game.GameId.Length)
                    {
                        storeIds.Add(game.GameId.Substring(colonIndex + 1));
                    }
                }

                if (game.SourceId == Guid.Empty)
                {
                    continue;
                }

                var source = PlayniteApi.Database.Sources.Get(game.SourceId);
                if (source != null && !string.IsNullOrWhiteSpace(source.Name))
                {
                    storeNames.Add(source.Name.Trim());
                }
            }

            var records = new List<PersonalDataGameRecord>();
            foreach (var game in pluginGames)
            {
                if (game.Hidden)
                {
                    continue;
                }

                records.Add(new PersonalDataGameRecord
                {
                    Title = game.Name ?? "",
                    Developer = ResolveFirstCompanyName(game.DeveloperIds),
                    ReleaseDate = FormatReleaseDate(game.ReleaseDate),
                    AddedDate = FormatAddedDate(game.Added),
                    UserScore = game.UserScore,
                    Favorite = game.Favorite,
                    CompletionStatus = ResolveCompletionStatusName(game.CompletionStatusId),
                    Categories = ResolveCategoryNames(game.CategoryIds),
                    Tags = ResolveTagNames(game.TagIds)
                });
            }

            PersonalDataCsvExporter.WriteAtomic(outputPath, records, storeNames, storeIds);
            Logger.Info("Exported AI personal data CSV. count=" + records.Count.ToString(CultureInfo.InvariantCulture) + " path=" + outputPath);
            return records.Count;
        }

        private void RunInitialMigrationInteractive()
        {
            var catalogPath = settings.Settings.CatalogPath;
            if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            {
                PlayniteApi.Dialogs.ShowErrorMessage("カタログ JSONL のパスが未設定、またはファイルが見つかりません。", Name);
                return;
            }

            var answer = PlayniteApi.Dialogs.ShowMessage(
                "初回移行データを反映します。\n"
                + "・未登録の作品は購入日・評価・お気に入り・カテゴリ・タグ・インストール先を含めて追加します。\n"
                + "・すでに登録済みの作品（PR #2 で登録した作品等）には、有効な購入日で追加日（Added）を更新し、未設定の評価・お気に入り・インストール先と不足分のカテゴリ・タグを補完します。\n\n"
                + "実行しますか？",
                "初回移行データの反映",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                var summary = ApplyInitialMigration(catalogPath);
                PlayniteApi.Dialogs.ShowMessage(
                    "初回移行データの反映が完了しました。\n"
                    + "追加: " + summary.Added.ToString(CultureInfo.InvariantCulture) + " 件 / 更新（補完）: " + summary.Updated.ToString(CultureInfo.InvariantCulture) + " 件",
                    "初回移行データの反映");
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Logger.Error(exception, "Failed to apply initial migration.");
                PlayniteApi.Dialogs.ShowErrorMessage("初回移行データの反映に失敗しました: " + exception.Message, Name);
            }
        }

        private void RunExportPersonalDataInteractive()
        {
            var outputPath = settings.Settings.PersonalDataExportPath;
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                outputPath = PlayniteApi.Dialogs.SaveFile("CSV (*.csv)|*.csv", promptOverwrite: true);
                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    return;
                }
            }

            try
            {
                var count = ExportPersonalDataCsv(outputPath);
                PlayniteApi.Dialogs.ShowMessage(
                    "AI パーソナルデータ CSV を書き出しました。\n"
                    + "出力件数: " + count.ToString(CultureInfo.InvariantCulture) + " 件\n"
                    + "出力先: " + outputPath,
                    "AI パーソナルデータ CSV 書き出し");
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException || exception is ArgumentException)
            {
                Logger.Error(exception, "Failed to export AI personal data CSV.");
                PlayniteApi.Dialogs.ShowErrorMessage("AI パーソナルデータ CSV の書き出しに失敗しました: " + exception.Message, Name);
            }
        }

        private void OpenInstallDirectory(string installDirectory)
        {
            if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
            {
                PlayniteApi.Dialogs.ShowErrorMessage("インストール先フォルダが見つかりません: " + installDirectory, Name);
                return;
            }

            try
            {
                var fullPath = Path.GetFullPath(installDirectory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + fullPath + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidOperationException || exception is System.ComponentModel.Win32Exception || exception is ArgumentException)
            {
                Logger.Error(exception, "Failed to open install directory: " + installDirectory);
                PlayniteApi.Dialogs.ShowErrorMessage("インストール先フォルダを開けませんでした: " + exception.Message, Name);
            }
        }

        private bool TryReadCatalog(string? catalogPath, out IReadOnlyList<CatalogGame> records)
        {
            records = Array.Empty<CatalogGame>();
            if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            {
                Logger.Error("Catalog path is not configured or missing: " + catalogPath);
                return false;
            }

            try
            {
                records = CatalogJsonl.Read(catalogPath!);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is InvalidDataException)
            {
                Logger.Error(exception, "Failed to read the local game catalog.");
                return false;
            }
        }

        private Game CreateAndStoreNewGame(CatalogGame record, string catalogPath)
        {
            var created = CreateGame(record);
            PlayniteApi.Database.Games.Add(created);
            // Games.Add が Added を現在時刻で上書きする場合に備え、追加後に購入日を再適用する。
            if (CatalogDates.TryParsePurchaseDate(record.PurchaseDate, out var purchasedAt))
            {
                created.Added = purchasedAt;
            }

            ApplyCover(created, catalogPath, record.CoverImage);
            ApplyBackground(created, catalogPath, record.BackgroundImage);
            PlayniteApi.Database.Games.Update(created);
            return created;
        }

        private Game CreateGame(CatalogGame record)
        {
            var game = new Game(record.Name)
            {
                GameId = record.Id,
                PluginId = Id,
                SourceId = GetOrCreateSource(CatalogSources.DisplayName(record.Source)).Id
            };
            ApplyProductLink(game, record.ProductUrl);
            ApplyDeveloper(game, record.Developer);
            ApplyReleaseDate(game, record.ReleaseDate);
            ApplyInitialSeedFields(game, record);
            return game;
        }

        private void ApplyInitialSeedFields(Game game, CatalogGame record)
        {
            if (CatalogDates.TryParsePurchaseDate(record.PurchaseDate, out var purchasedAt))
            {
                game.Added = purchasedAt;
            }

            if (record.InitialUserScore.HasValue)
            {
                game.UserScore = record.InitialUserScore.Value;
            }

            if (record.InitialFavorite.HasValue)
            {
                game.Favorite = record.InitialFavorite.Value;
            }

            MergeCategories(game, record.InitialCategories);
            MergeTags(game, record.InitialTags);

            if (!string.IsNullOrWhiteSpace(record.InitialInstallDirectory))
            {
                game.InstallDirectory = record.InitialInstallDirectory;
                game.IsInstalled = true;
            }
        }

        private void ApplyInitialMigrationBackfill(Game game, CatalogGame record)
        {
            if (CatalogDates.TryParsePurchaseDate(record.PurchaseDate, out var purchasedAt))
            {
                game.Added = purchasedAt;
            }

            if (!game.UserScore.HasValue && record.InitialUserScore.HasValue)
            {
                game.UserScore = record.InitialUserScore.Value;
            }

            if (!game.Favorite && record.InitialFavorite == true)
            {
                game.Favorite = true;
            }

            MergeCategories(game, record.InitialCategories);
            MergeTags(game, record.InitialTags);

            if (string.IsNullOrWhiteSpace(game.InstallDirectory) && !string.IsNullOrWhiteSpace(record.InitialInstallDirectory))
            {
                game.InstallDirectory = record.InitialInstallDirectory;
                game.IsInstalled = true;
            }
        }

        private void ApplyCatalogFields(Game game, CatalogGame record, string catalogPath)
        {
            if (!string.Equals(game.Name, record.Name, StringComparison.Ordinal))
            {
                game.Name = record.Name;
            }

            var sourceId = GetOrCreateSource(CatalogSources.DisplayName(record.Source)).Id;
            if (game.SourceId != sourceId)
            {
                game.SourceId = sourceId;
            }

            ApplyProductLink(game, record.ProductUrl);
            ApplyDeveloper(game, record.Developer);
            ApplyReleaseDate(game, record.ReleaseDate);
            ApplyCover(game, catalogPath, record.CoverImage);
            ApplyBackground(game, catalogPath, record.BackgroundImage);
        }

        private void MergeCategories(Game game, IReadOnlyList<string>? names)
        {
            if (names == null || names.Count == 0)
            {
                return;
            }

            if (game.CategoryIds == null)
            {
                game.CategoryIds = new List<Guid>();
            }

            foreach (var raw in names)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                var category = GetOrCreateCategory(trimmed);
                if (!game.CategoryIds.Contains(category.Id))
                {
                    game.CategoryIds.Add(category.Id);
                }
            }
        }

        private void MergeTags(Game game, IReadOnlyList<string>? names)
        {
            if (names == null || names.Count == 0)
            {
                return;
            }

            if (game.TagIds == null)
            {
                game.TagIds = new List<Guid>();
            }

            foreach (var raw in names)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                var tag = GetOrCreateTag(trimmed);
                if (!game.TagIds.Contains(tag.Id))
                {
                    game.TagIds.Add(tag.Id);
                }
            }
        }

        private static void ApplyProductLink(Game game, string productUrl)
        {
            if (game.Links == null)
            {
                game.Links = new ObservableCollection<Link>();
            }

            var link = game.Links.FirstOrDefault(item => item != null && item.Name == ProductLinkName);
            if (link == null)
            {
                game.Links.Add(new Link(ProductLinkName, productUrl));
                return;
            }

            if (!string.Equals(link.Url, productUrl, StringComparison.Ordinal))
            {
                link.Url = productUrl;
            }
        }

        private void ApplyDeveloper(Game game, string? developer)
        {
            if (string.IsNullOrWhiteSpace(developer))
            {
                return;
            }

            var company = PlayniteApi.Database.Companies.FirstOrDefault(item => item.Name == developer);
            if (company == null)
            {
                company = new Company(developer);
                PlayniteApi.Database.Companies.Add(company);
            }

            if (game.DeveloperIds != null && game.DeveloperIds.Count == 1 && game.DeveloperIds[0] == company.Id)
            {
                return;
            }

            game.DeveloperIds = new List<Guid> { company.Id };
        }

        private static void ApplyReleaseDate(Game game, string? releaseDate)
        {
            if (string.IsNullOrWhiteSpace(releaseDate))
            {
                return;
            }

            if (!DateTime.TryParseExact(releaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return;
            }

            var value = new ReleaseDate(parsed.Year, parsed.Month, parsed.Day);
            if (!Equals(game.ReleaseDate, value))
            {
                game.ReleaseDate = value;
            }
        }

        private void ApplyCover(Game game, string catalogPath, string? relativePath)
        {
            ApplyImage(game, catalogPath, relativePath, game.CoverImage, value => game.CoverImage = value, "Cover");
        }

        private void ApplyBackground(Game game, string catalogPath, string? relativePath)
        {
            ApplyImage(game, catalogPath, relativePath, game.BackgroundImage, value => game.BackgroundImage = value, "Background");
        }

        private void ApplyImage(Game game, string catalogPath, string? relativePath, string? currentImage, Action<string> setImage, string label)
        {
            if (relativePath == null || relativePath.Trim().Length == 0)
            {
                return;
            }

            string fullPath;
            try
            {
                fullPath = CatalogPaths.ResolveCover(catalogPath, relativePath);
            }
            catch (InvalidDataException exception)
            {
                Logger.Error(exception, label + " path is invalid for " + game.GameId);
                return;
            }

            if (!File.Exists(fullPath))
            {
                Logger.Warn(label + " file is missing for " + game.GameId + ": " + fullPath);
                return;
            }

            if (game.Id == Guid.Empty)
            {
                Logger.Error("Cannot store a " + label.ToLowerInvariant() + " image before the game has an id: " + game.GameId);
                return;
            }

            if (!string.IsNullOrEmpty(currentImage))
            {
                PlayniteApi.Database.RemoveFile(currentImage);
            }

            setImage(PlayniteApi.Database.AddFile(fullPath, game.Id));
        }

        private string? ResolveFirstCompanyName(List<Guid>? companyIds)
        {
            if (companyIds == null || companyIds.Count == 0)
            {
                return null;
            }

            foreach (var id in companyIds)
            {
                var company = PlayniteApi.Database.Companies.Get(id);
                if (company != null && !string.IsNullOrWhiteSpace(company.Name))
                {
                    return company.Name;
                }
            }

            return null;
        }

        private string? ResolveCompletionStatusName(Guid completionStatusId)
        {
            if (completionStatusId == Guid.Empty)
            {
                return null;
            }

            var status = PlayniteApi.Database.CompletionStatuses.Get(completionStatusId);
            return status != null && !string.IsNullOrWhiteSpace(status.Name) ? status.Name : null;
        }

        private IReadOnlyList<string> ResolveCategoryNames(List<Guid>? categoryIds)
        {
            if (categoryIds == null || categoryIds.Count == 0)
            {
                return Array.Empty<string>();
            }

            var names = new List<string>();
            foreach (var id in categoryIds)
            {
                var category = PlayniteApi.Database.Categories.Get(id);
                if (category != null && !string.IsNullOrWhiteSpace(category.Name))
                {
                    names.Add(category.Name);
                }
            }

            return names;
        }

        private IReadOnlyList<string> ResolveTagNames(List<Guid>? tagIds)
        {
            if (tagIds == null || tagIds.Count == 0)
            {
                return Array.Empty<string>();
            }

            var names = new List<string>();
            foreach (var id in tagIds)
            {
                var tag = PlayniteApi.Database.Tags.Get(id);
                if (tag != null && !string.IsNullOrWhiteSpace(tag.Name))
                {
                    names.Add(tag.Name);
                }
            }

            return names;
        }

        private static string? FormatReleaseDate(ReleaseDate? releaseDate)
        {
            if (!releaseDate.HasValue)
            {
                return null;
            }

            var value = releaseDate.Value;
            if (value.Month.HasValue && value.Day.HasValue)
            {
                return value.Year.ToString("0000", CultureInfo.InvariantCulture)
                    + "-" + value.Month.Value.ToString("00", CultureInfo.InvariantCulture)
                    + "-" + value.Day.Value.ToString("00", CultureInfo.InvariantCulture);
            }

            if (value.Month.HasValue)
            {
                return value.Year.ToString("0000", CultureInfo.InvariantCulture)
                    + "-" + value.Month.Value.ToString("00", CultureInfo.InvariantCulture);
            }

            return value.Year.ToString("0000", CultureInfo.InvariantCulture);
        }

        private static string? FormatAddedDate(DateTime? added)
        {
            if (!added.HasValue)
            {
                return null;
            }

            var value = added.Value;
            return value.TimeOfDay == TimeSpan.Zero
                ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private bool IsExcluded(string gameId)
        {
            var exclusionId = ImportExclusionItem.GetId(gameId, Id);
            return PlayniteApi.Database.ImportExclusions.Get(exclusionId) != null;
        }

        private GameSource GetOrCreateSource(string name)
        {
            var source = PlayniteApi.Database.Sources.FirstOrDefault(item => item.Name == name);
            if (source != null)
            {
                return source;
            }

            source = new GameSource(name);
            PlayniteApi.Database.Sources.Add(source);
            return source;
        }

        private Category GetOrCreateCategory(string name)
        {
            var category = PlayniteApi.Database.Categories.FirstOrDefault(item => item.Name == name);
            if (category != null)
            {
                return category;
            }

            category = new Category(name);
            PlayniteApi.Database.Categories.Add(category);
            return category;
        }

        private Tag GetOrCreateTag(string name)
        {
            var tag = PlayniteApi.Database.Tags.FirstOrDefault(item => item.Name == name);
            if (tag != null)
            {
                return tag;
            }

            tag = new Tag(name);
            PlayniteApi.Database.Tags.Add(tag);
            return tag;
        }
    }
}
