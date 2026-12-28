using System.IO.Compression;
using R5Flowstate.Contracts;

namespace R5Flowstate.Content;

/// <summary>
/// Installs a Thunderstore (or local) zip into mods/. Extraction is the hostile path:
/// every entry goes through SafePath.TryJoin; the whole archive is refused on zip-slip,
/// forbidden extension, entry cap, size cap, or compression-ratio ceiling.
/// </summary>
public sealed record StagedMod(string Id, string Folder, string Version)
{
    public string Sha256 { get; init; } = string.Empty;
}

public sealed class EngineModPackageException : InvalidOperationException
{
    public const string Code = "engine_mod_requires_launcher";
    public EngineModPackageException() : base("this mod has a plugin; install it from the launcher") { }
}

public sealed class ModInstaller
{
    public const int MaxZipEntries = 65536;
    public const int MaxCompressionRatio = 100;
    const long MinFreeBytes = 256L * 1024 * 1024;
    public const int MaxFolderDepth = 8;

    // Content types a mod can legitimately ship. Anything else refuses the whole archive:
    // a blocklist always misses the next executable format.
    static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".nut", ".gnut", ".rson", ".txt", ".vdf", ".cfg", ".json", ".md", ".csv", ".res", ".menu",
        ".png", ".jpg", ".jpeg", ".webp", ".dds", ".bik",
        ".rpak", ".starpak", ".mbnk", ".mstr", ".mprj", ".raw_hdr",
        ".bsp", ".bsp_lump", ".ent", ".kv", ".vpk", ".nm", ".ain",
        ".ttf", ".otf",
    };

    /// <summary>Whether a mod archive may carry <paramref name="relative"/>. engine/ is only the launcher engine flow.</summary>
    public static bool IsShippableEntry(string relative)
    {
        if (HasEngineSegment(relative))
            return false;
        return AllowedExtensions.Contains(Path.GetExtension(relative));
    }

    static readonly HashSet<string> PluginSourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".c", ".cc", ".cpp", ".h", ".hpp", ".inc", ".inl", ".asm", ".def", ".txt", ".md", ".json",
    };

    // engine/<id>/<file>, at the mod root or one wrapper folder above it.
    static string[]? PluginParts(string relative)
    {
        var parts = relative.Split('/');
        for (var i = 0; i <= 1 && i + 2 < parts.Length; i++)
        {
            if (parts[i] == "engine" && EngineMods.IsEngineId(parts[i + 1]))
                return parts[(i + 2)..];
        }

        return null;
    }

    static bool IsPluginDll(string relative) =>
        PluginParts(relative) is [var file] && EngineMods.IsDllName(file);

    static bool IsPluginEntry(string relative) => PluginParts(relative) switch
    {
        ["engine.json"] => true,
        [var file] => EngineMods.IsDllName(file) || file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase),
        ["src", .. var rest] => PluginSourceExtensions.Contains(Path.GetExtension(rest[^1])),
        _ => false,
    };

    static void VerifyPlugins(string staging)
    {
        if (!SafePath.TryJoin(staging, "engine", out var dir) || !Directory.Exists(dir))
            return;
        foreach (var plugin in Directory.EnumerateDirectories(dir))
        {
            var id = Path.GetFileName(plugin);
            if (!EngineMods.TryVerifyPackage(plugin, id, out _, out var error))
                throw new InvalidOperationException("Plugin " + id + ": " + error);
        }
    }

    public static bool HasEngineSegment(string relative)
    {
        foreach (var part in relative.Split('/', '\\'))
        {
            if (string.Equals(part, "engine", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    readonly ThunderstoreClient _thunderstore;
    readonly bool _allowPlugins;

    /// <summary><paramref name="allowPlugins"/> lets a mod bring its plugin DLLs. They stay off until approved.</summary>
    public ModInstaller(ThunderstoreClient thunderstore, bool allowPlugins = false)
    {
        _allowPlugins = allowPlugins;
        _thunderstore = thunderstore ?? throw new ArgumentNullException(nameof(thunderstore));
    }

    /// <summary>Catalog packages must declare <c>mod.vdf</c> id <c>Owner.Name</c>.</summary>
    public static string ExpectedCatalogId(ModPackage package) =>
        (package.Owner ?? string.Empty) + "." + (package.Name ?? string.Empty);

    public Task<InstalledMod> InstallAsync(
        string installPath,
        ModPackage package,
        string? versionNumber = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default,
        string? expectedSha256 = null,
        long expectedSize = -1)
    {
        ArgumentNullException.ThrowIfNull(package);
        var version = PickVersion(package, versionNumber);
        if (string.IsNullOrWhiteSpace(version.DownloadUrl))
            throw new InvalidOperationException("Package version has no download URL.");
        if (string.IsNullOrWhiteSpace(package.Owner) || string.IsNullOrWhiteSpace(package.Name))
            throw new InvalidOperationException("Package has no owner or name.");

        var expectedId = ExpectedCatalogId(package);
        if (!ModId.IsValid(expectedId))
        {
            throw new InvalidOperationException(
                "Package " + package.Owner + "-" + package.Name + " cannot be installed: its mod id '" +
                expectedId + "' must be 4-32 letters, digits, '.' or '_'.");
        }

        var folder = package.Owner + "-" + package.Name;
        var binding = new CatalogBinding(expectedId, package.Name, version.VersionNumber);
        return InstallFromUrlCoreAsync(installPath, version.DownloadUrl, folder, binding, progress, cancel,
            expectedSha256, expectedSize);
    }

    public Task<InstalledMod> InstallFromUrlAsync(
        string installPath,
        string url,
        string? folderName = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default) =>
        InstallFromUrlCoreAsync(installPath, url, folderName, binding: null, progress, cancel);

    async Task<InstalledMod> InstallFromUrlCoreAsync(
        string installPath,
        string url,
        string? folderName,
        CatalogBinding? binding,
        IProgress<ContentInstallProgress>? progress,
        CancellationToken cancel,
        string? expectedSha256 = null,
        long expectedSize = -1)
    {
        var modsDir = ModsStore.ModsDirectory(installPath);
        Directory.CreateDirectory(modsDir);
        var stamp = NewStamp();
        if (!SafePath.TryJoin(modsDir, ModsStore.StagingPrefix + stamp + ".zip", out var zipPath))
            throw new InvalidOperationException("Refusing staging zip path.");

        try
        {
            progress?.Report(new ContentInstallProgress
            {
                Phase = "download",
                Message = "Downloading mod package",
            });
            await _thunderstore.DownloadAsync(url, zipPath, progress, cancel, expectedSha256, expectedSize)
                .ConfigureAwait(false);
            return await InstallFromZipCoreAsync(installPath, zipPath, folderName, binding, progress, cancel)
                .ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(zipPath);
        }
    }

    public Task<InstalledMod> InstallFromZipAsync(
        string installPath,
        string zipPath,
        string? folderName = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default) =>
        InstallFromZipCoreAsync(installPath, zipPath, folderName, binding: null, progress, cancel);

    async Task<InstalledMod> InstallFromZipCoreAsync(
        string installPath,
        string zipPath,
        string? folderName,
        CatalogBinding? binding,
        IProgress<ContentInstallProgress>? progress,
        CancellationToken cancel)
    {
        var staged = await StageFromZipCoreAsync(installPath, zipPath, folderName, binding, progress, cancel)
            .ConfigureAwait(false);
        try
        {
            return CommitStaged(installPath, staged, progress, cancel);
        }
        catch
        {
            DiscardStaged(installPath, staged);
            throw;
        }
    }

    /// <summary>Extracts and validates a local zip into <c>.r5f/staged</c> without touching mods/.</summary>
    public Task<StagedMod> StageFromZipAsync(
        string installPath,
        string zipPath,
        string? folderName = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default) =>
        StageFromZipCoreAsync(installPath, zipPath, folderName, binding: null, progress, cancel);

    Task<StagedMod> StageFromZipCoreAsync(
        string installPath,
        string zipPath,
        string? folderName,
        CatalogBinding? binding,
        IProgress<ContentInstallProgress>? progress,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(zipPath))
            throw new ArgumentException("Zip path is required.", nameof(zipPath));
        if (zipPath.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            zipPath = ChannelSource.LocalPath(zipPath);
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Mod zip not found.", zipPath);

        var stagedRoot = EnsureStagedDirectory(installPath);
        var stamp = NewStamp();
        if (!SafePath.TryJoin(stagedRoot, StagedTempPrefix + stamp, out var temp))
            throw new InvalidOperationException("Refusing staged path.");
        var sha256 = ComputeFileSha256(zipPath);
        try
        {
            var prepared = Prepare(installPath, zipPath, folderName, binding, temp, progress, cancel);
            cancel.ThrowIfCancellationRequested();
            if (!SafePath.TryJoin(stagedRoot, prepared.DestName, out var final))
                throw new InvalidOperationException("Refusing staged path.");
            if (Directory.Exists(final))
                ModsStore.DeleteDirectoryNoReparse(final);
            Directory.Move(temp, final);
            return Task.FromResult(new StagedMod(prepared.Id, prepared.DestName, prepared.Version) { Sha256 = sha256 });
        }
        finally
        {
            TryDeleteTree(temp);
        }
    }

    /// <summary>Moves a staged folder into mods/, swapping any existing copy of the same folder.</summary>
    public static InstalledMod CommitStaged(
        string installPath,
        StagedMod staged,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(staged);
        cancel.ThrowIfCancellationRequested();
        var modsDir = ModsStore.ModsDirectory(installPath);
        Directory.CreateDirectory(modsDir);
        if (!SafePath.TryJoin(installPath, StagedRelative + "/" + staged.Folder, out var stagedDir) ||
            !Directory.Exists(stagedDir) || ModsStore.IsReparsePoint(stagedDir))
            throw new InvalidOperationException("Staged mod folder is missing.");
        if (!SafePath.TryJoin(modsDir, staged.Folder, out var dest))
            throw new InvalidOperationException("Refusing destination path.");

        progress?.Report(new ContentInstallProgress
        {
            Phase = "commit",
            Message = "Installing " + staged.Id,
        });
        var stamp = NewStamp();
        string? backup = null;
        if (Directory.Exists(dest))
        {
            if (!SafePath.TryJoin(modsDir, ModsStore.BackupPrefix + stamp, out var backupPath))
                throw new InvalidOperationException("Refusing backup path.");
            try
            {
                Directory.Move(dest, backupPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    "Could not replace '" + staged.Folder + "': a file in it is in use. Close the game and try again.", e);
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
                try { Directory.Move(backup, dest); } catch { /* sweep reports it */ }
            }

            throw;
        }

        try
        {
            ModsStore.AddOrEnable(installPath, staged.Id);
            var installed = ModsStore.Discover(installPath)
                .FirstOrDefault(m => string.Equals(m.Id, staged.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Mod installed but was not discovered: " + staged.Id);
            if (backup is not null)
                TryDeleteTree(backup);
            return installed;
        }
        catch
        {
            if (Directory.Exists(dest) && !ModsStore.IsReparsePoint(dest))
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

    // mod.vdf's GameBuilds block declares the seasons a mod targets; declaring none means S21,
    // the same rule the reviewed list uses. A mod built for the other season breaks the game.
    static void RequireBuildSupport(string? installPath, string vdfText)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            return;
        var build = GameBuilds.Detect(installPath);
        var want = build == GameBuild.S30 ? "s30" : "s21";
        var declared = ModReview.GameBuildsOf(vdfText);
        if (declared.Any(b => string.Equals(b, want, StringComparison.OrdinalIgnoreCase)))
            return;

        static string Label(string b) =>
            string.Equals(b, "s30", StringComparison.OrdinalIgnoreCase) ? "Season 30" : "Season 21";
        var mine = build == GameBuild.S30 ? "R5F 2.1 (Season 30)" : "Season 21";
        var theirs = string.Join(" and ", declared.Select(Label));
        throw new InvalidOperationException(
            "This mod is for " + theirs + " only; the install folder is " + mine +
            ". Install it into a " + theirs + " folder.");
    }

    public const string StagedRelative = ".r5f/staged";
    public const string StagedTempPrefix = ".tmp_";

    /// <summary>
    /// Downloads a catalog package and leaves it fully checked in <c>.r5f/staged/Owner-Name</c>.
    /// mods/ is never touched; the game moves the folder in once nothing holds the old copy.
    /// </summary>
    public async Task<StagedMod> StageAsync(
        string installPath,
        ModPackage package,
        string? versionNumber = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default,
        string? expectedSha256 = null,
        long expectedSize = -1)
    {
        ArgumentNullException.ThrowIfNull(package);
        var version = PickVersion(package, versionNumber);
        if (string.IsNullOrWhiteSpace(version.DownloadUrl))
            throw new InvalidOperationException("Package version has no download URL.");
        if (string.IsNullOrWhiteSpace(package.Owner) || string.IsNullOrWhiteSpace(package.Name))
            throw new InvalidOperationException("Package has no owner or name.");

        var expectedId = ExpectedCatalogId(package);
        if (!ModId.IsValid(expectedId))
        {
            throw new InvalidOperationException(
                "Package " + package.Owner + "-" + package.Name + " cannot be installed: its mod id '" +
                expectedId + "' must be 4-32 letters, digits, '.' or '_'.");
        }

        var folder = package.Owner + "-" + package.Name;
        var binding = new CatalogBinding(expectedId, package.Name, version.VersionNumber);
        var stagedRoot = EnsureStagedDirectory(installPath);
        var stamp = NewStamp();
        if (!SafePath.TryJoin(stagedRoot, StagedTempPrefix + stamp + ".zip", out var zipPath) ||
            !SafePath.TryJoin(stagedRoot, StagedTempPrefix + stamp, out var temp) ||
            !SafePath.TryJoin(stagedRoot, folder, out var final))
        {
            throw new InvalidOperationException("Refusing staged path.");
        }

        try
        {
            progress?.Report(new ContentInstallProgress
            {
                Phase = "download",
                Message = "Downloading mod package",
            });
            await _thunderstore.DownloadAsync(version.DownloadUrl, zipPath, progress, cancel, expectedSha256, expectedSize)
                .ConfigureAwait(false);
            var zipSha256 = ComputeFileSha256(zipPath);
            var prepared = Prepare(installPath, zipPath, folder, binding, temp, progress, cancel);
            if (!string.Equals(prepared.DestName, folder, StringComparison.Ordinal))
                throw new InvalidOperationException("Staged folder name drifted from the package name.");

            cancel.ThrowIfCancellationRequested();
            if (Directory.Exists(final))
                ModsStore.DeleteDirectoryNoReparse(final);
            Directory.Move(temp, final);
            return new StagedMod(prepared.Id, folder, version.VersionNumber) { Sha256 = zipSha256 };
        }
        finally
        {
            TryDeleteFile(zipPath);
            TryDeleteTree(temp);
        }
    }

    /// <summary>Drops interrupted downloads and extracts; finished staged folders stay for the game.</summary>
    public static void SweepStagedTemp(string installPath)
    {
        if (!SafePath.TryJoin(installPath, StagedRelative, out var stagedRoot) || !Directory.Exists(stagedRoot))
            return;
        if (ModsStore.IsReparsePoint(stagedRoot))
            return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(stagedRoot))
        {
            var name = Path.GetFileName(entry);
            if (!name.StartsWith(StagedTempPrefix, StringComparison.Ordinal))
                continue;
            if (File.Exists(entry))
                TryDeleteFile(entry);
            else
                TryDeleteTree(entry);
        }
    }

    static string EnsureStagedDirectory(string installPath)
    {
        if (!SafePath.TryJoin(installPath, ".r5f", out var r5f) ||
            !SafePath.TryJoin(installPath, StagedRelative, out var stagedRoot))
        {
            throw new InvalidOperationException("Refusing staged directory path.");
        }

        foreach (var dir in new[] { r5f, stagedRoot })
        {
            if (Directory.Exists(dir) && ModsStore.IsReparsePoint(dir))
                throw new InvalidOperationException("Refusing a reparse point in the staged path.");
            Directory.CreateDirectory(dir);
        }

        return stagedRoot;
    }

    /// <summary>Drops a staged folder that was not installed.</summary>
    public static void DiscardStaged(string installPath, StagedMod staged)
    {
        if (staged is null || string.IsNullOrEmpty(staged.Folder))
            return;
        if (SafePath.TryJoin(installPath, StagedRelative + "/" + staged.Folder, out var dir))
            TryDeleteTree(dir);
    }

    sealed record Prepared(string Id, string DestName, string Dest, string Version);

    Prepared Prepare(
        string installPath,
        string zipPath,
        string? folderName,
        CatalogBinding? binding,
        string staging,
        IProgress<ContentInstallProgress>? progress,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(zipPath))
            throw new ArgumentException("Zip path is required.", nameof(zipPath));
        if (zipPath.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            zipPath = ChannelSource.LocalPath(zipPath);
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Mod zip not found.", zipPath);

        var modsDir = ModsStore.ModsDirectory(installPath);
        Directory.CreateDirectory(modsDir);

        cancel.ThrowIfCancellationRequested();
        progress?.Report(new ContentInstallProgress
        {
            Phase = "extract",
            Message = "Extracting mod package",
        });

        var nestedName = ExtractValidated(zipPath, staging, progress, cancel, _allowPlugins);
        PromoteIfNested(staging);
        VerifyPlugins(staging);
        cancel.ThrowIfCancellationRequested();
        progress?.Report(new ContentInstallProgress
        {
            Phase = "check",
            Message = "Checking mod package",
        });
        if (!SafePath.TryJoin(staging, ModsStore.ModSettingsFileName, out var vdfPath) ||
            !File.Exists(vdfPath))
        {
            throw new InvalidOperationException(
                "Archive has no " + ModsStore.ModSettingsFileName + " after extract.");
        }

        var vdfText = ModsStore.ReadModSettingsText(vdfPath) ?? throw new InvalidOperationException(
            "Archive " + ModsStore.ModSettingsFileName + " is larger than the game accepts.");
        var doc = ModVdf.Parse(vdfText);
        var id = doc.Get("id");
        if (string.IsNullOrEmpty(id) || !ModId.IsValid(id))
        {
            var shown = id is { Length: > 40 } ? id[..40] + "..." : id ?? "";
            throw new InvalidOperationException(
                "Archive " + ModsStore.ModSettingsFileName +
                " is missing a valid id (got '" + shown + "').");
        }

        RequireBuildSupport(installPath, vdfText);

        if (binding is not null)
            VerifyCatalogBinding(staging, id, binding);

        VerifyOwnedFiles(installPath, staging, id, doc);

        var destName = ChooseFolderName(folderName, nestedName, Path.GetFileName(zipPath));
        if (!SafePath.IsSafeRelative(destName, out var reason))
            throw new InvalidOperationException("Refusing dest folder name (" + reason + "): " + destName);
        if (!SafePath.TryJoin(modsDir, destName, out var dest))
            throw new InvalidOperationException("Refusing dest path outside mods/: " + destName);

        var destParent = Path.GetDirectoryName(dest);
        if (!string.Equals(destParent, Path.GetFullPath(modsDir), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Mod folder must be a direct child of mods/.");

        var version = doc.Get("version") ?? string.Empty;
        if (SafePath.TryJoin(staging, ModsStore.ManifestFileName, out var manifestPath) && File.Exists(manifestPath))
        {
            var manifest = ModsStore.ReadManifest(manifestPath);
            if (!string.IsNullOrWhiteSpace(manifest?.VersionNumber))
                version = manifest.VersionNumber!;
        }

        // The engine keys mods by id with '.' folded to '_'; two folders sharing that key
        // disable each other, and replacing another author's folder would be a takeover.
        var normalizedId = ModId.Normalize(id);
        foreach (var existing in ModsStore.Discover(installPath))
        {
            if (!string.Equals(ModId.Normalize(existing.Id), normalizedId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(existing.FolderName, destName, StringComparison.OrdinalIgnoreCase))
                continue;
            throw new InvalidOperationException(
                "Mod id '" + id + "' is already used by the installed mod in '" + existing.FolderName +
                "'. Uninstall it first.");
        }

        // Replacing a folder is an update of the same mod, never a swap to another id.
        if (Directory.Exists(dest) &&
            SafePath.TryJoin(dest, ModsStore.ModSettingsFileName, out var oldVdf) && File.Exists(oldVdf))
        {
            var oldText = ModsStore.ReadModSettingsText(oldVdf);
            var oldId = oldText is null ? null : ModVdf.Parse(oldText).Get("id");
            if (!string.Equals(oldId, id, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Folder '" + destName + "' holds mod '" + oldId + "', not '" + id + "'. Uninstall it first.");
            }
        }

        return new Prepared(id, destName, dest, version);
    }

    /// <summary>
    /// The install-time checks against a bare staging dir, for the review service. No install root:
    /// the "base already ships this map" check runs on the player's machine at install instead.
    /// <paramref name="stage"/> names the check about to run so a failure can be attributed.
    /// </summary>
    internal static (string Id, ModVdfDocument Doc, string VdfText) CheckForReview(
        string zipPath, string staging, string owner, string name, string version, Action<string> stage)
    {
        stage("archive");
        ExtractValidated(zipPath, staging, progress: null, CancellationToken.None, allowPlugins: true);
        PromoteIfNested(staging);
        VerifyPlugins(staging);

        stage("mod_vdf");
        if (!SafePath.TryJoin(staging, ModsStore.ModSettingsFileName, out var vdfPath) || !File.Exists(vdfPath))
            throw new InvalidOperationException("Archive has no " + ModsStore.ModSettingsFileName + ".");
        var vdfText = ModsStore.ReadModSettingsText(vdfPath) ?? throw new InvalidOperationException(
            ModsStore.ModSettingsFileName + " is larger than the game accepts.");
        var doc = ModVdf.Parse(vdfText);
        var id = doc.Get("id");
        if (string.IsNullOrEmpty(id) || !ModId.IsValid(id))
            throw new InvalidOperationException(ModsStore.ModSettingsFileName + " has no valid id.");

        stage("id_binding");
        var expectedId = owner + "." + name;
        if (!ModId.IsValid(expectedId))
            throw new InvalidOperationException("Package name gives mod id '" + expectedId + "', which the game refuses.");
        VerifyCatalogBinding(staging, id, new CatalogBinding(expectedId, name, version));

        stage("ownership");
        VerifyOwnedFiles(null, staging, id, doc);
        return (id, doc, vdfText);
    }

    // Same rule the engine applies at load; refusing here reports it at install time.
    static void VerifyOwnedFiles(string? installPath, string staging, string id, ModVdfDocument doc)
    {
        var nameSpace = ModOwnership.Namespace(id);
        if (!ModOwnership.IsUsableNamespace(nameSpace))
            throw new InvalidOperationException("Mod id '" + id + "' reads as '" + ModOwnership.Separator + "' in file names; pick another id.");

        var maps = ModOwnership.ReadMaps(doc, nameSpace, out var mapError)
                   ?? throw new InvalidOperationException("Archive " + ModsStore.ModSettingsFileName + ": " + mapError + ".");
        foreach (var map in maps)
        {
            if (installPath is not null && BaseShipsMap(installPath, map))
                throw new InvalidOperationException("Package declares map '" + map + "', which the game already ships.");
        }

        var tables = ModOwnership.ReadDatatableOverrides(doc, out var tableError)
                     ?? throw new InvalidOperationException("Archive " + ModsStore.ModSettingsFileName + ": " + tableError + ".");
        var appends = ModOwnership.ReadDatatableAppends(doc, out var appendError)
                      ?? throw new InvalidOperationException("Archive " + ModsStore.ModSettingsFileName + ": " + appendError + ".");
        if (ModOwnership.ReadLocalizationOverrides(doc, out var locError) is null)
            throw new InvalidOperationException("Archive " + ModsStore.ModSettingsFileName + ": " + locError + ".");

        foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(staging, file).Replace('\\', '/');
            if (rel.Count(c => c == '/') > MaxFolderDepth)
                throw new InvalidOperationException("Package nests folders deeper than " + MaxFolderDepth + ": " + rel);
            if (!ModOwnership.OwnsPath(nameSpace, maps, tables, rel, installPath, appends))
            {
                throw new InvalidOperationException(
                    "Package ships '" + rel + "', outside its namespace '" + nameSpace +
                    "' and its declared maps.");
            }
        }
    }

    static bool BaseShipsMap(string installPath, string map)
    {
        if (File.Exists(Path.Combine(installPath, "maps", map + ".bsp")) ||
            File.Exists(Path.Combine(installPath, "paks", "Win64", map + ".rpak")))
            return true;

        var vpkDir = Path.Combine(installPath, "vpk");
        return Directory.Exists(vpkDir) &&
               Directory.EnumerateFiles(vpkDir, "*" + map + ".bsp.pak000_dir.vpk").Any();
    }

    sealed record CatalogBinding(string ExpectedId, string PackageName, string VersionNumber);

    static void VerifyCatalogBinding(string staging, string id, CatalogBinding binding)
    {
        if (!string.Equals(id, binding.ExpectedId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Package mod.vdf id '" + id + "' does not match its Thunderstore name; expected '" +
                binding.ExpectedId + "'.");
        }

        if (!SafePath.TryJoin(staging, ModsStore.ManifestFileName, out var manPath) || !File.Exists(manPath))
            throw new InvalidOperationException("Package has no " + ModsStore.ManifestFileName + ".");

        var man = ModsStore.ReadManifest(manPath)
                  ?? throw new InvalidOperationException("Package " + ModsStore.ManifestFileName + " is malformed.");
        if (!string.Equals(man.Name, binding.PackageName, StringComparison.Ordinal) ||
            !string.Equals(man.VersionNumber, binding.VersionNumber, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Downloaded package is " + man.Name + " " + man.VersionNumber + ", expected " +
                binding.PackageName + " " + binding.VersionNumber + ".");
        }
    }

    // MZ (PE) and ELF; a renamed binary is refused whatever its extension.
    static bool LooksExecutable(byte[] head, int length) =>
        (length >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z') ||
        (length >= 4 && head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F');

    static ModPackageVersion PickVersion(ModPackage package, string? versionNumber)
    {
        var versions = package.Versions ?? Array.Empty<ModPackageVersion>();
        if (versions.Count == 0)
            throw new InvalidOperationException("Package has no versions.");
        if (string.IsNullOrWhiteSpace(versionNumber))
            return versions[0];
        foreach (var v in versions)
        {
            if (string.Equals(v.VersionNumber, versionNumber, StringComparison.OrdinalIgnoreCase))
                return v;
        }

        throw new InvalidOperationException("Package has no version " + versionNumber + ".");
    }

    /// <summary>Entry count from the (Zip64) end-of-central-directory record; -1 when absent.</summary>
    internal static long DeclaredZipEntryCount(string zipPath)
    {
        using var fs = File.OpenRead(zipPath);
        var tailLength = (int)Math.Min(fs.Length, 22 + 0xFFFF + 20);
        var tail = new byte[tailLength];
        fs.Seek(-tailLength, SeekOrigin.End);
        fs.ReadExactly(tail);

        for (var i = tailLength - 22; i >= 0; i--)
        {
            if (tail[i] != 0x50 || tail[i + 1] != 0x4B || tail[i + 2] != 0x05 || tail[i + 3] != 0x06)
                continue;

            long total = BitConverter.ToUInt16(tail, i + 10);
            if (total != 0xFFFF || i < 20)
                return total;

            // Zip64: the locator sits right before the EOCD and points at the Zip64 record.
            var loc = i - 20;
            if (tail[loc] != 0x50 || tail[loc + 1] != 0x4B || tail[loc + 2] != 0x06 || tail[loc + 3] != 0x07)
                return total;

            var zip64Offset = BitConverter.ToInt64(tail, loc + 8);
            if (zip64Offset < 0 || zip64Offset + 56 > fs.Length)
                return long.MaxValue;

            var rec = new byte[56];
            fs.Seek(zip64Offset, SeekOrigin.Begin);
            fs.ReadExactly(rec);
            if (rec[0] != 0x50 || rec[1] != 0x4B || rec[2] != 0x06 || rec[3] != 0x06)
                return long.MaxValue;

            var total64 = BitConverter.ToUInt64(rec, 32);
            return total64 > long.MaxValue ? long.MaxValue : (long)total64;
        }

        return -1;
    }

    internal static string ExtractValidated(
        string zipPath,
        string staging,
        IProgress<ContentInstallProgress>? progress,
        CancellationToken cancel,
        bool allowPlugins = false)
    {
        Directory.CreateDirectory(staging);

        // ZipFile.OpenRead materialises every entry the central directory declares, so the
        // count is checked from the end-of-central-directory record before opening.
        var declaredEntries = DeclaredZipEntryCount(zipPath);
        if (declaredEntries > MaxZipEntries)
            throw new InvalidOperationException(
                "Archive declares " + declaredEntries + " entries; cap is " + MaxZipEntries + ".");

        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException(
                "Archive has " + zip.Entries.Count + " entries; cap is " + MaxZipEntries + ".");

        long totalUncompressed = 0;
        string? nested = null;
        var nestedAmbiguous = false;

        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (IsDirectory(entry))
                continue;
            if (IsSymlink(entry))
                throw new InvalidOperationException("Archive contains a symlink entry; refusing.");

            var relative = NormalizeEntryName(entry.FullName);
            if (!SafePath.TryJoin(staging, relative, out _))
            {
                throw new InvalidOperationException(
                    "Archive entry escapes staging (zip-slip): " + entry.FullName);
            }

            var isPlugin = HasEngineSegment(relative);
            if (isPlugin && !allowPlugins)
                throw new EngineModPackageException();
            if (isPlugin ? !IsPluginEntry(relative) : !IsShippableEntry(relative))
            {
                throw new InvalidOperationException(
                    "Archive contains a file type mods may not ship (" + Path.GetExtension(relative) + "): " + relative);
            }

            var uncompressed = entry.Length;
            if (uncompressed < 0)
                throw new InvalidOperationException("Archive entry has a negative size: " + relative);
            var compressed = entry.CompressedLength;
            if (compressed > 0 && uncompressed > compressed * (long)MaxCompressionRatio)
            {
                throw new InvalidOperationException(
                    "Archive entry compression ratio exceeds cap: " + relative);
            }

            if (compressed <= 0 && uncompressed > 1024 * 1024)
            {
                throw new InvalidOperationException(
                    "Archive entry has no compressed size but a large payload: " + relative);
            }

            if (uncompressed > long.MaxValue - totalUncompressed)
                throw new InvalidOperationException("Archive sizes are not valid.");
            totalUncompressed += uncompressed;

            var top = TopSegment(relative);
            if (top.Length > 0)
            {
                if (nested is null)
                    nested = top;
                else if (!string.Equals(nested, top, StringComparison.OrdinalIgnoreCase))
                    nestedAmbiguous = true;
            }
        }

        var free = new DriveInfo(Path.GetFullPath(staging)).AvailableFreeSpace;
        if (totalUncompressed > free - MinFreeBytes)
        {
            throw new InvalidOperationException(
                "Not enough disk space: this mod needs " + (totalUncompressed / 1048576) + " MB and " + (free / 1048576) + " MB is free.");
        }

        long written = 0;
        var fileIndex = 0;
        var lastReport = DateTime.UtcNow;
        var fileCount = zip.Entries.Count(e => !IsDirectory(e));
        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (IsDirectory(entry))
                continue;

            var relative = NormalizeEntryName(entry.FullName);
            if (!SafePath.TryJoin(staging, relative, out var dest))
                throw new InvalidOperationException("Archive entry escapes staging: " + entry.FullName);

            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var input = entry.Open();
            using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            var head = new byte[4];
            var headLen = 0;
            long copied = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                // A decompressor may hand back one byte at a time; judge the full magic.
                if (headLen < head.Length)
                {
                    var take = Math.Min(head.Length - headLen, read);
                    Array.Copy(buffer, 0, head, headLen, take);
                    headLen += take;
                    if (LooksExecutable(head, headLen) && !IsPluginDll(relative))
                        throw new InvalidOperationException("Archive contains an executable image: " + relative);
                }

                copied += read;
                written += read;
                if (copied > entry.Length)
                    throw new InvalidOperationException("Archive entry exceeded declared size: " + relative);
                if (written > totalUncompressed)
                    throw new InvalidOperationException("Archive uncompressed size exceeds 2 GiB cap.");
                output.Write(buffer, 0, read);

                var now = DateTime.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 250)
                {
                    lastReport = now;
                    progress?.Report(ExtractProgress(written, totalUncompressed, fileIndex, fileCount, relative));
                }
            }

            if (ModsStore.IsReparsePoint(dest))
            {
                TryDeleteFile(dest);
                throw new InvalidOperationException("Extracted a reparse point; refusing: " + relative);
            }

            fileIndex++;
            // Each report is one UI-thread post that re-lays out the status line; the entry
            // names come from the package.
            if (fileIndex == fileCount || fileIndex % 50 == 1)
            {
                lastReport = DateTime.UtcNow;
                progress?.Report(ExtractProgress(written, totalUncompressed, fileIndex, fileCount, relative));
            }
        }

        return nestedAmbiguous ? string.Empty : nested ?? string.Empty;
    }

    static ContentInstallProgress ExtractProgress(long written, long total, int fileIndex, int fileCount, string relative) =>
        new()
        {
            Phase = "extract",
            Unit = ProgressUnit.Bytes,
            Current = written,
            Total = total,
            JobCurrent = fileIndex,
            JobTotal = fileCount,
            Message = relative.Length > 120 ? relative[..120] + "..." : relative,
        };

    internal static void PromoteIfNested(string staging)
    {
        string[] dirs;
        string[] files;
        try
        {
            dirs = Directory.GetDirectories(staging);
            files = Directory.GetFiles(staging);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Could not inspect staging directory.", e);
        }

        if (files.Length != 0 || dirs.Length != 1)
            return;

        var inner = dirs[0];
        if (ModsStore.IsReparsePoint(inner))
            throw new InvalidOperationException("Refusing to promote a reparse-point folder.");

        string[] innerDirs;
        string[] innerFiles;
        try
        {
            innerDirs = Directory.GetDirectories(inner);
            innerFiles = Directory.GetFiles(inner);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Could not inspect nested archive folder.", e);
        }

        foreach (var child in innerFiles.Concat(innerDirs))
        {
            var name = Path.GetFileName(child);
            if (!SafePath.TryJoin(staging, name, out var dest))
                throw new InvalidOperationException("Refusing nested path outside staging: " + name);
            Directory.Move(child, dest);
        }

        Directory.Delete(inner, recursive: false);
    }

    static string ChooseFolderName(string? requested, string nested, string zipFileName)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return requested.Trim();

        var fromNested = StripVersionSuffix(nested);
        if (!string.IsNullOrWhiteSpace(fromNested) && SafePath.IsSafeRelative(fromNested, out _))
            return fromNested;

        var fromZip = zipFileName;
        if (fromZip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            fromZip = fromZip[..^4];
        fromZip = StripVersionSuffix(fromZip);
        if (!string.IsNullOrWhiteSpace(fromZip) &&
            !fromZip.StartsWith(ModsStore.StagingPrefix, StringComparison.OrdinalIgnoreCase) &&
            SafePath.IsSafeRelative(fromZip, out _))
        {
            return fromZip;
        }

        throw new InvalidOperationException(
            "Could not derive a mods/ folder name; pass Owner-Name explicitly.");
    }

    static string StripVersionSuffix(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        var last = name.LastIndexOf('-');
        if (last <= 0 || last >= name.Length - 1)
            return name;
        var suffix = name[(last + 1)..];
        if (suffix.Length > 0 && char.IsDigit(suffix[0]))
            return name[..last];
        return name;
    }

    static string NormalizeEntryName(string fullName)
    {
        var rel = fullName.Replace('\\', '/').Trim();
        while (rel.StartsWith("./", StringComparison.Ordinal))
            rel = rel[2..];
        return rel;
    }

    static string TopSegment(string relative)
    {
        var slash = relative.IndexOf('/');
        return slash < 0 ? string.Empty : relative[..slash];
    }

    static bool IsDirectory(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name) ||
        entry.FullName.EndsWith('/') ||
        entry.FullName.EndsWith('\\');

    static bool IsSymlink(ZipArchiveEntry entry)
    {
        const int unixSIfLnk = 0xA000;
        var mode = (int)((entry.ExternalAttributes >> 16) & 0xFFFF);
        if ((mode & 0xF000) == unixSIfLnk)
            return true;
        return false;
    }

    static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    static string NewStamp() =>
        DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "_" + Guid.NewGuid().ToString("N")[..8];

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best-effort */ }
    }

    static void TryDeleteTree(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                ModsStore.DeleteDirectoryNoReparse(dir);
        }
        catch
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}
