using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R5Flowstate.Contracts;

namespace R5Flowstate.Content;

public sealed record EngineProductSpec(string File, string Sha256, long Size, IReadOnlyList<uint> Builds);
public sealed record EngineExtraSpec(string File, string Sha256, long Size);
public sealed record EngineApproval(string Id, string Version, string Product, string Sha256, string Date);

public sealed class EngineManifest
{
    public string Id { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public int Api { get; init; }
    public Dictionary<string, EngineProductSpec> Products { get; init; } = new(StringComparer.Ordinal);
    public IReadOnlyList<EngineExtraSpec> Extras { get; init; } = Array.Empty<EngineExtraSpec>();
}

public sealed class EnginePolicy
{
    public bool Enabled { get; set; }
    public List<EngineApproval> Approvals { get; set; } = new();
}

public sealed record EngineInstalledMod(
    string ModFolder, string Id, string Version, string Dir, EngineManifest Manifest, bool Approved, string State, string Reason);

public sealed record EngineModPaths(string Root)
{
    public const string PolicyRelative = "platform/plugins/engine_mods.json";
    public const string QuarantineRelative = "platform/plugins/engine_quarantine.json";
}

/// <summary>
/// Engine mods are native DLLs that run as programs on the player's PC with the
/// player's permissions. There is no sandbox. Safety is consent, exact file
/// pinning, review for one-click installs, and attribution.
/// </summary>
public static class EngineMods
{
    public const int MaxManifestBytes = 8192;
    public const int MaxPolicyBytes = 65536;
    public const long MaxDllBytes = 64L * 1024 * 1024;
    public const int MaxApprovals = 128;
    public const int MaxExtras = 16;
    public const int MaxBuilds = 16;
    public const string QuarantineRelative = "platform/plugins/engine_quarantine.json";

    static readonly char[] s_hex = "0123456789abcdef".ToCharArray();

    static bool AsciiName(string s, int min, int max, string? extra = null)
    {
        if (s.Length < min || s.Length > max)
            return false;
        foreach (var c in s)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' || (extra is not null && extra.Contains(c))))
                return false;
        }

        return true;
    }

    public static bool IsEngineId(string? s) => s is not null && AsciiName(s, 3, 32) && s.Contains("__", StringComparison.Ordinal);

    public static bool IsVersion(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 23)
            return false;
        var parts = s.Split('.');
        if (parts.Length != 3)
            return false;
        foreach (var p in parts)
        {
            if (p.Length is < 1 or > 6 || p.Any(c => !char.IsAsciiDigit(c)))
                return false;
        }

        return true;
    }

    public static bool IsSha(string? s) =>
        s is not null && s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsDate(string? s)
    {
        if (s is null || s.Length != 10 || s[4] != '-' || s[7] != '-')
            return false;
        if (!DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        return true;
    }

    public static bool IsDllName(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 64 || s.EndsWith('.') || s.StartsWith('.'))
            return false;
        if (!s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                return false;
        }

        return true;
    }

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    static bool ReadText(string path, int maxBytes, out string text)
    {
        text = string.Empty;
        try
        {
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return false;
            var info = new FileInfo(path);
            if (info.Length < 0 || info.Length > maxBytes)
                return false;
            text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static byte[]? ReadBytesCapped(string path, long maxBytes)
    {
        try
        {
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return null;
            var info = new FileInfo(path);
            if (info.Length < 1 || info.Length > maxBytes)
                return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static bool WriteAtomic(string path, byte[] bytes)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir))
                return false;
            Directory.CreateDirectory(dir);
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                return false;
            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return false;
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static EnginePolicy ReadPolicy(string installRoot)
    {
        var policy = new EnginePolicy();
        if (!SafePath.TryJoin(installRoot, EngineModPaths.PolicyRelative, out var path) || !ReadText(path, MaxPolicyBytes, out var text))
            return policy;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var ver) || ver != 1 ||
                !root.TryGetProperty("enabled", out var en) || en.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !root.TryGetProperty("approvals", out var arr) || arr.ValueKind != JsonValueKind.Array ||
                arr.GetArrayLength() > MaxApprovals)
                return new EnginePolicy();
            policy.Enabled = en.GetBoolean();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return new EnginePolicy();
                var id = item.TryGetProperty("id", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                var version = item.TryGetProperty("version", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                var product = item.TryGetProperty("product", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var sha = item.TryGetProperty("sha256", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                var date = item.TryGetProperty("date", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                if (!IsEngineId(id) || !IsVersion(version) || product is not ("client" or "server") || !IsSha(sha) || !IsDate(date))
                    return new EnginePolicy();
                policy.Approvals.Add(new EngineApproval(id!, version!, product!, sha!, date!));
            }

            return policy;
        }
        catch (JsonException)
        {
            return new EnginePolicy();
        }
    }

    static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var c in s)
        {
            if (c == '"' || c == '\\')
                sb.Append('\\').Append(c);
            else if (c is >= (char)0x20 and <= (char)0x7e)
                sb.Append(c);
        }

        sb.Append('"');
        return sb.ToString();
    }

    public static bool WritePolicy(string installRoot, EnginePolicy policy, Action<string>? log = null)
    {
        if (policy.Approvals.Count > MaxApprovals)
            return false;
        if (!SafePath.TryJoin(installRoot, EngineModPaths.PolicyRelative, out var path))
            return false;
        var sb = new StringBuilder();
        sb.Append("{\"v\":1,\"enabled\":").Append(policy.Enabled ? "true" : "false").Append(",\"approvals\":[");
        for (var i = 0; i < policy.Approvals.Count; i++)
        {
            var a = policy.Approvals[i];
            if (!IsEngineId(a.Id) || !IsVersion(a.Version) || a.Product is not ("client" or "server") || !IsSha(a.Sha256) || !IsDate(a.Date))
                return false;
            if (i > 0)
                sb.Append(',');
            sb.Append("{\"id\":").Append(Quote(a.Id)).Append(",\"version\":").Append(Quote(a.Version))
                .Append(",\"product\":").Append(Quote(a.Product)).Append(",\"sha256\":").Append(Quote(a.Sha256))
                .Append(",\"date\":").Append(Quote(a.Date)).Append('}');
        }

        sb.Append("]}");
        var ok = WriteAtomic(path, Encoding.ASCII.GetBytes(sb.ToString()));
        if (!ok)
            log?.Invoke("could not write engine_mods.json");
        return ok;
    }

    public static bool SetEnabled(string installRoot, bool enabled, Action<string>? log = null)
    {
        var policy = ReadPolicy(installRoot);
        policy.Enabled = enabled;
        return WritePolicy(installRoot, policy, log);
    }

    public static bool IsApproved(EnginePolicy policy, string id, string version, string product, string sha256) =>
        policy.Approvals.Any(a => a.Id == id && a.Version == version && a.Product == product && a.Sha256 == sha256);

    public static bool Approve(string installRoot, string id, string version, string product, string sha256, string date, Action<string>? log = null)
    {
        var policy = ReadPolicy(installRoot);
        if (!policy.Enabled)
            return false;
        policy.Approvals.RemoveAll(a => a.Id == id && a.Version == version && a.Product == product);
        if (policy.Approvals.Count >= MaxApprovals)
            return false;
        policy.Approvals.Add(new EngineApproval(id, version, product, sha256, date));
        return WritePolicy(installRoot, policy, log);
    }

    /// <summary>Replaces every approval of this mod with exactly the DLLs its engine.json names, extras included.</summary>
    public static bool ApproveManifest(string installRoot, EngineManifest man, string date, Action<string>? log = null)
    {
        var policy = ReadPolicy(installRoot);
        if (!policy.Enabled || !IsEngineId(man.Id))
            return false;
        policy.Approvals.RemoveAll(a => a.Id == man.Id);
        foreach (var product in man.Products)
        {
            policy.Approvals.Add(new EngineApproval(man.Id, man.Version, product.Key, product.Value.Sha256, date));
            foreach (var extra in man.Extras)
                policy.Approvals.Add(new EngineApproval(man.Id, man.Version, product.Key, extra.Sha256, date));
        }

        return WritePolicy(installRoot, policy, log);
    }

    public static bool RemoveApproval(string installRoot, string id, Action<string>? log = null)
    {
        var policy = ReadPolicy(installRoot);
        var removed = policy.Approvals.RemoveAll(a => a.Id == id) > 0;
        if (removed)
            WritePolicy(installRoot, policy, log);
        return removed;
    }

    //---------------------------------------------------------------------
    // Quarantine (boot guard / revoked hashes)
    //---------------------------------------------------------------------
    public sealed record QuarantineEntry(string Id, string Version, string Product, string Sha256, string Reason, string Date);

    public static List<QuarantineEntry> ReadQuarantine(string installRoot)
    {
        var list = new List<QuarantineEntry>();
        if (!SafePath.TryJoin(installRoot, QuarantineRelative, out var path) || !ReadText(path, MaxPolicyBytes, out var text))
            return list;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var ver) || ver != 1 ||
                !root.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() > 256)
                return list;
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object)
                    continue;
                string? Str(string k) => e.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var id = Str("id");
                var version = Str("version");
                var product = Str("product");
                var sha = Str("sha256");
                var reason = Str("reason");
                var date = Str("date");
                if (!IsEngineId(id) || !IsVersion(version) || product is not ("client" or "server") || !IsSha(sha) ||
                    string.IsNullOrEmpty(reason) || reason!.Length > 120 || !IsDate(date))
                    continue;
                list.Add(new QuarantineEntry(id!, version!, product!, sha!, reason!, date!));
            }
        }
        catch (JsonException)
        {
        }

        return list;
    }

    public static bool WriteQuarantine(string installRoot, IReadOnlyList<QuarantineEntry> entries, Action<string>? log = null)
    {
        if (!SafePath.TryJoin(installRoot, QuarantineRelative, out var path))
            return false;
        var sb = new StringBuilder();
        sb.Append("{\"v\":1,\"entries\":[");
        for (var i = 0; i < entries.Count && i < 256; i++)
        {
            var e = entries[i];
            if (i > 0)
                sb.Append(',');
            sb.Append("{\"id\":").Append(Quote(e.Id)).Append(",\"version\":").Append(Quote(e.Version))
                .Append(",\"product\":").Append(Quote(e.Product)).Append(",\"sha256\":").Append(Quote(e.Sha256))
                .Append(",\"reason\":").Append(Quote(e.Reason.Length > 120 ? e.Reason[..120] : e.Reason))
                .Append(",\"date\":").Append(Quote(e.Date)).Append('}');
        }

        sb.Append("]}");
        var ok = WriteAtomic(path, Encoding.ASCII.GetBytes(sb.ToString()));
        if (!ok)
            log?.Invoke("could not write engine_quarantine.json");
        return ok;
    }

    public static void QuarantineAdd(string installRoot, string id, string version, string product, string sha, string reason, string date, Action<string>? log = null)
    {
        var entries = ReadQuarantine(installRoot);
        entries.RemoveAll(e => e.Id == id && e.Product == product && e.Sha256 == sha);
        entries.Add(new QuarantineEntry(id, version, product, sha, reason, date));
        WriteQuarantine(installRoot, entries, log);
    }

    public static void ReconcileRevoked(string installRoot, CuratedList list, string date, Action<string>? log = null)
    {
        if (list.PluginsRevoked.Count == 0)
            return;
        var policy = ReadPolicy(installRoot);
        var changed = false;
        foreach (var rev in list.PluginsRevoked)
        {
            var plugin = list.Plugins.FirstOrDefault(p => p.Id == rev.Id && p.Version == rev.Version && p.Tier == "engine");
            if (plugin is not null)
            {
                foreach (var product in plugin.EngineProducts)
                {
                    QuarantineAdd(installRoot, rev.Id, rev.Version, product.Product, product.Sha256,
                        "revoked: " + rev.Reason, date, log);
                    changed |= policy.Approvals.RemoveAll(a => a.Id == rev.Id && a.Version == rev.Version && a.Sha256 == product.Sha256) > 0;
                }
                log?.Invoke("engine mod " + rev.Id + "@" + rev.Version + " disabled: revoked (" + rev.Reason + ")");
            }
            else
            {
                foreach (var a in policy.Approvals.Where(a => a.Id == rev.Id && a.Version == rev.Version).ToList())
                {
                    QuarantineAdd(installRoot, a.Id, a.Version, a.Product, a.Sha256, "revoked: " + rev.Reason, date, log);
                    changed |= policy.Approvals.Remove(a);
                }
                if (changed)
                    log?.Invoke("engine mod " + rev.Id + "@" + rev.Version + " disabled: revoked (" + rev.Reason + ")");
            }
        }

        if (changed)
            WritePolicy(installRoot, policy, log);
    }

    public static void Retry(string installRoot, string? id = null, Action<string>? log = null)
    {
        var entries = ReadQuarantine(installRoot);
        if (id is null)
            entries.Clear();
        else
            entries.RemoveAll(e => e.Id == id);
        WriteQuarantine(installRoot, entries, log);
        foreach (var product in new[] { "client", "server" })
        {
            if (!SafePath.TryJoin(installRoot, "platform/plugins/engine_boot_" + product + ".json", out var marker))
                continue;
            TryDeleteFile(marker);
            if (SafePath.TryJoin(installRoot, "platform/plugins/engine_boot_fail_" + product + ".txt", out var fails))
                TryDeleteFile(fails);
            if (SafePath.TryJoin(installRoot, "platform/plugins/engine_all_off_" + product + ".flag", out var off))
                TryDeleteFile(off);
        }
    }

    //---------------------------------------------------------------------
    // Manifest and package checks
    //---------------------------------------------------------------------
    public static bool TryParseManifest(string text, out EngineManifest manifest, out string error)
    {
        manifest = new EngineManifest();
        error = string.Empty;
        if (text.Length > MaxManifestBytes)
        {
            error = "engine.json is too large";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "engine.json must be an object";
                return false;
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is not ("id" or "version" or "api" or "products" or "extra"))
                {
                    error = "engine.json has an unknown key";
                    return false;
                }
            }

            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            var version = root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String ? verEl.GetString() : null;
            if (!IsEngineId(id) || !IsVersion(version))
            {
                error = "engine.json id or version is invalid";
                return false;
            }

            if (!root.TryGetProperty("api", out var apiEl) || !apiEl.TryGetInt32(out var api) || api != 1)
            {
                error = "engine.json api must be 1";
                return false;
            }

            if (!root.TryGetProperty("products", out var productsEl) || productsEl.ValueKind != JsonValueKind.Object)
            {
                error = "engine.json products is missing";
                return false;
            }

            var products = new Dictionary<string, EngineProductSpec>(StringComparer.Ordinal);
            foreach (var prop in productsEl.EnumerateObject())
            {
                if (prop.Name is not ("client" or "server"))
                {
                    error = "engine.json product name";
                    return false;
                }

                if (!TryProduct(prop.Value, out var spec, out error))
                    return false;
                products[prop.Name] = spec!;
            }

            if (products.Count == 0)
            {
                error = "engine.json lists no product";
                return false;
            }

            var extras = new List<EngineExtraSpec>();
            if (root.TryGetProperty("extra", out var extrasEl))
            {
                if (extrasEl.ValueKind != JsonValueKind.Array || extrasEl.GetArrayLength() > MaxExtras)
                {
                    error = "engine.json extra list";
                    return false;
                }

                foreach (var item in extrasEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 3)
                    {
                        error = "engine.json extra entry";
                        return false;
                    }

                    var file = item.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    var sha = item.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    if (!IsDllName(file) || !IsSha(sha) ||
                        !item.TryGetProperty("size", out var sz) || !sz.TryGetInt64(out var size) || size < 1 || size > MaxDllBytes)
                    {
                        error = "engine.json extra entry is invalid";
                        return false;
                    }

                    if (products.Values.Any(p => string.Equals(p.File, file, StringComparison.OrdinalIgnoreCase)) ||
                        extras.Any(e => string.Equals(e.File, file, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = "engine.json extra duplicates a DLL";
                        return false;
                    }

                    extras.Add(new EngineExtraSpec(file!, sha!, size));
                }
            }

            manifest = new EngineManifest
            {
                Id = id!,
                Version = version!,
                Api = api,
                Products = products,
                Extras = extras,
            };
            return true;
        }
        catch (JsonException)
        {
            error = "engine.json is not valid JSON";
            return false;
        }
    }

    static bool TryProduct(JsonElement el, out EngineProductSpec? spec, out string error)
    {
        spec = null;
        error = string.Empty;
        if (el.ValueKind != JsonValueKind.Object || el.EnumerateObject().Count() != 4)
        {
            error = "product entry must have file, sha256, size, builds";
            return false;
        }

        var file = el.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var sha = el.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (!IsDllName(file) || !IsSha(sha))
        {
            error = "product file or sha256 is invalid";
            return false;
        }

        if (!el.TryGetProperty("size", out var sz) || !sz.TryGetInt64(out var size) || size < 1 || size > MaxDllBytes)
        {
            error = "product size is invalid";
            return false;
        }

        if (!el.TryGetProperty("builds", out var buildsEl) || buildsEl.ValueKind != JsonValueKind.Array ||
            buildsEl.GetArrayLength() is < 1 or > MaxBuilds)
        {
            error = "product builds is invalid";
            return false;
        }

        var builds = new List<uint>();
        foreach (var b in buildsEl.EnumerateArray())
        {
            if (!b.TryGetUInt32(out var ts))
            {
                error = "product builds entry is invalid";
                return false;
            }

            builds.Add(ts);
        }

        spec = new EngineProductSpec(file!, sha!, size, builds);
        return true;
    }

    public static bool PeVerify(byte[] data, string? wantExport, out string error)
    {
        error = string.Empty;
        if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
        {
            error = "not a PE image";
            return false;
        }

        int lfanew = BitConverter.ToInt32(data, 0x3C);
        if (lfanew < 0x40 || lfanew + 0x40 > data.Length || data[lfanew] != 'P' || data[lfanew + 1] != 'E' || data[lfanew + 2] != 0 || data[lfanew + 3] != 0)
        {
            error = "bad PE header";
            return false;
        }

        int machine = BitConverter.ToUInt16(data, lfanew + 4);
        int sections = BitConverter.ToUInt16(data, lfanew + 6);
        int optSize = BitConverter.ToUInt16(data, lfanew + 20);
        int chars = BitConverter.ToUInt16(data, lfanew + 22);
        if (machine != 0x8664 || (chars & 0x2000) == 0 || sections is 0 or > 96)
        {
            error = "not an x64 DLL";
            return false;
        }

        int opt = lfanew + 24;
        if (optSize < 240 || opt + optSize > data.Length || BitConverter.ToUInt16(data, opt) != 0x20B)
        {
            error = "bad PE32+ header";
            return false;
        }

        uint sizeOfImage = BitConverter.ToUInt32(data, opt + 56);
        if (sizeOfImage < 0x40 || sizeOfImage > 256u * 1024u * 1024u)
        {
            error = "bad image size";
            return false;
        }

        int sec = opt + optSize;
        if (sec + sections * 40 > data.Length)
        {
            error = "bad section table";
            return false;
        }

        var secs = new List<(uint va, uint span, uint raw, uint rawSize)>();
        for (var i = 0; i < sections; i++)
        {
            int s = sec + i * 40;
            uint va = BitConverter.ToUInt32(data, s + 12);
            uint vs = BitConverter.ToUInt32(data, s + 8);
            uint rawSize = BitConverter.ToUInt32(data, s + 16);
            uint raw = BitConverter.ToUInt32(data, s + 20);
            uint sc = BitConverter.ToUInt32(data, s + 36);
            if ((sc & 0x80000000u) != 0 && (sc & 0x20000000u) != 0)
            {
                error = "writable and executable section";
                return false;
            }

            secs.Add((va, Math.Max(vs, rawSize), raw, rawSize));
        }

        if (wantExport is null)
            return true;
        uint expRva = BitConverter.ToUInt32(data, opt + 112);
        uint expSize = BitConverter.ToUInt32(data, opt + 116);
        if (expRva == 0 || expSize < 40)
        {
            error = "no export table";
            return false;
        }

        int? RvaOff(uint rva)
        {
            foreach (var s in secs)
            {
                if (rva >= s.va && rva < s.va + s.span)
                {
                    uint d = rva - s.va;
                    if (d >= s.rawSize)
                        return null;
                    long off = s.raw + d;
                    return off < data.Length ? (int)off : null;
                }
            }

            return null;
        }

        var eo = RvaOff(expRva);
        if (eo is null || eo + 40 > data.Length)
        {
            error = "bad export table";
            return false;
        }

        uint nnames = BitConverter.ToUInt32(data, eo.Value + 24);
        uint anames = BitConverter.ToUInt32(data, eo.Value + 32);
        uint aords = BitConverter.ToUInt32(data, eo.Value + 36);
        if (nnames != 1)
        {
            error = "must export only " + wantExport;
            return false;
        }

        var no = RvaOff(anames);
        var oo = RvaOff(aords);
        if (no is null || no + 4 > data.Length || oo is null || oo + 2 > data.Length)
        {
            error = "bad export table";
            return false;
        }

        var nr = RvaOff(BitConverter.ToUInt32(data, no.Value));
        if (nr is null)
        {
            error = "bad export name";
            return false;
        }

        int end = Array.IndexOf(data, (byte)0, nr.Value, Math.Min(128, data.Length - nr.Value));
        if (end < 0 || Encoding.ASCII.GetString(data, nr.Value, end - nr.Value) != wantExport)
        {
            error = "export is not " + wantExport;
            return false;
        }

        return true;
    }

    static bool DirectorySafe(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return false;
            var root = Path.GetPathRoot(dir) ?? string.Empty;
            var cur = Path.GetFullPath(dir);
            while (!string.Equals(cur, root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.GetAttributes(cur).HasFlag(FileAttributes.ReparsePoint))
                    return false;
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent))
                    break;
                cur = parent;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static bool TryVerifyPackage(string folder, string? expectId, out EngineManifest? manifest, out string error)
    {
        manifest = null;
        error = string.Empty;
        if (!Directory.Exists(folder) || !DirectorySafe(folder))
        {
            error = "folder is missing or a reparse point";
            return false;
        }

        if (!ReadText(Path.Combine(folder, "engine.json"), MaxManifestBytes, out var text))
        {
            error = "engine.json missing or unreadable";
            return false;
        }

        if (!TryParseManifest(text, out var man, out error))
            return false;
        if (expectId is not null && man.Id != expectId)
        {
            error = "engine.json id does not match the folder";
            return false;
        }

        if (!Directory.Exists(Path.Combine(folder, "src")) || !Directory.EnumerateFiles(Path.Combine(folder, "src"), "*", SearchOption.AllDirectories).Any())
        {
            error = "src/ is required";
            return false;
        }

        var listed = new Dictionary<string, (string kind, string sha, long size)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in man.Products)
            listed[kv.Value.File] = (kv.Key, kv.Value.Sha256, kv.Value.Size);
        foreach (var x in man.Extras)
            listed[x.File] = ("extra", x.Sha256, x.Size);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var name = Path.GetFileName(entry);
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
            {
                error = "reparse point in engine package: " + name;
                return false;
            }

            if (name.Equals("engine.json", StringComparison.OrdinalIgnoreCase) || name.Equals("src", StringComparison.OrdinalIgnoreCase))
                continue;
            if (listed.ContainsKey(name))
                continue;
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) &&
                listed.Keys.Any(k => string.Equals(k[..^4], name[..^4], StringComparison.OrdinalIgnoreCase)))
                continue;
            error = "unexpected file in engine package: " + name;
            return false;
        }

        foreach (var kv in listed)
        {
            var path = Path.Combine(folder, kv.Key);
            var data = ReadBytesCapped(path, MaxDllBytes);
            if (data is null)
            {
                error = "missing DLL: " + kv.Key;
                return false;
            }

            if (data.Length != kv.Value.size || Sha256Hex(data) != kv.Value.sha)
            {
                error = kv.Key + " size or sha256 does not match engine.json";
                return false;
            }

            if (!PeVerify(data, kv.Value.kind == "extra" ? null : "FlowstateEngine_Init", out var peErr))
            {
                error = kv.Key + ": " + peErr;
                return false;
            }
        }

        manifest = man;
        return true;
    }

    //---------------------------------------------------------------------
    // Scan, install, uninstall
    //---------------------------------------------------------------------
    public static string NormalizeModId(string modId) =>
        modId.ToLowerInvariant().Replace('.', '_');

    static string? FindHostModFolder(string installRoot, string engineId, Action<string>? log = null)
    {
        var at = engineId.IndexOf("__", StringComparison.Ordinal);
        if (at <= 0)
            return null;
        var prefix = engineId[..at];
        if (!SafePath.TryJoin(installRoot, "mods", out var mods) || !Directory.Exists(mods) || File.GetAttributes(mods).HasFlag(FileAttributes.ReparsePoint))
            return null;
        foreach (var dir in Directory.EnumerateDirectories(mods))
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                continue;
            var vdf = Path.Combine(dir, "mod.vdf");
            if (!ReadText(vdf, 1024 * 1024, out var text))
                continue;
            var m = System.Text.RegularExpressions.Regex.Match(text, "\"id\"\\s+\"([A-Za-z0-9._]{4,32})\"");
            if (!m.Success)
                continue;
            if (NormalizeModId(m.Groups[1].Value) == prefix)
                return Path.GetFileName(dir);
        }

        return null;
    }

    public static IReadOnlyList<EngineInstalledMod> Scan(string installRoot, Action<string>? log = null)
    {
        var list = new List<EngineInstalledMod>();
        var policy = ReadPolicy(installRoot);
        var quarantine = ReadQuarantine(installRoot);
        if (!SafePath.TryJoin(installRoot, "mods", out var mods) || !Directory.Exists(mods) || File.GetAttributes(mods).HasFlag(FileAttributes.ReparsePoint))
            return list;
        foreach (var modDir in Directory.EnumerateDirectories(mods))
        {
            if (File.GetAttributes(modDir).HasFlag(FileAttributes.ReparsePoint))
                continue;
            var eng = Path.Combine(modDir, "engine");
            if (!Directory.Exists(eng) || File.GetAttributes(eng).HasFlag(FileAttributes.ReparsePoint))
                continue;
            foreach (var pkg in Directory.EnumerateDirectories(eng))
            {
                if (File.GetAttributes(pkg).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var folder = Path.GetFileName(pkg);
                if (!ReadText(Path.Combine(pkg, "engine.json"), MaxManifestBytes, out var text) ||
                    !TryParseManifest(text, out var man, out _))
                {
                    list.Add(new EngineInstalledMod(Path.GetFileName(modDir), folder, string.Empty, pkg, new EngineManifest(), false, "changed", "engine.json is unreadable"));
                    log?.Invoke("engine mod " + folder + ": engine.json is unreadable; not loaded");
                    continue;
                }

                var state = "ok";
                var reason = string.Empty;
                var approved = true;
                foreach (var kv in man.Products)
                {
                    var data = ReadBytesCapped(Path.Combine(pkg, kv.Value.File), MaxDllBytes);
                    if (data is null || data.Length != kv.Value.Size || Sha256Hex(data) != kv.Value.Sha256)
                    {
                        state = "changed";
                        reason = kv.Value.File + " changed";
                        approved = false;
                        break;
                    }

                    if (!policy.Enabled ||
                        !IsApproved(policy, man.Id, man.Version, kv.Key, kv.Value.Sha256) ||
                        man.Extras.Any(x => !IsApproved(policy, man.Id, man.Version, kv.Key, x.Sha256)) ||
                        quarantine.Any(q => q.Id == man.Id && q.Product == kv.Key && q.Sha256 == kv.Value.Sha256))
                    {
                        state = "unapproved";
                        reason = "not approved";
                        approved = false;
                    }
                }

                foreach (var x in man.Extras)
                {
                    var data = ReadBytesCapped(Path.Combine(pkg, x.File), MaxDllBytes);
                    if (data is not null && data.Length == x.Size && Sha256Hex(data) == x.Sha256)
                        continue;
                    state = "changed";
                    reason = x.File + " changed";
                    approved = false;
                }

                if (state == "changed")
                    log?.Invoke("engine mod " + man.Id + "@" + man.Version + " file changed; not loaded until approved again");
                list.Add(new EngineInstalledMod(Path.GetFileName(modDir), man.Id, man.Version, pkg, man, approved, state, reason));
            }
        }

        return list;
    }

    public static string? Uninstall(string installRoot, string id, Action<string>? log = null)
    {
        if (!IsEngineId(id))
            return "bad id";
        RemoveApproval(installRoot, id, log);
        var quarantine = ReadQuarantine(installRoot);
        if (quarantine.RemoveAll(q => q.Id == id) > 0)
            WriteQuarantine(installRoot, quarantine, log);
        if (SafePath.TryJoin(installRoot, "mods", out var mods) && Directory.Exists(mods) &&
            !File.GetAttributes(mods).HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var modDir in Directory.EnumerateDirectories(mods))
            {
                if (File.GetAttributes(modDir).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var pkg = Path.Combine(modDir, "engine", id);
                if (!Directory.Exists(pkg))
                    continue;
                if (File.GetAttributes(pkg).HasFlag(FileAttributes.ReparsePoint))
                    return "engine mod directory is a reparse point";
                foreach (var entry in Directory.EnumerateFileSystemEntries(pkg, "*", new EnumerationOptions
                         {
                             RecurseSubdirectories = true,
                             AttributesToSkip = 0,
                         }))
                {
                    if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                        return "engine mod tree contains a reparse point";
                }

                Directory.Delete(pkg, recursive: true);
                log?.Invoke("uninstalled engine mod " + id);
            }
        }

        return null;
    }

    public static string? InstallFromFile(string installRoot, string zipPath, string date, Action<string>? log = null)
    {
        var policy = ReadPolicy(installRoot);
        if (!policy.Enabled)
            return "engine mods are off in settings";
        return InstallFromZip(installRoot, zipPath, date, null, log);
    }

    public static async Task<string?> InstallReviewedAsync(
        string installRoot, CuratedPlugin plugin, HttpMessageHandler? handler, CancellationToken cancel, string date, Action<string>? log = null)
    {
        if (plugin.Tier != "engine")
            return "not an engine mod";
        if (!EngineMods.IsEngineId(plugin.Id))
            return "bad id";
        var policy = ReadPolicy(installRoot);
        if (!policy.Enabled)
            return "engine mods are off in settings";
        if (!PluginStatement.IsArtifactUrl(plugin.ArtifactUrl, plugin.ArtifactSha256))
            return "bad_url";
        var tmp = Path.Combine(Path.GetTempPath(), "r5f-engine-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null)
            {
                Timeout = TimeSpan.FromSeconds(60),
            };
            using var resp = await http.GetAsync(plugin.ArtifactUrl, cancel).ConfigureAwait(false);
            if ((int)resp.StatusCode != 200)
                return "http";
            var bytes = await resp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            if (bytes.Length != plugin.ArtifactSize || Sha256Hex(bytes) != plugin.ArtifactSha256)
                return "hash_mismatch";
            await File.WriteAllBytesAsync(tmp, bytes, cancel).ConfigureAwait(false);
            var expected = plugin.EngineProducts.Count > 0
                ? plugin.EngineProducts.ToDictionary(p => p.Product, p => (p.Sha256, p.Size))
                : null;
            return InstallFromZip(installRoot, tmp, date, expected, log, plugin.Id);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return "network";
        }
        finally
        {
            TryDeleteFile(tmp);
        }
    }

    static string? InstallFromZip(string installRoot, string zipPath, string date,
        IReadOnlyDictionary<string, (string sha, long size)>? expectProducts, Action<string>? log, string? expectId = null)
    {
        if (!File.Exists(zipPath))
            return "file is missing";
        var tempRoot = Path.Combine(installRoot, ".r5f", "engine_stage", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.Entries.Count > 4096)
                return "too many entries";
            string? id = null;
            long total = 0;
            foreach (var e in zip.Entries)
            {
                if (string.IsNullOrEmpty(e.Name))
                    continue;
                var rel = e.FullName.Replace('\\', '/');
                if (rel.Contains("..", StringComparison.Ordinal) || rel.StartsWith('/'))
                    return "bad path";
                if (!SafePath.TryJoin(tempRoot, rel, out _))
                    return "bad path";
                var parts = rel.Split('/');
                var idx = parts.Length >= 3 && parts[0] == "engine" ? 1 : 0;
                if (parts.Length < idx + 2)
                    return "zip must hold engine/<id>/...";
                var pkgId = parts[idx];
                if (!IsEngineId(pkgId))
                    return "bad engine id";
                if (id is null)
                    id = pkgId;
                else if (id != pkgId)
                    return "zip holds more than one engine mod";
                if (parts.Length == idx + 1)
                    continue;
                var tail = string.Join('/', parts.Skip(idx + 1));
                if (tail.Equals("engine.json", StringComparison.OrdinalIgnoreCase) ||
                    tail.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                    (tail.StartsWith("src/", StringComparison.Ordinal)))
                {
                    // allowed below
                }
                else if (IsDllName(tail) || tail.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    // checked by the package verifier
                }
                else
                    return "unexpected file in package: " + tail;
                total += e.Length;
                if (total > 256L * 1024 * 1024)
                    return "package too large";
            }

            if (id is null)
                return "no engine mod in zip";
            if (expectId is not null && id != expectId)
                return "package id does not match the statement";
            foreach (var e in zip.Entries)
            {
                if (string.IsNullOrEmpty(e.Name))
                    continue;
                var rel = e.FullName.Replace('\\', '/');
                var parts = rel.Split('/');
                var idx = parts.Length >= 3 && parts[0] == "engine" ? 1 : 0;
                var tail = string.Join('/', parts.Skip(idx + 1));
                if (!SafePath.TryJoin(tempRoot, id + "/" + tail, out var dest))
                    return "bad path";
                var dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                using var input = e.Open();
                using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
                var buf = new byte[81920];
                var head = new byte[4];
                var headLen = 0;
                int n;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    if (headLen < 4)
                    {
                        var take = Math.Min(4 - headLen, n);
                        Array.Copy(buf, 0, head, headLen, take);
                        headLen += take;
                        if (headLen >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z' && !tail.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            return "archive contains a renamed executable: " + tail;
                    }

                    output.Write(buf, 0, n);
                }
            }

            var pkgFolder = Path.Combine(tempRoot, id);
            if (!TryVerifyPackage(pkgFolder, id, out var man, out var err))
                return err;
            if (man is null)
                return "bad package";
            if (expectProducts is not null)
            {
                if (expectProducts.Count != man.Products.Count)
                    return "product hash does not match the statement";
                foreach (var kv in man.Products)
                {
                    if (!expectProducts.TryGetValue(kv.Key, out var exp) || exp.sha != kv.Value.Sha256 || exp.size != kv.Value.Size)
                        return "product hash does not match the statement";
                }
            }

            var hostFolder = FindHostModFolder(installRoot, id, log);
            if (hostFolder is null)
                return "the mod this engine mod belongs to is not installed";
            if (!SafePath.TryJoin(installRoot, "mods/" + hostFolder + "/engine", out var engineDir))
                return "bad path";
            Directory.CreateDirectory(engineDir);
            if (File.GetAttributes(engineDir).HasFlag(FileAttributes.ReparsePoint))
                return "engine directory is a reparse point";
            if (!SafePath.TryJoin(engineDir, id, out var destDir))
                return "bad path";
            if (Directory.Exists(destDir))
            {
                var errDel = Uninstall(installRoot, id, log);
                if (errDel is not null)
                    return errDel;
            }

            CopyDirectory(pkgFolder, destDir);
            if (!ApproveManifest(installRoot, man, date, log))
                return "the approval could not be saved";
            log?.Invoke("installed engine mod " + man.Id + "@" + man.Version);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return "io: " + ex.Message;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
