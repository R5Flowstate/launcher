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

public sealed record CommunityInstallRecord(string Pin, string Sha256, string Tree, bool Local = false);

public sealed record CommunityPluginRecord(
    string Id,
    string Version,
    string Sha256,
    IReadOnlyList<string> Caps,
    IReadOnlyList<string> Hosts);

public sealed record StagedCommunityPlugin(
    PluginManifest Manifest,
    string SourceDir,
    string WasmSha256,
    long WasmSize);

public sealed record StagedCommunityMod(
    string Id,
    string Folder,
    string Version,
    string Sha256,
    ModCapabilities Capabilities,
    IReadOnlyList<StagedCommunityPlugin> Plugins);

public sealed record CommunityInstallResult(
    InstalledMod Mod,
    CommunityInstallRecord Record,
    ModCapabilities Capabilities,
    IReadOnlyList<CommunityPluginRecord> Plugins);

public sealed record LocalInstallResult(
    InstalledMod Mod,
    CommunityInstallRecord? Record,
    ModCapabilities Capabilities,
    IReadOnlyList<CommunityPluginRecord> Plugins);

/// <summary><c>platform/plugins/community.json</c>: the launcher-side list the engine trusts for community plugins.</summary>
public static class CommunityPlugins
{
    public const string Relative = "platform/plugins/community.json";
    public const int MaxEntries = 64;
    public const int MaxFileBytes = 64 * 1024;

    static readonly Regex s_sha = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public static IReadOnlyList<CommunityPluginRecord> Read(string installRoot, Action<string>? log = null)
    {
        var list = new List<CommunityPluginRecord>();
        try
        {
            if (!SafePath.TryJoin(installRoot, Relative, out var path) || !File.Exists(path))
                return list;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return list;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ver) || ver != 1 ||
                !root.TryGetProperty("plugins", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            if (arr.GetArrayLength() > MaxEntries)
                return list;
            foreach (var el in arr.EnumerateArray())
            {
                if (list.Count >= MaxEntries)
                    break;
                if (el.ValueKind != JsonValueKind.Object)
                    continue;
                if (!el.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String ||
                    !el.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.String ||
                    !el.TryGetProperty("sha256", out var shaEl) || shaEl.ValueKind != JsonValueKind.String ||
                    !el.TryGetProperty("caps", out var capsEl) || capsEl.ValueKind != JsonValueKind.Array ||
                    !el.TryGetProperty("hosts", out var hostsEl) || hostsEl.ValueKind != JsonValueKind.Array)
                    continue;
                var id = idEl.GetString() ?? string.Empty;
                var version = verEl.GetString() ?? string.Empty;
                var sha = shaEl.GetString() ?? string.Empty;
                if (!PluginStatement.IsId(id) || !PluginStatement.IsVersion(version) || !s_sha.IsMatch(sha))
                    continue;
                if (!TryStrings(capsEl, PluginManifestReader.MaxCaps, out var caps))
                    continue;
                if (!caps.All(c => Array.IndexOf(PluginManifestReader.CapNames, c) >= 0))
                    continue;
                if (!TryStrings(hostsEl, PluginManifestReader.MaxHosts, out var hosts))
                    continue;
                if (!hosts.All(PluginManifestReader.IsHost))
                    continue;
                list.Add(new CommunityPluginRecord(id, version, sha, caps, hosts));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log?.Invoke("community.json unreadable: " + ex.Message);
            return new List<CommunityPluginRecord>();
        }

        return list;
    }

    static bool TryStrings(JsonElement el, int max, out List<string> values)
    {
        values = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (values.Count >= max || item.ValueKind != JsonValueKind.String)
                return false;
            values.Add(item.GetString() ?? string.Empty);
        }

        return true;
    }

    public static void Upsert(string installRoot, CommunityPluginRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!PluginStatement.IsId(record.Id) || !PluginStatement.IsVersion(record.Version) ||
            record.Sha256 is null || !s_sha.IsMatch(record.Sha256))
            throw new InvalidOperationException("Refusing a malformed community plugin entry.");
        var list = Read(installRoot).ToList();
        list.RemoveAll(p => p.Id == record.Id && p.Version == record.Version);
        if (list.Count >= MaxEntries)
            throw new CommunityInstallException("full", "The community plugin list is full (" + MaxEntries + " entries).");
        list.Add(record);
        Write(installRoot, list);
    }

    public static void Remove(string installRoot, string id, string version)
    {
        var list = Read(installRoot).ToList();
        var changed = list.RemoveAll(p => p.Id == id && p.Version == version) > 0;
        if (changed)
            Write(installRoot, list);
    }

    public static void RemoveId(string installRoot, string id)
    {
        var list = Read(installRoot).ToList();
        var changed = list.RemoveAll(p => p.Id == id) > 0;
        if (changed)
            Write(installRoot, list);
    }

    public static void RemoveOtherVersions(string installRoot, string id, string keepVersion)
    {
        var list = Read(installRoot).ToList();
        var changed = list.RemoveAll(p => p.Id == id && p.Version != keepVersion) > 0;
        if (changed)
            Write(installRoot, list);
    }

    static void Write(string installRoot, List<CommunityPluginRecord> entries)
    {
        if (!SafePath.TryJoin(installRoot, Relative, out var path))
            throw new InvalidOperationException("community.json path is outside the install");
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("community.json directory is missing");
        Directory.CreateDirectory(dir);
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("plugins directory is a reparse point");
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("community.json is a reparse point");

        var sorted = entries
            .Where(p => PluginStatement.IsId(p.Id) && PluginStatement.IsVersion(p.Version) && s_sha.IsMatch(p.Sha256))
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ThenBy(p => p.Version, StringComparer.Ordinal)
            .Take(MaxEntries)
            .ToList();

        var sb = new StringBuilder();
        sb.Append("{\"v\":1,\"plugins\":[");
        for (var i = 0; i < sorted.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            var p = sorted[i];
            sb.Append("{\"id\":\"").Append(p.Id).Append("\",\"version\":\"").Append(p.Version)
                .Append("\",\"sha256\":\"").Append(p.Sha256).Append("\",\"caps\":");
            AppendArray(sb, p.Caps);
            sb.Append(",\"hosts\":");
            AppendArray(sb, p.Hosts);
            sb.Append('}');
        }

        sb.Append("]}");
        WriteAtomic(path, Encoding.ASCII.GetBytes(sb.ToString()));
    }

    static void AppendArray(StringBuilder sb, IReadOnlyList<string> values)
    {
        sb.Append('[');
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append('"').Append(values[i]).Append('"');
        }

        sb.Append(']');
    }

    static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Community lane: unreviewed Thunderstore mods installed with consent, recorded in <c>.r5f/community.json</c>.</summary>
public static class CommunityInstalls
{
    public const string Relative = ".r5f/community.json";
    public const int MaxEntries = 512;
    public const string LocalPrefix = "local:";
    public const string CommunityDisabledMessage =
        "Community mods are turned off. Turn on \"Allow community mods (unverified)\" in the Mods tab first.";

    static readonly Regex s_hex = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    static readonly Regex s_wasmMagic = new(@"^\u0000asm", RegexOptions.CultureInvariant);

    static string LocalPin(string folder) => LocalPrefix + folder;

    // Local installs carry no Thunderstore pin and must never match one.
    static bool TryParseLocalPin(string? pin, out string folder)
    {
        folder = string.Empty;
        if (pin is null || !pin.StartsWith(LocalPrefix, StringComparison.Ordinal))
            return false;
        var f = pin[LocalPrefix.Length..];
        if (f.Length is < 1 or > 128 || f[0] == '.')
            return false;
        if (f.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            return false;
        if (!SafePath.IsSafeRelative(f, out _))
            return false;
        folder = f;
        return true;
    }

    static bool TryRecordFolder(CommunityInstallRecord record, out string folder, out string? version)
    {
        folder = string.Empty;
        version = null;
        if (record.Local)
            return TryParseLocalPin(record.Pin, out folder);
        if (!ModInstallPlanner.TrySplitPin(record.Pin, out var full, out var ver))
            return false;
        folder = full;
        version = ver;
        return true;
    }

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
                var local = false;
                if (el.TryGetProperty("local", out var localEl))
                {
                    if (localEl.ValueKind == JsonValueKind.True)
                        local = true;
                    else if (localEl.ValueKind != JsonValueKind.False)
                        continue;
                }

                if (local)
                {
                    if (!TryParseLocalPin(pin, out _) || !s_hex.IsMatch(sha) || !s_hex.IsMatch(tree))
                        continue;
                }
                else if (!CuratedCatalog.IsDependencyPin(pin) || !s_hex.IsMatch(sha) || !s_hex.IsMatch(tree))
                {
                    continue;
                }

                list.Add(new CommunityInstallRecord(pin, sha, tree, local));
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
                .Append("\",\"tree\":\"").Append(r.Tree).Append('"');
            if (r.Local)
                sb.Append(",\"local\":true");
            sb.Append('}');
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

    public static CommunityInstallRecord RecordLocal(string installRoot, string folder, string sha256, string dir)
    {
        if (!TryParseLocalPin(LocalPin(folder), out _))
            throw new InvalidOperationException("Refusing community record for folder " + folder);
        if (sha256 is null || !s_hex.IsMatch(sha256))
            throw new InvalidOperationException("Refusing community record with a malformed sha256");
        var tree = VerifiedInstalls.TreeOfDirectory(dir)
                   ?? throw new InvalidOperationException("Could not hash the installed mod folder.");
        var records = Read(installRoot).ToList();
        records.RemoveAll(r => TryRecordFolder(r, out var f, out _) &&
                               string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
        if (records.Count >= MaxEntries)
            throw new CommunityInstallException("full", "The community install list is full (" + MaxEntries + " entries).");
        var record = new CommunityInstallRecord(LocalPin(folder), sha256, tree, Local: true);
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
            if (r.Local)
            {
                if (TryParseLocalPin(r.Pin, out var local) &&
                    string.Equals(local, folder, StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }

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
            TryRecordFolder(r, out var full, out _) &&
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
            var plugins = ValidatePlugins(stagedDir);
            var capabilities = ModCapabilities.Analyze(stagedDir);
            return new StagedCommunityMod(staged.Id, staged.Folder, version.VersionNumber, staged.Sha256,
                capabilities, plugins);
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

    /// <summary>Whether a mod folder carries a shipped wasm plugin under <c>plugins/&lt;id&gt;/plugin.wasm</c>.</summary>
    public static bool HasPluginWasm(string modDir)
    {
        if (string.IsNullOrEmpty(modDir) || !SafePath.TryJoin(modDir, "plugins", out var pluginsDir) ||
            !Directory.Exists(pluginsDir) || IsReparse(pluginsDir))
            return false;
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(pluginsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var seen = 0;
        foreach (var dir in dirs)
        {
            if (++seen > 64)
                break;
            if (IsReparse(dir))
                continue;
            if (!PluginStatement.IsId(Path.GetFileName(dir)))
                continue;
            if (SafePath.TryJoin(dir, "plugin.wasm", out var wasm) && File.Exists(wasm) && !IsReparse(wasm))
                return true;
        }

        return false;
    }

    /// <summary>Validates the plugins and analyzes a locally staged mod before a community promote.</summary>
    public static StagedCommunityMod PrepareLocal(string installRoot, StagedMod staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (!SafePath.TryJoin(installRoot, ModInstaller.StagedRelative + "/" + staged.Folder, out var stagedDir) ||
            !Directory.Exists(stagedDir))
            throw new CommunityInstallException("invalid", "Staged mod folder is missing.");
        try
        {
            var plugins = ValidatePlugins(stagedDir);
            var capabilities = ModCapabilities.Analyze(stagedDir);
            return new StagedCommunityMod(staged.Id, staged.Folder, staged.Version, staged.Sha256, capabilities, plugins);
        }
        catch (CommunityInstallException)
        {
            ModInstaller.DiscardStaged(installRoot, staged);
            throw;
        }
        catch (InvalidOperationException ex)
        {
            ModInstaller.DiscardStaged(installRoot, staged);
            throw new CommunityInstallException("invalid", ex.Message, ex);
        }
    }

    /// <summary>
    /// Install from a local zip: a zip with a wasm plugin needs community consent and goes through the
    /// community record and plugin path; a zip without plugins installs directly after the card.
    /// </summary>
    public static async Task<LocalInstallResult> InstallLocalAsync(
        ModInstaller installer,
        string installRoot,
        string zipPath,
        string? folderName,
        bool allowCommunityMods,
        CuratedList? curated,
        Func<ModCapabilities, bool>? confirm = null,
        IProgress<ContentInstallProgress>? progress = null,
        CancellationToken cancel = default,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(installer);
        var staged = await installer.StageFromZipAsync(installRoot, zipPath, folderName, progress, cancel)
            .ConfigureAwait(false);
        try
        {
            if (!SafePath.TryJoin(installRoot, ModInstaller.StagedRelative + "/" + staged.Folder, out var stagedDir) ||
                !Directory.Exists(stagedDir))
                throw new CommunityInstallException("invalid", "Staged mod folder is missing.");

            if (HasPluginWasm(stagedDir))
            {
                if (!allowCommunityMods)
                    throw new CommunityInstallException("community_disabled", CommunityDisabledMessage);
                var community = PrepareLocal(installRoot, staged);
                if (confirm is not null && !confirm(community.Capabilities))
                {
                    ModInstaller.DiscardStaged(installRoot, staged);
                    throw new CommunityInstallException("cancelled", "Install cancelled.");
                }

                var promoted = Promote(installRoot, community, curated, log, local: true);
                return new LocalInstallResult(promoted.Mod, promoted.Record, promoted.Capabilities, promoted.Plugins);
            }
            else
            {
                var capabilities = ModCapabilities.Analyze(stagedDir);
                if (confirm is not null && !confirm(capabilities))
                {
                    ModInstaller.DiscardStaged(installRoot, staged);
                    throw new CommunityInstallException("cancelled", "Install cancelled.");
                }

                var installed = ModInstaller.CommitStaged(installRoot, staged);
                return new LocalInstallResult(installed, null, capabilities, Array.Empty<CommunityPluginRecord>());
            }
        }
        catch
        {
            ModInstaller.DiscardStaged(installRoot, staged);
            throw;
        }
    }

    public static CommunityInstallResult Promote(string installRoot, StagedCommunityMod staged, CuratedList? curated = null,
        Action<string>? log = null, bool local = false)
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
        var priorPluginsFile = ReadOptionalFile(installRoot, CommunityPlugins.Relative);
        var priorEnabledFile = ReadOptionalFile(installRoot, PluginEnablement.Relative);
        var priorPlugins = CommunityPlugins.Read(installRoot);
        var priorPins = PluginEnablement.Read(installRoot);
        var priorKnownIds = new HashSet<string>(priorPlugins.Select(p => p.Id), StringComparer.Ordinal);
        var priorEnabledIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pin in priorPins)
        {
            var at = pin.IndexOf('@');
            if (at > 0)
                priorEnabledIds.Add(pin[..at]);
        }

        var disabledIds = new HashSet<string>(
            staged.Plugins.Select(p => p.Manifest.Id).Where(id => priorKnownIds.Contains(id) && !priorEnabledIds.Contains(id)),
            StringComparer.Ordinal);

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

        var record = default(CommunityInstallRecord);
        var installedPlugins = new List<CommunityPluginRecord>();
        string? pluginBackupRoot = null;
        var backedUpVersions = new Dictionary<(string Id, string Version), string>();
        var newVersionDirs = new List<(string Id, string Version)>();
        try
        {
            ModsStore.AddOrEnable(installRoot, staged.Id);
            RemoveInstallRecords(installRoot, staged.Folder);
            record = local
                ? RecordLocal(installRoot, staged.Folder, staged.Sha256, dest)
                : Record(installRoot, staged.Folder + "-" + staged.Version, staged.Sha256, dest);
            var movedPlugins = new List<StagedCommunityPlugin>(staged.Plugins.Count);
            foreach (var p in staged.Plugins)
            {
                var rel = Path.GetRelativePath(stagedDir, p.SourceDir);
                if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
                    throw new CommunityInstallException("invalid_plugin", "Plugin source is outside the staged mod.");
                movedPlugins.Add(p with { SourceDir = Path.GetFullPath(Path.Combine(dest, rel)) });
            }

            foreach (var p in movedPlugins)
            {
                var id = p.Manifest.Id;
                var version = p.Manifest.Version;
                if (!SafePath.TryJoin(installRoot, "platform/plugins/" + id + "/" + version, out var target))
                    throw new CommunityInstallException("invalid_plugin", "Plugin destination is outside the install.");
                if (Directory.Exists(target))
                {
                    if (IsReparse(target))
                        throw new CommunityInstallException("invalid_plugin", "Plugin destination is a reparse point.");
                    pluginBackupRoot ??= EnsureRealDirectory(installRoot, ModInstaller.StagedRelative + "/.tmp_plugin_" + stamp);
                    var saved = Path.Combine(pluginBackupRoot, id, version);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    Directory.Move(target, saved);
                    backedUpVersions[(id, version)] = saved;
                }
                else
                {
                    newVersionDirs.Add((id, version));
                }
            }

            installedPlugins.AddRange(InstallPlugins(installRoot, movedPlugins, log, pruneOlder: false, disabledIds));

            var installed = ModsStore.Discover(installRoot)
                .FirstOrDefault(m => string.Equals(m.Id, staged.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Mod installed but was not discovered: " + staged.Id);

            PruneOldPluginVersions(installRoot, installedPlugins, log);
            if (backup is not null)
                TryDeleteDir(backup);
            if (pluginBackupRoot is not null)
                TryDeleteDir(pluginBackupRoot);
            return new CommunityInstallResult(installed, record!, staged.Capabilities, installedPlugins);
        }
        catch
        {
            var restored = true;
            foreach (var saved in backedUpVersions)
            {
                DeletePluginVersionDir(installRoot, saved.Key.Id, saved.Key.Version);
                if (SafePath.TryJoin(installRoot, "platform/plugins/" + saved.Key.Id + "/" + saved.Key.Version, out var target))
                {
                    try
                    {
                        var parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);
                        if (!Directory.Exists(target) && Directory.Exists(saved.Value))
                            Directory.Move(saved.Value, target);
                        else if (Directory.Exists(saved.Value))
                            restored = false;
                    }
                    catch
                    {
                        restored = false;
                    }
                }
            }

            if (pluginBackupRoot is not null && restored)
                TryDeleteDir(pluginBackupRoot);
            foreach (var (id, version) in newVersionDirs)
            {
                DeletePluginVersionDir(installRoot, id, version);
                if (SafePath.TryJoin(installRoot, "platform/plugins/" + id, out var idDir) &&
                    Directory.Exists(idDir) && !IsReparse(idDir))
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(idDir).Any())
                            Directory.Delete(idDir, recursive: false);
                    }
                    catch
                    {
                        // Left for the sweep.
                    }
                }
            }

            RestoreOptionalFile(installRoot, CommunityPlugins.Relative, priorPluginsFile);
            RestoreOptionalFile(installRoot, PluginEnablement.Relative, priorEnabledFile);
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

    static void PruneOldPluginVersions(string installRoot, IReadOnlyList<CommunityPluginRecord> installed, Action<string>? log)
    {
        foreach (var rec in installed)
        {
            try
            {
                var old = CommunityPlugins.Read(installRoot)
                    .Where(p => p.Id == rec.Id && p.Version != rec.Version)
                    .ToList();
                if (old.Count == 0)
                    continue;
                CommunityPlugins.RemoveOtherVersions(installRoot, rec.Id, rec.Version);
                foreach (var entry in old)
                    DeletePluginVersionDir(installRoot, entry.Id, entry.Version);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or CommunityInstallException)
            {
                log?.Invoke("prune old plugin versions failed for " + rec.Id + ": " + ex.Message);
            }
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
        CancellationToken cancel = default,
        Action<string>? log = null)
    {
        var staged = await StageAsync(installer, installRoot, package, versionNumber, allowCommunityMods, curated,
            progress, cancel).ConfigureAwait(false);
        if (confirm is not null && !confirm(staged.Capabilities))
        {
            DiscardStaged(installRoot, staged);
            throw new CommunityInstallException("cancelled", "Install cancelled.");
        }

        return Promote(installRoot, staged, curated, log);
    }

    public static IReadOnlyList<StagedCommunityPlugin> ValidatePlugins(string modDir)
    {
        var result = new List<StagedCommunityPlugin>();
        if (!SafePath.TryJoin(modDir, "plugins", out var pluginsDir) || !Directory.Exists(pluginsDir))
            return result;
        if (IsReparse(pluginsDir))
            throw new CommunityInstallException("invalid_plugin", "Mod plugins folder is a reparse point.");

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(pluginsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CommunityInstallException("invalid_plugin", "Could not list the mod plugins folder.", ex);
        }

        foreach (var dir in dirs.OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
        {
            if (IsReparse(dir))
                throw new CommunityInstallException("invalid_plugin", "Mod plugin folder is a reparse point.");
            var dirName = Path.GetFileName(dir);
            if (!PluginStatement.IsId(dirName))
                throw new CommunityInstallException("invalid_plugin", "Plugin folder name '" + dirName + "' is not a valid plugin id.");
            if (!SafePath.TryJoin(dir, "plugin.json", out var jsonPath) || !File.Exists(jsonPath))
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + dirName + "' has no plugin.json.");

            PluginManifest manifest;
            try
            {
                manifest = PluginManifestReader.ParseFile(jsonPath);
            }
            catch (InvalidOperationException ex)
            {
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + dirName + "': " + ex.Message, ex);
            }

            if (!string.Equals(manifest.Id, dirName, StringComparison.Ordinal))
                throw new CommunityInstallException("invalid_plugin",
                    "Plugin folder '" + dirName + "' does not match plugin.json id '" + manifest.Id + "'.");
            if (manifest.Tier == "native")
                throw new CommunityInstallException("native_plugin",
                    "Community mods may only ship wasm plugins; plugin '" + manifest.Id + "' is native-tier.");
            if (manifest.Tier != "wasm")
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + manifest.Id + "' has an unsupported tier.");

            if (!SafePath.TryJoin(dir, "plugin.wasm", out var wasmPath) || !File.Exists(wasmPath))
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + manifest.Id + "' has no plugin.wasm.");
            if (IsReparse(wasmPath))
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + manifest.Id + "' plugin.wasm is a reparse point.");
            var info = new FileInfo(wasmPath);
            if (info.Length <= 0 || info.Length > PluginStatement.WasmMaxBytes)
                throw new CommunityInstallException("invalid_plugin",
                    "Plugin '" + manifest.Id + "' plugin.wasm is empty or larger than 8 MiB.");
            var head = new byte[4];
            using (var fs = new FileStream(wasmPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var read = 0;
                while (read < head.Length)
                {
                    var n = fs.Read(head, read, head.Length - read);
                    if (n <= 0)
                        break;
                    read += n;
                }
            }

            if (!s_wasmMagic.IsMatch(Encoding.ASCII.GetString(head)))
                throw new CommunityInstallException("invalid_plugin", "Plugin '" + manifest.Id + "' plugin.wasm is not a wasm module.");
            var sha = ComputeFileSha256(wasmPath);
            result.Add(new StagedCommunityPlugin(manifest, dir, sha, info.Length));
        }

        return result;
    }

    static IReadOnlyList<CommunityPluginRecord> InstallPlugins(string installRoot, IReadOnlyList<StagedCommunityPlugin> plugins,
        Action<string>? log, bool pruneOlder = true, ISet<string>? disabledIds = null)
    {
        var installed = new List<CommunityPluginRecord>();
        try
        {
            foreach (var plugin in plugins)
            {
                var m = plugin.Manifest;
                if (m.Tier != "wasm")
                    throw new CommunityInstallException("native_plugin",
                        "Community mods may only ship wasm plugins; plugin '" + m.Id + "' is native-tier.");
                var dir = EnsureRealDirectory(installRoot, "platform/plugins/" + m.Id + "/" + m.Version);
                if (!SafePath.TryJoin(plugin.SourceDir, "plugin.wasm", out var wasmSrc) ||
                    !SafePath.TryJoin(plugin.SourceDir, "plugin.json", out var jsonSrc))
                    throw new CommunityInstallException("invalid_plugin", "Plugin source files are missing.");
                CopyAtomic(wasmSrc, Path.Combine(dir, "plugin.wasm"));
                CopyAtomic(jsonSrc, Path.Combine(dir, "plugin.json"));
                var previous = pruneOlder
                    ? CommunityPlugins.Read(installRoot)
                        .Where(p => p.Id == m.Id && p.Version != m.Version)
                        .ToList()
                    : new List<CommunityPluginRecord>();
                var record = new CommunityPluginRecord(m.Id, m.Version, plugin.WasmSha256, m.Caps, m.Hosts);
                CommunityPlugins.Upsert(installRoot, record);
                if (disabledIds is null || !disabledIds.Contains(m.Id))
                    EnablePin(installRoot, m.Id + "@" + m.Version);
                if (previous.Count > 0)
                {
                    CommunityPlugins.RemoveOtherVersions(installRoot, m.Id, m.Version);
                    foreach (var old in previous)
                        DeletePluginVersionDir(installRoot, old.Id, old.Version);
                }

                installed.Add(record);
                log?.Invoke("installed community plugin " + m.Id + "@" + m.Version);
            }
        }
        catch
        {
            foreach (var p in installed)
                TryRemovePlugin(installRoot, p.Id, p.Version);
            throw;
        }

        return installed;
    }

    public static string? EnableCommunityPlugin(string installRoot, string id, string version, CuratedList list)
    {
        if (!PluginStatement.IsId(id) || !PluginStatement.IsVersion(version))
            return "bad_pin";
        if (list.IsPluginRevoked(id, version))
            return "revoked";
        CommunityPluginRecord? record = null;
        foreach (var p in CommunityPlugins.Read(installRoot))
        {
            if (p.Id == id && p.Version == version)
            {
                record = p;
                break;
            }
        }

        if (record is null)
            return "not_in_catalog";
        if (!SafePath.TryJoin(installRoot, "platform/plugins/" + id + "/" + version + "/plugin.wasm", out var wasm) ||
            !File.Exists(wasm) || IsReparse(wasm))
            return "not_installed";
        if (!string.Equals(ComputeFileSha256(wasm), record.Sha256, StringComparison.Ordinal))
            return "hash_mismatch";
        try
        {
            EnablePin(installRoot, id + "@" + version);
        }
        catch (CommunityInstallException ex)
        {
            return ex.Code;
        }

        return null;
    }

    static void EnablePin(string installRoot, string pin)
    {
        var at = pin.IndexOf('@');
        if (at <= 0)
            throw new InvalidOperationException("Refusing malformed plugin pin.");
        var id = pin[..at];
        var pins = PluginEnablement.Read(installRoot)
            .Where(p => !p.StartsWith(id + "@", StringComparison.Ordinal))
            .ToList();
        pins.Add(pin);
        if (pins.Count > PluginEnablement.MaxEntries)
            throw new CommunityInstallException("full", "The plugin enable list is full (" + PluginEnablement.MaxEntries + ").");
        PluginEnablement.Write(installRoot, pins);
    }

    static void RemoveEnabledPin(string installRoot, string pin)
    {
        var pins = PluginEnablement.Read(installRoot).ToList();
        if (pins.Remove(pin))
            PluginEnablement.Write(installRoot, pins);
    }

    static string EnsureRealDirectory(string installRoot, string relative)
    {
        if (!SafePath.TryJoin(installRoot, relative, out var full))
            throw new InvalidOperationException("Refusing plugin directory outside the install.");
        var rootFull = Path.GetFullPath(installRoot);
        var current = rootFull;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                if (IsReparse(current))
                    throw new InvalidOperationException("Plugin directory is a reparse point.");
            }
            else
            {
                Directory.CreateDirectory(current);
            }
        }

        if (!Directory.Exists(full))
            throw new InvalidOperationException("Plugin directory could not be created.");
        return full;
    }

    static void CopyAtomic(string source, string dest)
    {
        if (File.Exists(dest) && IsReparse(dest))
            throw new InvalidOperationException("Plugin destination is a reparse point.");
        var tmp = dest + ".tmp";
        File.Copy(source, tmp, overwrite: true);
        File.Move(tmp, dest, overwrite: true);
    }

    static void TryRemovePlugin(string installRoot, string id, string version)
    {
        try
        {
            CommunityPlugins.Remove(installRoot, id, version);
        }
        catch
        {
            // Best effort during rollback/cleanup.
        }

        try
        {
            RemoveEnabledPin(installRoot, id + "@" + version);
        }
        catch
        {
            // Best effort during rollback/cleanup.
        }

        DeletePluginVersionDir(installRoot, id, version);
    }

    static void DeletePluginVersionDir(string installRoot, string id, string version)
    {
        if (!PluginStatement.IsId(id) || !PluginStatement.IsVersion(version))
            return;
        if (!SafePath.TryJoin(installRoot, "platform/plugins/" + id + "/" + version, out var dir))
            return;
        if (!Directory.Exists(dir) || IsReparse(dir))
            return;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         AttributesToSkip = 0,
                     }))
            {
                if (IsReparse(entry))
                    return;
            }

            Directory.Delete(dir, recursive: true);
            if (SafePath.TryJoin(installRoot, "platform/plugins/" + id, out var idDir) &&
                Directory.Exists(idDir) && !IsReparse(idDir) &&
                !Directory.EnumerateFileSystemEntries(idDir).Any())
                Directory.Delete(idDir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next cleanup.
        }
    }

    public static IReadOnlyList<string> DetachModPlugins(string installRoot, string modFolderName)
    {
        var removed = new List<string>();
        if (string.IsNullOrWhiteSpace(modFolderName))
            return removed;
        if (!SafePath.TryJoin(ModsStore.ModsDirectory(installRoot), modFolderName, out var modDir))
            return removed;
        if (!Directory.Exists(modDir) || IsReparse(modDir))
            return removed;
        if (!SafePath.TryJoin(modDir, "plugins", out var pluginsDir) || !Directory.Exists(pluginsDir) || IsReparse(pluginsDir))
            return removed;

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(pluginsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return removed;
        }

        foreach (var dir in dirs)
        {
            if (IsReparse(dir))
                continue;
            if (!SafePath.TryJoin(dir, "plugin.json", out var jsonPath) || !File.Exists(jsonPath))
                continue;
            PluginManifest manifest;
            try
            {
                manifest = PluginManifestReader.ParseFile(jsonPath);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                continue;
            }

            CommunityPlugins.Remove(installRoot, manifest.Id, manifest.Version);
            RemoveEnabledPin(installRoot, manifest.Id + "@" + manifest.Version);
            DeletePluginVersionDir(installRoot, manifest.Id, manifest.Version);
            removed.Add(manifest.Id + "@" + manifest.Version);
        }

        return removed;
    }

    public static IReadOnlyList<string> AttachModPlugins(string installRoot, string modFolderName, bool allowCommunityMods,
        Action<string>? log = null)
    {
        if (!allowCommunityMods || string.IsNullOrWhiteSpace(modFolderName))
            return Array.Empty<string>();
        if (!SafePath.TryJoin(ModsStore.ModsDirectory(installRoot), modFolderName, out var modDir))
            return Array.Empty<string>();
        if (!Directory.Exists(modDir) || IsReparse(modDir))
            return Array.Empty<string>();
        if (!HasRecord(Read(installRoot), modFolderName, null))
            return Array.Empty<string>();
        var plugins = ValidatePlugins(modDir);
        if (plugins.Count == 0)
            return Array.Empty<string>();
        var recs = InstallPlugins(installRoot, plugins, log);
        return recs.Select(r => r.Id + "@" + r.Version).ToList();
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

    static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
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
