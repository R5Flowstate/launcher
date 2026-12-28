using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using R5Flowstate.Contracts;

namespace R5Flowstate.Content;

public sealed class CommunityInstallException : InvalidOperationException
{
    public CommunityInstallException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

public sealed record CommunityInstallRecord(string Pin, string Sha256, string Tree);

public sealed record StagedCommunityMod(
    string Id,
    string Folder,
    string Version,
    string Sha256,
    ModCapabilities Capabilities);

public sealed record CommunityInstallResult(
    InstalledMod Mod,
    CommunityInstallRecord Record,
    ModCapabilities Capabilities);

/// <summary>Community lane: unreviewed Thunderstore mods installed with consent, recorded in <c>.r5f/community.json</c>.</summary>
public static class CommunityInstalls
{
    public const string Relative = ".r5f/community.json";
    public const int MaxEntries = 512;
    public const string CommunityDisabledMessage =
        "Community mods are turned off. Turn on \"Allow community mods (unverified)\" in the Mods tab first.";

    static readonly Regex s_hex = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public static IReadOnlyList<CommunityInstallRecord> Read(string installRoot, Action<string>? log = null)
    {
        var list = new List<CommunityInstallRecord>();
        try
        {
            if (!SafePath.TryJoin(installRoot, Relative, out var path) || !File.Exists(path))
                return list;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return list;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ver) || ver != 1 ||
                !root.TryGetProperty("installs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            if (arr.GetArrayLength() > MaxEntries)
                return list;
            foreach (var el in arr.EnumerateArray())
            {
                if (list.Count >= MaxEntries)
                    break;
                if (el.ValueKind != JsonValueKind.Object)
                    continue;
                if (!el.TryGetProperty("pin", out var pinEl) || pinEl.ValueKind != JsonValueKind.String ||
                    !el.TryGetProperty("sha256", out var shaEl) || shaEl.ValueKind != JsonValueKind.String ||
                    !el.TryGetProperty("tree", out var treeEl) || treeEl.ValueKind != JsonValueKind.String)
                    continue;
                var pin = pinEl.GetString() ?? string.Empty;
                var sha = shaEl.GetString() ?? string.Empty;
                var tree = treeEl.GetString() ?? string.Empty;
                if (!CuratedCatalog.IsDependencyPin(pin) || !s_hex.IsMatch(sha) || !s_hex.IsMatch(tree))
                    continue;
                list.Add(new CommunityInstallRecord(pin, sha, tree));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log?.Invoke("community.json unreadable: " + ex.Message);
            return new List<CommunityInstallRecord>();
        }

        return list;
    }

    static void Write(string installRoot, List<CommunityInstallRecord> records)
    {
        if (!SafePath.TryJoin(installRoot, ".r5f", out var dir) || !SafePath.TryJoin(installRoot, Relative, out var path))
            throw new InvalidOperationException("Refusing community.json path.");
        Directory.CreateDirectory(dir);
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("community.json directory is a reparse point");
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("community.json is a reparse point");

        var sb = new StringBuilder();
        sb.Append("{\"v\":1,\"installs\":[");
        for (var i = 0; i < records.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            var r = records[i];
            sb.Append("{\"pin\":\"").Append(r.Pin).Append("\",\"sha256\":\"").Append(r.Sha256)
                .Append("\",\"tree\":\"").Append(r.Tree).Append("\"}");
        }

        sb.Append("]}");
        var tmp = path + ".tmp";
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }

    public static CommunityInstallRecord Record(string installRoot, string pin, string sha256, string dir)
    {
        if (!CuratedCatalog.IsDependencyPin(pin))
            throw new InvalidOperationException("Refusing community record for pin " + pin);
        if (sha256 is null || !s_hex.IsMatch(sha256))
            throw new InvalidOperationException("Refusing community record with a malformed sha256");
        var tree = VerifiedInstalls.TreeOfDirectory(dir)
                   ?? throw new InvalidOperationException("Could not hash the installed mod folder.");
        var records = Read(installRoot).ToList();
        records.RemoveAll(r => string.Equals(r.Pin, pin, StringComparison.Ordinal));
        if (records.Count >= MaxEntries)
            throw new CommunityInstallException("full", "The community install list is full (" + MaxEntries + " entries).");
        var record = new CommunityInstallRecord(pin, sha256, tree);
        records.Add(record);
        Write(installRoot, records);
        return record;
    }

    public static bool HasRecord(IReadOnlyList<CommunityInstallRecord> records, string folder, string? version)
    {
        if (string.IsNullOrEmpty(folder))
            return false;
        var pin = string.IsNullOrEmpty(version) ? string.Empty : folder + "-" + version;
        foreach (var r in records)
        {
            if (pin.Length > 0 && string.Equals(r.Pin, pin, StringComparison.Ordinal))
                return true;
            if (pin.Length == 0 && r.Pin.StartsWith(folder + "-", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static int RemoveInstallRecords(string installRoot, string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return 0;
        var records = Read(installRoot).ToList();
        var removed = records.RemoveAll(r =>
            ModInstallPlanner.TrySplitPin(r.Pin, out var full, out _) &&
            string.Equals(full, folderName, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
            Write(installRoot, records);
        return removed;
    }

    public static async Task<StagedCommunityMod> StageAsync(
        ModInstaller installer,
        string installRoot,
        ModPackage package,
        string? versionNumber,
        bool allowCommunityMods,
        CuratedList? curated,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentNullException.ThrowIfNull(package);
        if (!allowCommunityMods)
            throw new CommunityInstallException("community_disabled", CommunityDisabledMessage);

        var version = PickVersion(package, versionNumber);
        var fullName = string.IsNullOrEmpty(package.FullName)
            ? (package.Owner ?? string.Empty) + "-" + (package.Name ?? string.Empty)
            : package.FullName;
        if (!CuratedCatalog.IsFullName(fullName) || !CuratedCatalog.IsVersion(version.VersionNumber))
            throw new CommunityInstallException("invalid", "Package name or version is malformed.");
        if (curated is not null && curated.IsRevoked(fullName, version.VersionNumber))
            throw new CommunityInstallException("revoked", "This version was removed by review and cannot be installed.");

        var staged = await installer.StageAsync(installRoot, package, version.VersionNumber, progress, cancel)
            .ConfigureAwait(false);
        if (!SafePath.TryJoin(installRoot, ModInstaller.StagedRelative + "/" + staged.Folder, out var stagedDir) ||
            !Directory.Exists(stagedDir))
            throw new CommunityInstallException("invalid", "Staged mod folder is missing.");

        try
        {
            var capabilities = ModCapabilities.Analyze(stagedDir);
            return new StagedCommunityMod(staged.Id, staged.Folder, version.VersionNumber, staged.Sha256,
                capabilities);
        }
        catch (CommunityInstallException)
        {
            TryDeleteDir(stagedDir);
            throw;
        }
        catch (InvalidOperationException ex)
        {
            TryDeleteDir(stagedDir);
            throw new CommunityInstallException("invalid", ex.Message, ex);
        }
    }

    public static void DiscardStaged(string installRoot, StagedCommunityMod staged)
    {
        if (staged is null || string.IsNullOrEmpty(staged.Folder))
            return;
        if (SafePath.TryJoin(installRoot, ModInstaller.StagedRelative + "/" + staged.Folder, out var dir))
            TryDeleteDir(dir);
    }

    public static CommunityInstallResult Promote(string installRoot, StagedCommunityMod staged, CuratedList? curated = null)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (curated is not null && curated.IsRevoked(staged.Folder, staged.Version))
            throw new CommunityInstallException("revoked", "This version was removed by review and cannot be installed.");

        var modsDir = ModsStore.ModsDirectory(installRoot);
        Directory.CreateDirectory(modsDir);
        if (!SafePath.TryJoin(installRoot, ModInstaller.StagedRelative + "/" + staged.Folder, out var stagedDir) ||
            !Directory.Exists(stagedDir))
            throw new CommunityInstallException("invalid", "Staged mod folder is missing.");
        if (!SafePath.TryJoin(modsDir, staged.Folder, out var dest))
            throw new CommunityInstallException("invalid", "Refusing destination path.");

        var priorInstallsFile = ReadOptionalFile(installRoot, Relative);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "_" + Guid.NewGuid().ToString("N")[..8];
        string? backup = null;
        if (Directory.Exists(dest))
        {
            if (!SafePath.TryJoin(modsDir, ModsStore.BackupPrefix + stamp, out var backupPath))
                throw new CommunityInstallException("invalid", "Refusing backup path.");
            try
            {
                Directory.Move(dest, backupPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    "Could not replace '" + staged.Folder + "': a file in it is in use. Close the game and try again.", ex);
            }

            backup = backupPath;
        }

        try
        {
            Directory.Move(stagedDir, dest);
        }
        catch
        {
            if (backup is not null && !Directory.Exists(dest))
            {
                try { Directory.Move(backup, dest); } catch { /* reported by caller */ }
            }

            throw;
        }

        try
        {
            ModsStore.AddOrEnable(installRoot, staged.Id);
            RemoveInstallRecords(installRoot, staged.Folder);
            var record = Record(installRoot, staged.Folder + "-" + staged.Version, staged.Sha256, dest);
            var installed = ModsStore.Discover(installRoot)
                .FirstOrDefault(m => string.Equals(m.Id, staged.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Mod installed but was not discovered: " + staged.Id);
            if (backup is not null)
                TryDeleteDir(backup);
            return new CommunityInstallResult(installed, record, staged.Capabilities);
        }
        catch
        {
            RestoreOptionalFile(installRoot, Relative, priorInstallsFile);
            if (Directory.Exists(dest) && !IsReparse(dest))
            {
                try { ModsStore.DeleteDirectoryNoReparse(dest); } catch { /* best effort */ }
            }

            if (backup is not null && !Directory.Exists(dest))
            {
                try { Directory.Move(backup, dest); } catch { /* best effort */ }
            }

            throw;
        }
    }

    // Null means the file does not exist. An unreadable one throws, so a rollback never deletes it.
    static byte[]? ReadOptionalFile(string installRoot, string relative)
    {
        if (!SafePath.TryJoin(installRoot, relative, out var path))
            throw new InvalidOperationException("Refusing path " + relative);
        if (!File.Exists(path))
            return null;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(relative + " is a reparse point");
        return File.ReadAllBytes(path);
    }

    static void RestoreOptionalFile(string installRoot, string relative, byte[]? bytes)
    {
        try
        {
            if (!SafePath.TryJoin(installRoot, relative, out var path))
                return;
            if (bytes is null)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort during rollback.
        }
    }

    public static async Task<CommunityInstallResult> InstallAsync(
        ModInstaller installer,
        string installRoot,
        ModPackage package,
        string? versionNumber,
        bool allowCommunityMods,
        CuratedList? curated,
        Func<ModCapabilities, bool>? confirm = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default)
    {
        var staged = await StageAsync(installer, installRoot, package, versionNumber, allowCommunityMods, curated,
            progress, cancel).ConfigureAwait(false);
        if (confirm is not null && !confirm(staged.Capabilities))
        {
            DiscardStaged(installRoot, staged);
            throw new CommunityInstallException("cancelled", "Install cancelled.");
        }

        return Promote(installRoot, staged, curated);
    }

    static ModPackageVersion PickVersion(ModPackage package, string? versionNumber)
    {
        var versions = package.Versions ?? Array.Empty<ModPackageVersion>();
        if (versions.Count == 0)
            throw new CommunityInstallException("invalid", "Package has no versions.");
        if (string.IsNullOrWhiteSpace(versionNumber))
            return versions[0];
        foreach (var v in versions)
        {
            if (string.Equals(v.VersionNumber, versionNumber, StringComparison.OrdinalIgnoreCase))
                return v;
        }

        throw new CommunityInstallException("invalid", "Package has no version " + versionNumber + ".");
    }

    static bool IsReparse(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !IsReparse(dir))
                ModsStore.DeleteDirectoryNoReparse(dir);
        }
        catch
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best effort.
            }
        }
    }
}
