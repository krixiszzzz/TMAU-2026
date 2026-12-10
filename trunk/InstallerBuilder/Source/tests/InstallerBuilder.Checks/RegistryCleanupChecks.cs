using System.IO;
using InstallerBuilder.SetupStub.Services;
using Microsoft.Win32;

namespace InstallerBuilder.Checks;

internal static class RegistryCleanupChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var owned = @"Software\InstallerBuilderRegistryCleanupCheck_" + Guid.NewGuid().ToString("N");
        using (var existing = hive.OpenSubKey(owned, false))
            if (existing is not null) throw new InvalidOperationException("Test registry namespace already exists.");
        using (hive.CreateSubKey(owned, true)) { }
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var work = Path.GetFullPath(Path.Combine(folder, "registry-cleanup"));
        if (!work.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test directory.");
        try
        {
            var writer = new RegistryWriter(null);
            var branch = owned + @"\Fresh\Vendor\Product\Settings";
            writer.Set("HKCU", branch, "Version", "SZ", "1.0", false);
            using (var key = hive.OpenSubKey(branch))
                check((string?)key?.GetValue("Version") == "1.0", "Registry cleanup writes its nested test value");
            var errors = new List<string>(); writer.RestoreAll(errors);
            using (var parent = hive.OpenSubKey(owned + @"\Fresh"))
                check(parent is null && errors.Count == 0, "Registry rollback removes every newly created intermediate key");
            using (var root = hive.OpenSubKey(owned))
                check(root is not null, "Registry rollback preserves its preexisting empty parent");
            check(writer.CreatedKeys.Count == 4 && writer.CreatedKeys.Contains("HKCU\\" + branch, StringComparer.OrdinalIgnoreCase),
                "Registry journal records all four newly created levels");
            errors.Clear(); writer.RestoreAll(errors);
            check(errors.Count == 0, "Registry rollback is idempotent after its keys have been removed");

            var preexisting = owned + @"\Existing\Parent";
            using (hive.CreateSubKey(preexisting, true)) { }
            writer = new(null); writer.Set("HKCU", preexisting + @"\Leaf", "", "SZ", "default", false);
            writer.RestoreAll(errors);
            using (var parent = hive.OpenSubKey(preexisting))
                check(parent is not null && parent.SubKeyCount == 0 && parent.ValueCount == 0,
                    "Registry cleanup preserves empty keys that existed before installation");
            check(writer.CreatedKeys.SequenceEqual(new[] { "HKCU\\" + preexisting + @"\Leaf" }),
                "Registry ownership never expands to preexisting ancestors");

            foreach (var foreign in new[] { "value", "child", "both" })
            {
                writer = new(null); branch = owned + "\\Foreign-" + foreign + @"\Product\Settings";
                writer.Set("HKCU", branch, "Owned", "DWORD", "7", false);
                if (foreign != "child")
                    using (var key = hive.OpenSubKey(branch, true)) key!.SetValue("Unrelated", "keep", RegistryValueKind.String);
                if (foreign != "value")
                    using (var child = hive.CreateSubKey(branch + @"\UserChild", true)) child.SetValue("Keep", 1, RegistryValueKind.DWord);
                writer.RestoreAll(errors);
                using (var key = hive.OpenSubKey(branch))
                using (var child = hive.OpenSubKey(branch + @"\UserChild"))
                    check(key is not null && key.GetValue("Owned") is null &&
                          (foreign == "child" || (string?)key.GetValue("Unrelated") == "keep") &&
                          (foreign == "value" || (int?)child?.GetValue("Keep") == 1),
                        "Registry cleanup preserves unrelated data added after install: " + foreign);
                using (var parent = hive.OpenSubKey(owned + "\\Foreign-" + foreign))
                    check(parent is not null, "Registry cleanup preserves ancestors of remaining unrelated data: " + foreign);
            }
            writer = new(null); branch = owned + @"\ParentData\Vendor\Leaf";
            writer.Set("HKCU", branch, "Owned", "SZ", "value", false);
            using (var parent = hive.OpenSubKey(owned + @"\ParentData\Vendor", true)) parent!.SetValue("Unrelated", "keep");
            writer.RestoreAll(errors);
            using (var leaf = hive.OpenSubKey(branch))
            using (var parent = hive.OpenSubKey(owned + @"\ParentData\Vendor"))
                check(leaf is null && (string?)parent?.GetValue("Unrelated") == "keep",
                    "Registry cleanup removes an empty owned leaf but preserves new data in its parent");

            var original = owned + @"\Original";
            using (var key = hive.CreateSubKey(original, true)) key.SetValue("Value", new byte[] { 1, 2, 255 }, RegistryValueKind.Binary);
            writer = new(null); writer.Set("HKCU", original, "Value", "SZ", "replacement", false);
            writer.RestoreAll(errors);
            using (var key = hive.OpenSubKey(original))
                check(key?.GetValueKind("Value") == RegistryValueKind.Binary && key.GetValue("Value") is byte[] data && data.SequenceEqual(new byte[] { 1, 2, 255 }),
                    "Registry cleanup restores the previous value and its original type");
            check(writer.CreatedKeys.Count == 0, "Writing a preexisting key does not claim ownership of it");

            writer = new(null);
            var invalid = false;
            try { writer.SetValue("HKCU", owned + @"\Invalid\Child", "x", "MULTI_SZ", new object(), false); }
            catch (InvalidCastException) { invalid = true; }
            using (var key = hive.OpenSubKey(owned + @"\Invalid"))
                check(invalid && key is null && writer.CreatedKeys.Count == 0, "Registry value conversion is checked before creating any keys");

            writer = new(null); var writeFailed = false;
            try { writer.SetValue("HKCU", owned + @"\WriteFailure\Parent\Leaf", new string('x', 16384), "SZ", "value", false); }
            catch (ArgumentException) { writeFailed = true; }
            check(writeFailed && writer.CreatedKeys.Count == 3, "Registry journal retains created levels when writing a value subsequently fails");
            writer.RestoreAll(errors);
            using (var key = hive.OpenSubKey(owned + @"\WriteFailure"))
                check(key is null && errors.Count == 0, "Registry rollback cleans intermediate keys after a failed value write");

            writer = new(null); branch = owned + @"\Shared\Settings";
            writer.Set("HKCU", branch, "First", "SZ", "a", false);
            writer.Set("HKEY_CURRENT_USER", branch.ToUpperInvariant(), "Second", "SZ", "b", false);
            check(writer.CreatedKeys.Count == 2, "Repeated writes through hive aliases do not duplicate created key entries");
            writer.RestoreAll(errors);
            using (var key = hive.OpenSubKey(owned + @"\Shared"))
                check(key is null && errors.Count == 0, "Registry rollback handles mixed hive aliases and path casing");

            await CheckUninstallAsync(hive, owned, work, check);
            check(errors.Count == 0, "Registry cleanup scenarios complete without restoration errors");
        }
        finally
        {
            // The namespace was generated here and confirmed absent before creation.
            // Recursive deletion is confined to this unique disposable test key.
            hive.DeleteSubKeyTree(owned, false);
            if (work.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(work)) Directory.Delete(work, true);
        }
        using (var removed = hive.OpenSubKey(owned))
            check(removed is null, "Registry cleanup test removes its complete disposable HKCU namespace");
    }

    private static async Task CheckUninstallAsync(RegistryKey hive, string owned, string work, Action<bool, string> check)
    {
        var target = Path.Combine(work, "installed"); Directory.CreateDirectory(target);
        var firstWriter = new RegistryWriter(null);
        var firstKey = owned + @"\Installed\Vendor\First";
        firstWriter.Set("HKEY_CURRENT_USER", firstKey, "Version", "SZ", "1.0", false);
        var first = Record(target, firstWriter);
        var secondWriter = new RegistryWriter(null);
        secondWriter.Set("HKCU", firstKey, "Version", "SZ", "2.0", false);
        secondWriter.Set("HKCU", owned + @"\Installed\Vendor\Second\Settings", "", "SZ", "new", false);
        var merged = InstallRecordMerger.Merge(first, Record(target, secondWriter));
        InstallRecordFile.Save(target, merged);
        var loaded = InstallRecordFile.Load(target);
        check(loaded.SchemaVersion == 1 && loaded.CreatedKeys.Count == 5,
            "Install journal v1 preserves intermediate key ownership across repeated installs");
        var result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
        using (var key = hive.OpenSubKey(owned + @"\Installed"))
            check(result.CleanupComplete && result.Warnings.Count == 0 && key is null,
                "Real uninstall removes the nested registry tree from merged installation history");
        check(!File.Exists(InstallRecordFile.PathFor(target)), "Successful nested registry cleanup removes the installation journal");

        // Legacy journals know only the leaf. Never infer that unknown parents are owned.
        var legacyLeaf = owned + @"\Legacy\UnknownParent\Leaf";
        using (var key = hive.CreateSubKey(legacyLeaf, true)) key.SetValue("Owned", "value");
        var legacy = new InstallRecord
        {
            ProductCode = "legacy", Name = "Legacy cleanup test", InstallDirectory = target,
            Registry = [new() { Hive = "HKCU", Key = legacyLeaf, Name = "Owned", Existed = false }],
            CreatedKeys = ["HKCU\\" + legacyLeaf]
        };
        InstallRecordFile.Save(target, legacy);
        result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
        using (var parent = hive.OpenSubKey(owned + @"\Legacy\UnknownParent"))
            check(result.CleanupComplete && parent is not null && parent.SubKeyCount == 0,
                "Legacy leaf only journals do not authorize deleting unknown ancestors");

        // Old journals may mix long and short hive names; depth must win over string length.
        var mixedParent = owned + @"\Mixed"; var mixedLeaf = mixedParent + @"\A";
        using (hive.CreateSubKey(mixedLeaf, true)) { }
        var mixed = new RegistryWriter(null);
        mixed.CreatedKeys.Add("HKEY_CURRENT_USER\\" + mixedParent);
        mixed.CreatedKeys.Add("HKCU\\" + mixedLeaf);
        var errors = new List<string>(); mixed.RestoreAll(errors);
        using (var key = hive.OpenSubKey(mixedParent))
            check(key is null && errors.Count == 0, "Registry cleanup orders mixed alias journal entries by depth rather than text length");
    }

    private static InstallRecord Record(string target, RegistryWriter writer) => new()
    {
        ProductCode = "nested-registry", Name = "Registry cleanup test", InstallDirectory = target,
        Registry = writer.Backups.ToList(), CreatedKeys = writer.CreatedKeys.ToList()
    };
}
