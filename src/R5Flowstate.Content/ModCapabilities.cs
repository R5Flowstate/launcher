using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using R5Flowstate.Contracts;

namespace R5Flowstate.Content;

/// <summary>Hosts a mod may contact, from mod.vdf HttpHosts.</summary>
public static class ModHttpHosts
{
    public const int MaxHosts = 8;

    static readonly Regex s_host = new(@"^[a-z0-9.-]{1,64}\z", RegexOptions.CultureInvariant);

    public static bool IsHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || !s_host.IsMatch(host))
            return false;
        if (host[0] == '.' || host[^1] == '.')
            return false;
        if (host.Contains("..", StringComparison.Ordinal))
            return false;
        if (string.Equals(host, "localhost", StringComparison.Ordinal) ||
            string.Equals(host, "local", StringComparison.Ordinal) ||
            host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal))
            return false;
        if (host.All(c => char.IsAsciiDigit(c) || c == '.'))
            return false;
        return !IPAddress.TryParse(host, out _);
    }
}

/// <summary>What a mod can change on an install. Pure data, filled from mod.vdf and the folder tree.</summary>
public sealed class ModCapabilities
{
    const int MaxVdfNodes = 20000;
    const int MaxFilesCounted = 20000;
    const int MaxWeaponPatchFiles = 16;
    const int MaxWeaponPatchWeapons = 32;
    const int MaxWeaponPatchBytes = 1024 * 1024;

    static readonly Regex s_weapon = new(@"^mp_weapon_[a-z0-9_]{1,53}\z", RegexOptions.CultureInvariant);
    static readonly JsonSerializerOptions s_json = new();

    [JsonPropertyName("replaces")]
    public IReadOnlyList<string> Replaces { get; init; } = Array.Empty<string>();

    [JsonPropertyName("weapon_patches")]
    public IReadOnlyList<string> WeaponPatches { get; init; } = Array.Empty<string>();

    [JsonPropertyName("plugins")]
    public IReadOnlyList<string> Plugins { get; init; } = Array.Empty<string>();

    [JsonPropertyName("scripts")]
    public int Scripts { get; init; }

    [JsonPropertyName("wraps")]
    public int Wraps { get; init; }

    [JsonPropertyName("paks")]
    public int Paks { get; init; }

    [JsonPropertyName("maps")]
    public int Maps { get; init; }

    [JsonPropertyName("http_hosts")]
    public IReadOnlyList<string> HttpHosts { get; init; } = Array.Empty<string>();

    public string ToJson() => JsonSerializer.Serialize(this, s_json);

    public static ModCapabilities Analyze(string modDir)
    {
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
            return new ModCapabilities();
        var text = string.Empty;
        if (SafePath.TryJoin(modDir, ModsStore.ModSettingsFileName, out var vdfPath) && File.Exists(vdfPath))
        {
            try
            {
                text = ModsStore.ReadModSettingsText(vdfPath) ?? string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                text = string.Empty;
            }
        }

        var doc = ModVdf.Parse(text);
        return Analyze(modDir, doc.Get("id") ?? string.Empty, text);
    }

    public static ModCapabilities Analyze(string modDir, string id, string vdfText)
    {
        var root = ParseVdf(vdfText ?? string.Empty);
        var replaces = new List<string>();

        foreach (var entry in BlockEntries(root, "DatatableOverrides"))
            replaces.Add("datatable:" + entry.ToLowerInvariant());

        foreach (var entry in BlockEntries(root, "LocalizationOverrides"))
        {
            var token = entry.StartsWith('#') ? entry[1..] : entry;
            if (token.Length > 0)
                replaces.Add("localization:" + token);
        }

        var overrides = FindBlock(root, "Overrides");
        if (overrides is not null)
        {
            foreach (var section in overrides.Children)
            {
                if (!section.IsBlock)
                    continue;
                var prefix = section.Name.ToLowerInvariant() switch
                {
                    "models" => "model",
                    "sounds" => "sound",
                    "settings" => "settings",
                    _ => null,
                };
                if (prefix is null)
                    continue;
                foreach (var entry in section.Children)
                {
                    if (entry.Value is not null)
                        replaces.Add(prefix + ":" + entry.Name);
                }
            }
        }

        var wrapsBlock = FindBlock(root, "ScriptWraps");
        var wraps = wrapsBlock?.Children.Count ?? 0;

        var mapsBlock = FindBlock(root, "Maps");
        var maps = mapsBlock?.Children.Count ?? 0;

        var httpHosts = new List<string>();
        var httpBlock = FindBlock(root, "HttpHosts");
        if (httpBlock is not null)
        {
            foreach (var entry in httpBlock.Children)
            {
                if (httpHosts.Count >= ModHttpHosts.MaxHosts)
                    break;
                if (!ModHttpHosts.IsHost(entry.Name))
                    continue;
                if (!httpHosts.Contains(entry.Name, StringComparer.Ordinal))
                    httpHosts.Add(entry.Name);
            }
        }

        var namespaceName = !string.IsNullOrEmpty(id) && ModId.IsValid(id) ? ModOwnership.Namespace(id) : string.Empty;
        var weaponPatches = ReadWeaponPatches(modDir, namespaceName);

        var plugins = SafePath.TryJoin(modDir, "engine", out var engineDir) && Directory.Exists(engineDir)
            ? Directory.EnumerateDirectories(engineDir).Select(d => Path.GetFileName(d)).OrderBy(d => d, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        var scripts = SafePath.TryJoin(modDir, "scripts", out var scriptsDir) ? CountFiles(scriptsDir) : 0;
        var paks = SafePath.TryJoin(modDir, "paks", out var paksDir) ? CountFiles(paksDir) : 0;

        return new ModCapabilities
        {
            Replaces = replaces,
            WeaponPatches = weaponPatches,
            Plugins = plugins,
            Scripts = scripts,
            Wraps = wraps,
            Paks = paks,
            Maps = maps,
            HttpHosts = httpHosts,
        };
    }

    static IReadOnlyList<string> ReadWeaponPatches(string modDir, string namespaceName)
    {
        var result = new List<string>();
        if (namespaceName.Length == 0 ||
            !SafePath.TryJoin(modDir, "weapon_patches", out var dir) ||
            !Directory.Exists(dir) || IsReparse(dir))
            return result;

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.vdf")
                .Where(f => !IsReparse(f))
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
                .Take(MaxWeaponPatchFiles)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith(namespaceName + "__", StringComparison.OrdinalIgnoreCase))
                continue;
            var files2 = ParseVdf(ReadTextCapped(file, MaxWeaponPatchBytes));
            foreach (var weapon in files2)
            {
                if (!weapon.IsBlock || !s_weapon.IsMatch(weapon.Name))
                    continue;
                if (result.Contains(weapon.Name, StringComparer.Ordinal))
                    continue;
                result.Add(weapon.Name);
                if (result.Count >= MaxWeaponPatchWeapons)
                    return result;
            }
        }

        return result;
    }

    static string ReadTextCapped(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > maxBytes || IsReparse(path))
                return string.Empty;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[info.Length];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0)
                    break;
                read += n;
            }

            return Encoding.UTF8.GetString(buf, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    static int CountFiles(string dir)
    {
        if (!Directory.Exists(dir) || IsReparse(dir))
            return 0;
        var count = 0;
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0 && count < MaxFilesCounted)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    if (!IsReparse(file))
                        count++;
                    if (count >= MaxFilesCounted)
                        return count;
                }

                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (!IsReparse(sub))
                        pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable subtrees.
            }
        }

        return count;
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

    static IEnumerable<string> BlockEntries(List<KvNode> root, string blockName)
    {
        var block = FindBlock(root, blockName);
        if (block is null)
            yield break;
        foreach (var child in block.Children)
            yield return child.Name;
    }

    static KvNode? FindBlock(List<KvNode> nodes, string name)
    {
        foreach (var node in nodes)
        {
            if (node.IsBlock && string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase))
                return node;
        }

        return null;
    }

    // Bounded KeyValues reader that keeps nested blocks (ModVdf drops them).
    static List<KvNode> ParseVdf(string text)
    {
        var result = new List<KvNode>();
        if (string.IsNullOrWhiteSpace(text))
            return result;
        try
        {
            var scanner = new KvScanner(text);
            if (!scanner.TryReadQuoted(out var rootKey) || rootKey.Length == 0)
                return result;
            if (!scanner.TryReadChar('{'))
                return result;
            ReadBody(scanner, result, 0);
        }
        catch (InvalidOperationException)
        {
            return new List<KvNode>();
        }

        return result;
    }

    static void ReadBody(KvScanner scanner, List<KvNode> into, int depth)
    {
        if (depth > 6)
            throw new InvalidOperationException("vdf nesting");
        while (true)
        {
            scanner.SkipWsAndComments();
            if (scanner.TryReadChar('}'))
                return;
            if (scanner.AtEnd)
                return;
            if (!scanner.TryReadQuoted(out var key) || key.Length == 0)
                return;
            scanner.SkipWsAndComments();
            if (scanner.TryReadChar('{'))
            {
                var node = new KvNode { Name = key };
                into.Add(node);
                if (into.Count > MaxVdfNodes)
                    throw new InvalidOperationException("vdf nodes");
                ReadBody(scanner, node.Children, depth + 1);
                continue;
            }

            if (!scanner.TryReadQuoted(out var value))
                return;
            into.Add(new KvNode { Name = key, Value = value });
            if (into.Count > MaxVdfNodes)
                throw new InvalidOperationException("vdf nodes");
        }
    }

    sealed class KvNode
    {
        public string Name { get; init; } = string.Empty;
        public string? Value { get; init; }
        public List<KvNode> Children { get; } = new();
        public bool IsBlock => Value is null;
    }

    sealed class KvScanner
    {
        readonly string _text;
        int _i;

        public KvScanner(string text)
        {
            _text = text;
            if (_text.Length > 0 && _text[0] == '\uFEFF')
                _i = 1;
        }

        public bool AtEnd => _i >= _text.Length;

        public void SkipWsAndComments()
        {
            while (_i < _text.Length)
            {
                var c = _text[_i];
                if (c is ' ' or '\t' or '\r' or '\n')
                {
                    _i++;
                    continue;
                }

                if (c == '/' && _i + 1 < _text.Length && _text[_i + 1] == '/')
                {
                    _i += 2;
                    while (_i < _text.Length && _text[_i] != '\n')
                        _i++;
                    continue;
                }

                break;
            }
        }

        public bool TryReadChar(char expected)
        {
            SkipWsAndComments();
            if (_i >= _text.Length || _text[_i] != expected)
                return false;
            _i++;
            return true;
        }

        public bool TryReadQuoted(out string value)
        {
            SkipWsAndComments();
            value = string.Empty;
            if (_i >= _text.Length || _text[_i] != '"')
                return false;
            _i++;
            var sb = new StringBuilder();
            while (_i < _text.Length)
            {
                var c = _text[_i++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }

                if (c == '\\' && _i < _text.Length)
                {
                    sb.Append(_text[_i++]);
                    continue;
                }

                sb.Append(c);
            }

            return false;
        }
    }
}
