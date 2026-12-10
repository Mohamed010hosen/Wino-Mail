using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Wino.Services;

namespace Wino.Mail.WinUI.Services;

/// <summary>
/// Personal build: on first launch, picks up the accounts of the installed Microsoft Store Wino Mail so nothing has
/// to be added again. The database itself is copied by the existing legacy relocation (SQLite backup, copy-only);
/// this adds the encrypted password files it does not copy. They are DPAPI CurrentUser envelopes, so they decrypt
/// for the same Windows user in this package too.
/// </summary>
internal static class StoreDataImport
{
    private const string StorePackageName = "58272BurakKSE.WinoMailPreview";
    private static readonly string[] CredentialFolders = ["secure", "credentials"];

    /// <summary>
    /// The Store package's LocalState when this build has no database yet and the Store app has one; otherwise null.
    /// </summary>
    public static string? PrepareFirstLaunchImport(string localStatePath)
    {
        try
        {
            var current = Path.Combine(localStatePath, DatabaseService.CurrentDatabaseName);
            if (File.Exists(current) || File.Exists(current + ".migrating") ||
                File.Exists(Path.Combine(localStatePath, DatabaseService.LegacyDatabaseName)))
                return null;

            var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(packages))
                return null;

            var source = Directory.EnumerateDirectories(packages, StorePackageName + "_*")
                .Select(folder => Path.Combine(folder, "LocalState"))
                .FirstOrDefault(folder => File.Exists(Path.Combine(folder, DatabaseService.CurrentDatabaseName)) ||
                                          File.Exists(Path.Combine(folder, DatabaseService.LegacyDatabaseName)));
            if (source is null)
                return null;

            foreach (var folder in CredentialFolders)
                CopyMissingFiles(Path.Combine(source, folder), Path.Combine(localStatePath, folder));

            return source;
        }
        catch (Exception exception)
        {
            // The import is a convenience; a failure leaves a normal empty first launch.
            Debug.WriteLine($"Store data import skipped: {exception}");
            return null;
        }
    }

    private static void CopyMissingFiles(string sourceRoot, string destinationRoot)
    {
        if (!Directory.Exists(sourceRoot))
            return;

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(destinationRoot, Path.GetRelativePath(sourceRoot, file));
            if (File.Exists(destination))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
        }
    }
}
