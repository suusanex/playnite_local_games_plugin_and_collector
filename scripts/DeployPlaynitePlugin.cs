#:property TargetFramework=net10.0
#:property PublishAot=false

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

return DeployApp.Run(args);

internal static class DeployApp
{
    private static readonly string[] RequiredFiles =
    [
        "extension.yaml",
        "icon.png",
        "LocalGameCatalog.PlaynitePlugin.dll",
        "LocalGameCatalog.Core.dll"
    ];

    public static int Run(string[] args)
    {
        if (!TryParseArgs(args, out var repoRoot, out var destination, out var usageError))
        {
            Console.Error.WriteLine("ERROR " + usageError);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            repoRoot = ResolveDefaultRepoRoot();
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                Console.Error.WriteLine("ERROR APPDATA environment variable is not set.");
                return 2;
            }

            destination = Path.Combine(appData, "Playnite", "Extensions", "LocalGameCatalog");
        }

        var fullRepoRoot = Path.GetFullPath(repoRoot);
        var fullDestination = Path.GetFullPath(destination);
        var projectPath = Path.Combine(fullRepoRoot, "src", "LocalGameCatalog.PlaynitePlugin", "LocalGameCatalog.PlaynitePlugin.csproj");
        if (!File.Exists(projectPath))
        {
            Console.Error.WriteLine("ERROR Plugin project was not found: " + projectPath);
            return 2;
        }

        // Playnite は Extensions 配下をすべて走査するため、退避先は同じドライブかつ Extensions の外に置く。
        var extensionsDir = Path.GetDirectoryName(fullDestination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var playniteDir = string.IsNullOrEmpty(extensionsDir) ? null : Path.GetDirectoryName(extensionsDir);
        if (string.IsNullOrEmpty(extensionsDir) || string.IsNullOrEmpty(playniteDir))
        {
            Console.Error.WriteLine("ERROR Destination path must be inside an Extensions directory: " + fullDestination);
            return 2;
        }

        var extensionName = Path.GetFileName(fullDestination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var backupRoot = Path.Combine(playniteDir, "Extensions-old");
        var tempPublishDir = Path.Combine(Path.GetTempPath(), "LocalGameCatalog-publish-" + Guid.NewGuid().ToString("N"));

        CleanupOldBackups(backupRoot, extensionName);

        try
        {
            Directory.CreateDirectory(tempPublishDir);
            if (!RunDotnetPublish(projectPath, tempPublishDir))
            {
                return 1;
            }

            foreach (var fileName in RequiredFiles)
            {
                var publishedPath = Path.Combine(tempPublishDir, fileName);
                if (!File.Exists(publishedPath))
                {
                    Console.Error.WriteLine("ERROR Expected published file is missing: " + publishedPath);
                    return 1;
                }
            }

            var backupDir = ReplaceInstalledFiles(fullDestination, tempPublishDir, backupRoot, extensionName);
            Console.WriteLine("Deployed " + RequiredFiles.Length.ToString(CultureInfo.InvariantCulture) + " files to: " + fullDestination);
            if (backupDir is not null)
            {
                Console.WriteLine("Old files remain locked by a running process and were moved to: " + backupDir);
                Console.WriteLine("They will be removed on the next run after Playnite exits.");
            }

            Console.WriteLine("Restart Playnite to load the updated plugin.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("ERROR Deploy failed.");
            Console.Error.WriteLine(exception.ToString());
            return 1;
        }
        finally
        {
            TryDeleteDirectory(tempPublishDir, "temporary publish directory");
        }
    }

    private static bool RunDotnetPublish(string projectPath, string outputDir)
    {
        Console.WriteLine("Publishing Release build: " + projectPath);
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("publish");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add(outputDir);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            Console.Error.WriteLine("ERROR Failed to start dotnet publish.");
            return false;
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine("ERROR dotnet publish exited with code " + process.ExitCode.ToString(CultureInfo.InvariantCulture) + ".");
            return false;
        }

        return true;
    }

    private static string? ReplaceInstalledFiles(string destination, string publishDir, string backupRoot, string extensionName)
    {
        Directory.CreateDirectory(destination);

        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var backupDir = Path.Combine(backupRoot, extensionName + "-" + stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var movedFiles = new List<(string OriginalPath, string BackupPath)>();
        var copiedFiles = new List<string>();

        try
        {
            // 読み込み中の DLL は上書き・削除できないが、同一ボリュームへのリネーム（移動）なら差し替えられる。
            var existingFiles = Directory.GetFiles(destination);
            if (existingFiles.Length > 0)
            {
                Directory.CreateDirectory(backupDir);
                foreach (var existingFile in existingFiles)
                {
                    var fileName = Path.GetFileName(existingFile);
                    var backupPath = Path.Combine(backupDir, fileName);
                    File.Move(existingFile, backupPath);
                    movedFiles.Add((existingFile, backupPath));
                }
            }

            foreach (var fileName in RequiredFiles)
            {
                var sourcePath = Path.Combine(publishDir, fileName);
                var targetPath = Path.Combine(destination, fileName);
                File.Copy(sourcePath, targetPath, overwrite: false);
                copiedFiles.Add(targetPath);
            }
        }
        catch (Exception)
        {
            Rollback(copiedFiles, movedFiles);
            throw;
        }

        if (movedFiles.Count == 0)
        {
            return null;
        }

        return TryDeleteDirectory(backupDir, "previous extension files") ? null : backupDir;
    }

    private static void Rollback(List<string> copiedFiles, List<(string OriginalPath, string BackupPath)> movedFiles)
    {
        foreach (var copiedPath in copiedFiles)
        {
            try
            {
                if (File.Exists(copiedPath))
                {
                    File.Delete(copiedPath);
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine("ERROR Failed to roll back copied file: " + copiedPath);
                Console.Error.WriteLine(exception.ToString());
            }
        }

        for (var i = movedFiles.Count - 1; i >= 0; i--)
        {
            var entry = movedFiles[i];
            try
            {
                if (File.Exists(entry.BackupPath) && !File.Exists(entry.OriginalPath))
                {
                    File.Move(entry.BackupPath, entry.OriginalPath);
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine("ERROR Failed to restore previous file: " + entry.OriginalPath);
                Console.Error.WriteLine(exception.ToString());
            }
        }
    }

    private static void CleanupOldBackups(string backupRoot, string extensionName)
    {
        if (!Directory.Exists(backupRoot))
        {
            return;
        }

        foreach (var directory in Directory.GetDirectories(backupRoot, extensionName + "-*"))
        {
            TryDeleteDirectory(directory, "old backup directory");
        }
    }

    private static bool TryDeleteDirectory(string path, string label)
    {
        if (!Directory.Exists(path))
        {
            return true;
        }

        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("INFO Could not delete " + label + " yet: " + path);
            Console.WriteLine(exception.ToString());
            return false;
        }
    }

    private static string ResolveDefaultRepoRoot([CallerFilePath] string sourceFilePath = "")
    {
        var scriptDir = Path.GetDirectoryName(sourceFilePath);
        var repoDir = string.IsNullOrEmpty(scriptDir) ? null : Path.GetDirectoryName(scriptDir);
        return repoDir ?? Environment.CurrentDirectory;
    }

    private static bool TryParseArgs(string[] args, out string repoRoot, out string destination, out string error)
    {
        repoRoot = "";
        destination = "";
        error = "";
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--repo" && i + 1 < args.Length)
            {
                repoRoot = args[++i];
                continue;
            }

            if (arg == "--dest" && i + 1 < args.Length)
            {
                destination = args[++i];
                continue;
            }

            error = "Usage: dotnet run --file scripts/DeployPlaynitePlugin.cs -- [--repo <repo-root>] [--dest <extensions-dir>]";
            return false;
        }

        return true;
    }
}
