using System;
using System.Collections.Generic;
using System.ComponentModel;
using Playnite.SDK;

namespace LocalGameCatalog.PlaynitePlugin
{
    public sealed class LocalCatalogSettings : INotifyPropertyChanged
    {
        private string catalogPath = "";
        private string personalDataExportPath = "";
        private List<string> migratedGameIds = new List<string>();

        public string CatalogPath
        {
            get => catalogPath;
            set
            {
                var next = value ?? "";
                if (catalogPath == next)
                {
                    return;
                }

                catalogPath = next;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CatalogPath)));
            }
        }

        public string PersonalDataExportPath
        {
            get => personalDataExportPath;
            set
            {
                var next = value ?? "";
                if (personalDataExportPath == next)
                {
                    return;
                }

                personalDataExportPath = next;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PersonalDataExportPath)));
            }
        }

        /// <summary>
        /// 初回移行メニューで処理済みのカタログ ID 一覧。誤って再実行してもユーザーの編集（Added を含む）を上書きしないために保持する。
        /// </summary>
        public List<string> MigratedGameIds
        {
            get => migratedGameIds;
            set => migratedGameIds = value ?? new List<string>();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class LocalCatalogSettingsViewModel : ISettings
    {
        private readonly LocalCatalogPlugin plugin;
        private LocalCatalogSettings? editingClone;

        public LocalCatalogSettingsViewModel(LocalCatalogPlugin plugin)
        {
            this.plugin = plugin;
            Settings = plugin.LoadPluginSettings<LocalCatalogSettings>() ?? new LocalCatalogSettings();
        }

        public LocalCatalogSettings Settings { get; private set; }

        public void BeginEdit()
        {
            editingClone = new LocalCatalogSettings
            {
                CatalogPath = Settings.CatalogPath,
                PersonalDataExportPath = Settings.PersonalDataExportPath,
                MigratedGameIds = new List<string>(Settings.MigratedGameIds)
            };
        }

        public void CancelEdit()
        {
            if (editingClone != null)
            {
                Settings.CatalogPath = editingClone.CatalogPath;
                Settings.PersonalDataExportPath = editingClone.PersonalDataExportPath;
                Settings.MigratedGameIds = new List<string>(editingClone.MigratedGameIds);
            }
        }

        public void EndEdit()
        {
            plugin.SavePluginSettings(Settings);
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            return true;
        }
    }
}
