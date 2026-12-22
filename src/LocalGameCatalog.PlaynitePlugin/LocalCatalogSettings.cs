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
                PersonalDataExportPath = Settings.PersonalDataExportPath
            };
        }

        public void CancelEdit()
        {
            if (editingClone != null)
            {
                Settings.CatalogPath = editingClone.CatalogPath;
                Settings.PersonalDataExportPath = editingClone.PersonalDataExportPath;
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
