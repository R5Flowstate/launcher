using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R5Flowstate.Content;
using R5Flowstate.Contracts;
using Xunit;

namespace R5Flowstate.ModToolTests;

public sealed class CommunityTests : IDisposable
{
    readonly string _root;

    public CommunityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "r5f-community-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "r5apex.exe"), Array.Empty<byte>());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* scratch */ }
    }

    static string Sha(char c) => new(c, 64);

    static string Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    static ModPackage Pkg(string owner, string name, string version, long size) => new()
    {
        FullName = owner + "-" + name,
        Owner = owner,
        Name = name,
        Description = "d",
        Versions = new[]
        {
            new ModPackageVersion
            {
                VersionNumber = version,
                DownloadUrl = CuratedCatalog.CanonicalDownloadUrl(owner, name, version),
                FileSize = size,
            },
        },
    };

    static ModInstaller InstallerFor(byte[] zip) =>
        new(new ThunderstoreClient(null, new FixedHandler(zip)));

    static byte[] PluginWasm(string text = "v1")
    {
        var body = Encoding.UTF8.GetBytes(text);
        var bytes = new byte[4 + body.Length];
        bytes[0] = 0x00;
        bytes[1] = 0x61;
        bytes[2] = 0x73;
        bytes[3] = 0x6D;
        Array.Copy(body, 0, bytes, 4, body.Length);
        return bytes;
    }

    static byte[] ModZip(string owner, string name, string version, params (string Path, byte[] Bytes)[] extra)
    {
        var ns = (owner + "_" + name).ToLowerInvariant();
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "mod.vdf",
                "\"" + name + "\"\n{\n\t\"id\" \"" + owner + "." + name + "\"\n\t\"name\" \"" + name +
                "\"\n\t\"version\" \"" + version + "\"\n}\n");
            Add(zip, "manifest.json",
                "{\"name\":\"" + name + "\",\"version_number\":\"" + version + "\",\"description\":\"d\",\"dependencies\":[]}");
            AddText(zip, "scripts/vscripts/" + ns + "__main.nut", "void function " + ns + "__Init()\n{\n}\n");
            foreach (var (path, bytes) in extra)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
                using var s = entry.Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    static void Add(ZipArchive zip, string path, string text)
    {
        var e = zip.CreateEntry(path, CompressionLevel.Fastest);
        using var s = e.Open();
        var b = Encoding.UTF8.GetBytes(text);
        s.Write(b, 0, b.Length);
    }

    static void AddText(ZipArchive zip, string path, string text) => Add(zip, path, text);

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task CommunityInstall_RefusedWhenToggleOff()
    {
        var zip = ModZip("Ann", "A", "1.0.0");
        var pkg = Pkg("Ann", "A", "1.0.0", zip.Length);
        var ex = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallAsync(InstallerFor(zip), _root, pkg, null, allowCommunityMods: false,
                curated: null, confirm: _ => true));
        Assert.Equal("community_disabled", ex.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.False(File.Exists(Path.Combine(_root, ".r5f", "community.json")));
    }

    [Fact]
    public async Task CommunityInstall_WithToggleOn_RecordsCommunityJson_NotVerified()
    {
        var zip = ModZip("Ann", "A", "1.0.0");
        var pkg = Pkg("Ann", "A", "1.0.0", zip.Length);
        ModCapabilities? shown = null;
        var result = await CommunityInstalls.InstallAsync(InstallerFor(zip), _root, pkg, null,
            allowCommunityMods: true, curated: null, confirm: cap => { shown = cap; return true; });

        Assert.NotNull(shown);
        Assert.True(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.Equal("Ann.A", result.Mod.Id);

        var records = CommunityInstalls.Read(_root);
        var rec = Assert.Single(records);
        Assert.Equal("Ann-A-1.0.0", rec.Pin);
        Assert.Equal(Hex(zip), rec.Sha256);
        Assert.Matches("^[0-9a-f]{64}$", rec.Tree);

        var json = File.ReadAllText(Path.Combine(_root, ".r5f", "community.json"));
        Assert.Contains("\"v\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"installs\":[{\"pin\":\"Ann-A-1.0.0\",\"sha256\":\"" + Hex(zip) + "\",\"tree\":\"" + rec.Tree + "\"}]",
            json, StringComparison.Ordinal);

        var curated = new CuratedList(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "d", new[]
                {
                    new CuratedVersion("1.0.0", Hex(zip), zip.Length,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), DateTimeOffset.UtcNow, false,
                        Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        var recordsVerified = VerifiedInstalls.Read(_root);
        var mod = ModsStore.Discover(_root).Single();
        Assert.False(VerifiedInstalls.IsVerified(_root, mod, recordsVerified, curated));
        Assert.False(File.Exists(Path.Combine(_root, ".r5f", "verified.json")));
    }

    [Fact]
    public async Task CommunityInstall_RefusedWhenPinRevokedByCuratedList()
    {
        var zip = ModZip("Ann", "A", "1.0.0");
        var pkg = Pkg("Ann", "A", "1.0.0", zip.Length);
        var curated = new CuratedList(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1),
            Array.Empty<CuratedPackage>(),
            new[] { new CuratedRevoked("Ann-A", "1.0.0", "unsafe") });
        var ex = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallAsync(InstallerFor(zip), _root, pkg, null, allowCommunityMods: true,
                curated: curated, confirm: _ => true));
        Assert.Equal("revoked", ex.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.False(File.Exists(Path.Combine(_root, ".r5f", "community.json")));
    }

    [Fact]
    public void ModCapabilities_ParsesFixtureModVdf()
    {
        var modDir = Path.Combine(_root, "fixture");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(Path.Combine(modDir, "scripts", "vscripts"));
        Directory.CreateDirectory(Path.Combine(modDir, "paks", "Win64"));
        Directory.CreateDirectory(Path.Combine(modDir, "weapon_patches"));
        Directory.CreateDirectory(Path.Combine(modDir, "plugins", "ann_fixture__filter"));

        File.WriteAllText(Path.Combine(modDir, "mod.vdf"),
            "\"mod\"\n{\n" +
            "\t\"id\" \"Ann.Fixture\"\n" +
            "\t\"name\" \"Fixture\"\n" +
            "\t\"version\" \"1.0.0\"\n" +
            "\t\"DatatableOverrides\"\n\t{\n\t\t\"survival_loot\" \"1\"\n\t}\n" +
            "\t\"LocalizationOverrides\"\n\t{\n\t\t\"WPN_R99\" \"1\"\n\t}\n" +
            "\t\"Overrides\"\n\t{\n" +
            "\t\t\"models\"\n\t\t{\n\t\t\t\"mdl/stock/gun.rmdl\" \"ann_fixture/gun.rmdl\"\n\t\t}\n" +
            "\t\t\"sounds\"\n\t\t{\n\t\t\t\"Weapon.R97.Fire\" \"ann_fixture__fire\"\n\t\t}\n" +
            "\t\t\"settings\"\n\t\t{\n\t\t\t\"settings/stock/s.json\" \"settings/ann_fixture/s.json\"\n\t\t}\n" +
            "\t}\n" +
            "\t\"ScriptWraps\"\n\t{\n" +
            "\t\t\"CodeCallback_DamagePlayerOrNPC\"\n\t\t{\n\t\t\t\"Function\" \"Ann_Fixture__Damage\"\n\t\t\t\"VM\" \"SERVER\"\n\t\t}\n" +
            "\t\t\"Obituary_Print_PlayerDeath\"\n\t\t{\n\t\t\t\"Function\" \"Ann_Fixture__Death\"\n\t\t\t\"VM\" \"CLIENT\"\n\t\t}\n" +
            "\t}\n" +
            "\t\"Maps\"\n\t{\n\t\t\"mp_ann_fixture__arena\" \"1\"\n\t}\n" +
            "\t\"HttpHosts\"\n\t{\n\t\t\"api.example.com\" \"1\"\n\t\t\"localhost\" \"1\"\n\t\t\"127.0.0.1\" \"1\"\n\t}\n" +
            "}\n");
        File.WriteAllText(Path.Combine(modDir, "scripts", "vscripts", "scripts.rson"), "When: \"SERVER\"\nScripts:\n[\n]\n");
        File.WriteAllText(Path.Combine(modDir, "scripts", "vscripts", "a.nut"), "// a\n");
        File.WriteAllText(Path.Combine(modDir, "scripts", "vscripts", "b.nut"), "// b\n");
        File.WriteAllBytes(Path.Combine(modDir, "paks", "Win64", "ann_fixture__x.rpak"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(modDir, "weapon_patches", "ann_fixture__patch.vdf"),
            "\"Weapons\"\n{\n\t\"mp_weapon_r97\"\n\t{\n\t\t\"damage\" \"set:12\"\n\t}\n" +
            "\t\"mp_weapon_r301\"\n\t{\n\t\t\"damage\" \"add:1\"\n\t}\n}\n");
        File.WriteAllBytes(Path.Combine(modDir, "plugins", "ann_fixture__filter", "plugin.json"),
            Utf8("{\"id\":\"ann_fixture__filter\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\",\"events\"]}"));
        File.WriteAllBytes(Path.Combine(modDir, "plugins", "ann_fixture__filter", "plugin.wasm"), PluginWasm());

        var cap = ModCapabilities.Analyze(modDir);

        Assert.Equal(new[]
        {
            "datatable:survival_loot",
            "localization:WPN_R99",
            "model:mdl/stock/gun.rmdl",
            "sound:Weapon.R97.Fire",
            "settings:settings/stock/s.json",
        }, cap.Replaces);
        Assert.Equal(new[] { "mp_weapon_r97", "mp_weapon_r301" }, cap.WeaponPatches);
        var plugin = Assert.Single(cap.Plugins);
        Assert.Equal("ann_fixture__filter", plugin.Id);
        Assert.Equal("1.2.3", plugin.Version);
        Assert.Equal("wasm", plugin.Tier);
        Assert.Equal("both", plugin.Realm);
        Assert.Equal(new[] { "log", "events" }, plugin.Caps);
        Assert.Empty(plugin.Hosts);
        Assert.Equal(3, cap.Scripts);
        Assert.Equal(2, cap.Wraps);
        Assert.Equal(1, cap.Paks);
        Assert.Equal(1, cap.Maps);
        Assert.Equal(new[] { "api.example.com" }, cap.HttpHosts);

        using var doc = JsonDocument.Parse(cap.ToJson());
        var root = doc.RootElement;
        Assert.Equal(5, root.GetProperty("replaces").GetArrayLength());
        Assert.Equal(2, root.GetProperty("weapon_patches").GetArrayLength());
        Assert.Equal("ann_fixture__filter", root.GetProperty("plugins")[0].GetProperty("id").GetString());
        Assert.Equal("log", root.GetProperty("plugins")[0].GetProperty("caps")[0].GetString());
        Assert.Equal(0, root.GetProperty("plugins")[0].GetProperty("hosts").GetArrayLength());
        Assert.Equal(3, root.GetProperty("scripts").GetInt32());
        Assert.Equal(2, root.GetProperty("wraps").GetInt32());
        Assert.Equal(1, root.GetProperty("paks").GetInt32());
        Assert.Equal(1, root.GetProperty("maps").GetInt32());
        Assert.Equal("api.example.com", root.GetProperty("http_hosts")[0].GetString());
    }

    [Fact]
    public async Task CommunityPlugin_InstallWritesCommunityJsonAndEnabled_AndUninstallCleansUp()
    {
        var pluginId = "ann_a__filter";
        var wasm = PluginWasm("plugin-body");
        var zip = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\",\"events\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm));
        var pkg = Pkg("Ann", "A", "1.0.0", zip.Length);
        var result = await CommunityInstalls.InstallAsync(InstallerFor(zip), _root, pkg, null,
            allowCommunityMods: true, curated: null, confirm: _ => true);

        var rec = Assert.Single(result.Plugins);
        Assert.Equal(pluginId, rec.Id);
        Assert.Equal("1.2.3", rec.Version);
        Assert.Equal(Hex(wasm), rec.Sha256);

        var pluginDir = Path.Combine(_root, "platform", "plugins", pluginId, "1.2.3");
        Assert.True(File.Exists(Path.Combine(pluginDir, "plugin.wasm")));
        Assert.True(File.Exists(Path.Combine(pluginDir, "plugin.json")));
        Assert.Equal(wasm, File.ReadAllBytes(Path.Combine(pluginDir, "plugin.wasm")));

        var communityJson = File.ReadAllText(Path.Combine(_root, "platform", "plugins", "community.json"));
        Assert.Equal(
            "{\"v\":1,\"plugins\":[{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"sha256\":\"" + Hex(wasm) +
            "\",\"caps\":[\"log\",\"events\"],\"hosts\":[]}]}",
            communityJson);
        var enabled = File.ReadAllText(Path.Combine(_root, "platform", "plugins", "enabled.json"));
        Assert.Equal("{\"v\":1,\"enabled\":[\"" + pluginId + "@1.2.3\"]}", enabled);

        var scanned = PluginInstaller.Scan(_root);
        Assert.Contains(scanned, f => f.Id == pluginId && f.Version == "1.2.3" && f.Tier == "wasm");

        CommunityInstalls.DetachModPlugins(_root, "Ann-A");
        ModsStore.Uninstall(_root, "Ann-A");
        CommunityInstalls.RemoveInstallRecords(_root, "Ann-A");
        Assert.False(Directory.Exists(pluginDir));
        Assert.Empty(CommunityPlugins.Read(_root));
        Assert.Empty(PluginEnablement.Read(_root));
        Assert.Empty(CommunityInstalls.Read(_root));
    }

    [Fact]
    public async Task CommunityPlugin_NativeTierIsRefused()
    {
        var pluginId = "ann_a__native";
        var zip = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.0.0\",\"tier\":\"native\",\"realm\":\"server\",\"api\":1,\"caps\":[\"log\"]}")));
        var pkg = Pkg("Ann", "A", "1.0.0", zip.Length);
        var ex = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallAsync(InstallerFor(zip), _root, pkg, null, allowCommunityMods: true,
                curated: null, confirm: _ => true));
        Assert.Equal("native_plugin", ex.Code);
        Assert.True(Directory.Exists(Path.Combine(_root, "mods")));
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.False(File.Exists(Path.Combine(_root, "platform", "plugins", "community.json")));
        Assert.False(File.Exists(Path.Combine(_root, "platform", "plugins", "enabled.json")));
        Assert.Empty(Directory.Exists(Path.Combine(_root, ".r5f", "staged"))
            ? Directory.EnumerateFileSystemEntries(Path.Combine(_root, ".r5f", "staged"))
            : Array.Empty<string>());
    }

    [Fact]
    public void Reconcile_KeepsCommunityPins_CuratedRevocationStillRemoves()
    {
        var pluginId = "ann_a__filter";
        CommunityPlugins.Upsert(_root, new CommunityPluginRecord(pluginId, "1.2.3", Sha('a'),
            new[] { "log" }, Array.Empty<string>()));
        PluginEnablement.Write(_root, new[] { pluginId + "@1.2.3" });

        var now = DateTimeOffset.UtcNow;
        var empty = new CuratedList(1, now, now.AddDays(1), Array.Empty<CuratedPackage>(), Array.Empty<CuratedRevoked>());
        Assert.Empty(PluginEnablement.Reconcile(_root, empty));
        Assert.Equal(new[] { pluginId + "@1.2.3" }, PluginEnablement.Read(_root));

        var revoking = new CuratedList(2, now, now.AddDays(1), Array.Empty<CuratedPackage>(), Array.Empty<CuratedRevoked>(),
            null, new[] { new CuratedPluginRevoked(pluginId, "1.2.3", "pulled") });
        Assert.Equal(new[] { pluginId + "@1.2.3" }, PluginEnablement.Reconcile(_root, revoking));
        Assert.Empty(PluginEnablement.Read(_root));
    }

    [Fact]
    public void ToPackages_AddsCommunityFromListing_KeepsCuratedVersions()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var curated = new CuratedList(1, now, now.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "curated", new[]
                {
                    new CuratedVersion("1.0.0", Sha('a'), 10,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), now, false, Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        IReadOnlyList<ModPackage> listing = new[]
        {
            new ModPackage
            {
                FullName = "Ann-A",
                Owner = "Ann",
                Name = "A",
                Versions = new[]
                {
                    new ModPackageVersion
                    {
                        VersionNumber = "9.9.9",
                        DownloadUrl = "https://evil.example/x",
                        FileSize = 99,
                    },
                },
            },
            new ModPackage
            {
                FullName = "Bob-B",
                Owner = "Bob",
                Name = "B",
                Description = "community",
                Versions = new[]
                {
                    new ModPackageVersion
                    {
                        VersionNumber = "2.0.0",
                        DownloadUrl = "https://evil.example/y",
                        FileSize = 42,
                        Dependencies = new[] { "Ann-A-1.0.0", "bad dep" },
                    },
                },
            },
        };

        var packages = CuratedCatalog.ToPackages(curated, listing);
        Assert.Equal(2, packages.Count);
        var ann = packages.Single(p => p.FullName == "Ann-A");
        Assert.Equal("1.0.0", Assert.Single(ann.Versions).VersionNumber);
        var bob = packages.Single(p => p.FullName == "Bob-B");
        var bv = Assert.Single(bob.Versions);
        Assert.Equal("2.0.0", bv.VersionNumber);
        Assert.Equal(CuratedCatalog.CanonicalDownloadUrl("Bob", "B", "2.0.0"), bv.DownloadUrl);
        Assert.Equal(new[] { "Ann-A-1.0.0" }, bv.Dependencies);

        var curatedOnly = CuratedCatalog.ToPackages(curated);
        Assert.Single(curatedOnly);
    }

    [Fact]
    public void ToPackages_CommunityLane_IsS21Only()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var curated = new CuratedList(1, now, now.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "curated", new[]
                {
                    new CuratedVersion("1.0.0", Sha('a'), 10,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), now, false, Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        IReadOnlyList<ModPackage> listing = new[]
        {
            new ModPackage
            {
                FullName = "Bob-B",
                Owner = "Bob",
                Name = "B",
                Versions = new[] { new ModPackageVersion { VersionNumber = "2.0.0", DownloadUrl = "https://evil.example/y", FileSize = 42 } },
            },
        };

        // Untagged uploads predate the season tag: visible on S21, hidden on S30.
        Assert.Equal(2, CuratedCatalog.ToPackages(curated, listing).Count);
        Assert.Equal(2, CuratedCatalog.ToPackages(curated, listing, GameBuild.S21).Count);
        var s30 = CuratedCatalog.ToPackages(curated, listing, GameBuild.S30);
        Assert.Equal("Ann-A", Assert.Single(s30).FullName);
    }

    [Fact]
    public void ToPackages_CommunityLane_TagRule()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var curated = new CuratedList(1, now, now.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "curated", new[]
                {
                    new CuratedVersion("1.0.0", Sha('a'), 10,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), now, false, Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        static ModPackage Pkg(string owner, string name, string version, string description) => new()
        {
            FullName = owner + "-" + name,
            Owner = owner,
            Name = name,
            Versions = new[]
            {
                new ModPackageVersion
                {
                    VersionNumber = version,
                    DownloadUrl = "https://evil.example/x",
                    FileSize = 10,
                    Description = description,
                },
            },
        };

        var listing = new[]
        {
            Pkg("Bob", "B", "1.0.0", "no tag"),
            Pkg("Carol", "C", "1.0.0", "runs on [s30]"),
            Pkg("Dave", "D", "1.0.0", "[S30] and [S21]"),
            Pkg("Eve", "E", "1.0.0", "[S21] only"),
            new ModPackage
            {
                FullName = "Frank-F",
                Owner = "Frank",
                Name = "F",
                Versions = new[]
                {
                    new ModPackageVersion { VersionNumber = "1.0.0", Description = "[S21]" },
                    new ModPackageVersion { VersionNumber = "3.0.0", Description = "[S30]" },
                },
            },
        };

        var s21 = CuratedCatalog.ToPackages(curated, listing, GameBuild.S21).Select(p => p.FullName).ToList();
        Assert.Contains("Ann-A", s21);
        Assert.Contains("Bob-B", s21);
        Assert.Contains("Dave-D", s21);
        Assert.Contains("Eve-E", s21);
        Assert.DoesNotContain("Carol-C", s21);
        Assert.DoesNotContain("Frank-F", s21);

        var s30 = CuratedCatalog.ToPackages(curated, listing, GameBuild.S30).Select(p => p.FullName).ToList();
        Assert.Contains("Ann-A", s30);
        Assert.Contains("Carol-C", s30);
        Assert.Contains("Dave-D", s30);
        Assert.Contains("Frank-F", s30);
        Assert.DoesNotContain("Bob-B", s30);
        Assert.DoesNotContain("Eve-E", s30);
    }

    [Fact]
    public void ToPackages_S30CommunityDependencies_FollowTagRule()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var curated = new CuratedList(1, now, now.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "curated", new[]
                {
                    new CuratedVersion("1.0.0", Sha('a'), 10,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), now, false, Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        static ModPackage Pkg(string owner, string name, string description, params string[] deps) => new()
        {
            FullName = owner + "-" + name,
            Owner = owner,
            Name = name,
            Versions = new[]
            {
                new ModPackageVersion
                {
                    VersionNumber = "1.0.0",
                    Description = description,
                    Dependencies = deps,
                },
            },
        };

        var listing = new[]
        {
            Pkg("Dep", "S30", "[S30]"),
            Pkg("Dep", "S21", "[S21]"),
            Pkg("Dep", "None", "untagged"),
            Pkg("Main", "M", "[S30]", "Dep-S30-1.0.0", "Dep-S21-1.0.0", "Dep-None-1.0.0", "Ann-A-1.0.0", "Missing-G-1.0.0"),
            Pkg("Main", "N", "[S21]", "Dep-S30-1.0.0", "Dep-None-1.0.0"),
        };

        var s30 = CuratedCatalog.ToPackages(curated, listing, GameBuild.S30);
        var main = s30.Single(p => p.FullName == "Main-M");
        Assert.Equal(new[] { "Dep-S30-1.0.0", "Ann-A-1.0.0" }, Assert.Single(main.Versions).Dependencies);
        Assert.DoesNotContain(s30, p => p.FullName == "Main-N");

        var s21 = CuratedCatalog.ToPackages(curated, listing, GameBuild.S21);
        var soft = s21.Single(p => p.FullName == "Main-N");
        Assert.Equal(new[] { "Dep-None-1.0.0" }, Assert.Single(soft.Versions).Dependencies);
    }

    static byte[] ModZipForBuild(string owner, string name, string version, string gameBuildsBlock)
    {
        var ns = (owner + "_" + name).ToLowerInvariant();
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "mod.vdf",
                "\"" + name + "\"\n{\n\t\"id\" \"" + owner + "." + name + "\"\n\t\"name\" \"" + name +
                "\"\n\t\"version\" \"" + version + "\"\n\t\"GameBuilds\"\n\t{\n\t\t" + gameBuildsBlock + "\n\t}\n}\n");
            Add(zip, "manifest.json",
                "{\"name\":\"" + name + "\",\"version_number\":\"" + version + "\",\"description\":\"d\",\"dependencies\":[]}");
            AddText(zip, "scripts/vscripts/" + ns + "__main.nut", "void function " + ns + "__Init()\n{\n}\n");
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Install_RefusesModForTheOtherBuild()
    {
        // S30 folder; a mod with no GameBuilds block is Season 21.
        File.WriteAllBytes(Path.Combine(_root, GameBuilds.S30ClientWorkerDll), Array.Empty<byte>());
        var zip21 = ModZip("Ann", "A", "1.0.0");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommunityInstalls.InstallAsync(InstallerFor(zip21), _root, Pkg("Ann", "A", "1.0.0", zip21.Length), null,
                allowCommunityMods: true, curated: null, confirm: _ => true));
        Assert.Contains("Season 21 only", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));

        // A mod that declares s30 installs there.
        var zip30 = ModZipForBuild("Ann", "B", "1.0.0", "\"s30\" \"1\"");
        await CommunityInstalls.InstallAsync(InstallerFor(zip30), _root, Pkg("Ann", "B", "1.0.0", zip30.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);
        Assert.True(Directory.Exists(Path.Combine(_root, "mods", "Ann-B")));
    }

    [Fact]
    public async Task Install_RefusesS30ModInS21Folder()
    {
        var zip30 = ModZipForBuild("Ann", "B", "1.0.0", "\"s30\" \"1\"");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommunityInstalls.InstallAsync(InstallerFor(zip30), _root, Pkg("Ann", "B", "1.0.0", zip30.Length), null,
                allowCommunityMods: true, curated: null, confirm: _ => true));
        Assert.Contains("Season 30 only", ex.Message);
    }

    [Fact]
    public async Task CommunityPlugin_VersionUpgrade_RemovesOldDirRecordAndEnabledPin()
    {
        var pluginId = "ann_a__filter";
        var wasm1 = PluginWasm("v1");
        var wasm2 = PluginWasm("v2");
        var zip1 = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm1));
        var zip2 = ModZip("Ann", "A", "1.1.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.3.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\",\"http\"],\"hosts\":[\"api.example.com\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm2));

        await CommunityInstalls.InstallAsync(InstallerFor(zip1), _root, Pkg("Ann", "A", "1.0.0", zip1.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);
        var oldDir = Path.Combine(_root, "platform", "plugins", pluginId, "1.2.3");
        Assert.True(Directory.Exists(oldDir));
        Assert.Equal(new[] { pluginId + "@1.2.3" }, PluginEnablement.Read(_root));

        var result = await CommunityInstalls.InstallAsync(InstallerFor(zip2), _root, Pkg("Ann", "A", "1.1.0", zip2.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);
        var rec = Assert.Single(result.Plugins);
        Assert.Equal("1.3.0", rec.Version);

        var newDir = Path.Combine(_root, "platform", "plugins", pluginId, "1.3.0");
        Assert.True(Directory.Exists(newDir));
        Assert.False(Directory.Exists(oldDir));
        Assert.Equal(wasm2, File.ReadAllBytes(Path.Combine(newDir, "plugin.wasm")));

        var plugins = CommunityPlugins.Read(_root);
        var only = Assert.Single(plugins);
        Assert.Equal(pluginId, only.Id);
        Assert.Equal("1.3.0", only.Version);
        Assert.Equal(Hex(wasm2), only.Sha256);
        Assert.Equal(new[] { "api.example.com" }, only.Hosts);
        Assert.Equal("{\"v\":1,\"enabled\":[\"" + pluginId + "@1.3.0\"]}",
            File.ReadAllText(Path.Combine(_root, "platform", "plugins", "enabled.json")));

        var scanned = PluginInstaller.Scan(_root);
        var onlyScanned = Assert.Single(scanned);
        Assert.Equal("1.3.0", onlyScanned.Version);

        var installs = CommunityInstalls.Read(_root);
        var install = Assert.Single(installs);
        Assert.Equal("Ann-A-1.1.0", install.Pin);

        var disabled = CommunityInstalls.EnableCommunityPlugin(_root, pluginId, "1.3.0", EmptyList());
        Assert.Null(disabled);
        Assert.Equal(new[] { pluginId + "@1.3.0" }, PluginEnablement.Read(_root));
        Assert.Equal("revoked", CommunityInstalls.EnableCommunityPlugin(_root, pluginId, "1.3.0", RevokedPluginList(pluginId, "1.3.0")));
    }

    static CuratedList EmptyList()
    {
        var now = DateTimeOffset.UtcNow;
        return new CuratedList(1, now, now.AddDays(1), Array.Empty<CuratedPackage>(), Array.Empty<CuratedRevoked>());
    }

    static CuratedList RevokedPluginList(string id, string version)
    {
        var now = DateTimeOffset.UtcNow;
        return new CuratedList(2, now, now.AddDays(1), Array.Empty<CuratedPackage>(), Array.Empty<CuratedRevoked>(),
            null, new[] { new CuratedPluginRevoked(id, version, "pulled") });
    }

    [Fact]
    public void PluginManifest_RejectsV2Violations_AndWasmLayoutIsShippable()
    {
        Assert.True(ModInstaller.IsShippableEntry("plugins/ann_a__filter/plugin.wasm"));
        Assert.True(ModInstaller.IsShippableEntry("Ann-A/plugins/ann_a__filter/plugin.wasm"));
        Assert.False(ModInstaller.IsShippableEntry("plugins/ann_a__filter/src/plugin.wasm"));
        Assert.False(ModInstaller.IsShippableEntry("plugin.wasm"));

        Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"http\"]}")));
        Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":1,\"caps\":[\"log\"],\"hosts\":[\"api.example.com\"]}")));
        Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":1,\"caps\":[\"files\"]}")));
        Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"],\"hosts\":[\"https://api.example.com\"]}")));
        Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":1,\"caps\":[\"log\"],\"extra\":1}")));
        foreach (var bad in new[] { "localhost", "sub.localhost", "box.local", "local", "127.0.0.1", "10.0.0.8" })
        {
            Assert.Throws<InvalidOperationException>(() => PluginManifestReader.Parse(Utf8(
                "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"http\"],\"hosts\":[\"" + bad + "\"]}")));
        }

        var ok = PluginManifestReader.Parse(Utf8(
            "{\"id\":\"ann_a__p\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"http\"],\"hosts\":[\"api.example.com\"]}"));
        Assert.Equal("ann_a__p", ok.Id);
        Assert.Equal(new[] { "api.example.com" }, ok.Hosts);
    }

    [Fact]
    public void ModCapabilities_HttpHosts_CappedAndValidated()
    {
        var modDir = Path.Combine(_root, "hosts-fixture");
        Directory.CreateDirectory(modDir);
        var lines = new List<string>
        {
            "\"mod\"\n{",
            "\t\"id\" \"Ann.Hosts\"",
            "\t\"HttpHosts\"",
            "\t{",
            "\t\t\"localhost\" \"1\"",
            "\t\t\"127.0.0.1\" \"1\"",
        };
        for (var i = 0; i < 10; i++)
            lines.Add("\t\t\"h" + i + ".example.com\" \"1\"");
        lines.Add("\t}");
        lines.Add("}");
        File.WriteAllText(Path.Combine(modDir, "mod.vdf"), string.Join("\n", lines));

        var cap = ModCapabilities.Analyze(modDir);
        Assert.Equal(8, cap.HttpHosts.Count);
        Assert.Equal("h0.example.com", cap.HttpHosts[0]);
        Assert.Equal("h7.example.com", cap.HttpHosts[7]);
    }

    string WriteZipFile(byte[] zip)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        File.WriteAllBytes(path, zip);
        return path;
    }

    static string[] StagedEntries(string root)
    {
        var staged = Path.Combine(root, ".r5f", "staged");
        return Directory.Exists(staged)
            ? Directory.EnumerateFileSystemEntries(staged).Select(f => Path.GetFileName(f) ?? string.Empty).ToArray()
            : Array.Empty<string>();
    }

    [Fact]
    public async Task InstallLocal_WithPlugin_UsesCommunityRules_RecordsLocalAndCleansUp()
    {
        var pluginId = "ann_a__filter";
        var wasm = PluginWasm("local-plugin-body");
        var zip = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\",\"http\"],\"hosts\":[\"api.example.com\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm));
        var zipPath = WriteZipFile(zip);

        var disabled = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallLocalAsync(InstallerFor(zip), _root, zipPath, "Ann-A", allowCommunityMods: false,
                curated: null, confirm: _ => true));
        Assert.Equal("community_disabled", disabled.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.False(File.Exists(Path.Combine(_root, ".r5f", "community.json")));
        Assert.False(File.Exists(Path.Combine(_root, "platform", "plugins", "community.json")));
        Assert.False(File.Exists(Path.Combine(_root, "platform", "plugins", "enabled.json")));
        Assert.Empty(StagedEntries(_root));

        var cancelled = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallLocalAsync(InstallerFor(zip), _root, zipPath, "Ann-A", allowCommunityMods: true,
                curated: null, confirm: _ => false));
        Assert.Equal("cancelled", cancelled.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.Empty(StagedEntries(_root));

        ModCapabilities? shown = null;
        var result = await CommunityInstalls.InstallLocalAsync(InstallerFor(zip), _root, zipPath, "Ann-A",
            allowCommunityMods: true, curated: null, confirm: cap => { shown = cap; return true; });
        Assert.NotNull(shown);
        Assert.Equal(new[] { "api.example.com" }, Assert.Single(shown!.Plugins).Hosts);
        var rec = Assert.Single(result.Plugins);
        Assert.Equal(pluginId, rec.Id);
        Assert.NotNull(result.Record);
        Assert.True(result.Record!.Local);
        Assert.StartsWith("local:", result.Record.Pin, StringComparison.Ordinal);
        Assert.False(CuratedCatalog.IsDependencyPin(result.Record.Pin));
        Assert.DoesNotContain("Ann-A-1.0.0", result.Record.Pin, StringComparison.Ordinal);

        var installs = CommunityInstalls.Read(_root);
        Assert.True(Assert.Single(installs).Local);
        Assert.True(CommunityInstalls.HasRecord(installs, "Ann-A", "1.0.0"));
        var json = File.ReadAllText(Path.Combine(_root, ".r5f", "community.json"));
        Assert.Contains("\"local\":true", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Ann-A-1.0.0", json, StringComparison.Ordinal);
        Assert.Equal(new[] { pluginId + "@1.2.3" }, PluginEnablement.Read(_root));
        Assert.True(File.Exists(Path.Combine(_root, "platform", "plugins", pluginId, "1.2.3", "plugin.wasm")));

        var curated = new CuratedList(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1),
            new[]
            {
                new CuratedPackage("Ann-A", "Ann", "A", false, "d", new[]
                {
                    new CuratedVersion("1.0.0", Hex(zip), zip.Length,
                        CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"), DateTimeOffset.UtcNow, false,
                        Array.Empty<string>()),
                }),
            },
            Array.Empty<CuratedRevoked>());
        var mod = ModsStore.Discover(_root).Single();
        Assert.False(VerifiedInstalls.IsVerified(_root, mod, VerifiedInstalls.Read(_root), curated));

        CommunityInstalls.DetachModPlugins(_root, "Ann-A");
        ModsStore.Uninstall(_root, "Ann-A");
        CommunityInstalls.RemoveInstallRecords(_root, "Ann-A");
        Assert.False(Directory.Exists(Path.Combine(_root, "platform", "plugins", pluginId)));
        Assert.Empty(CommunityPlugins.Read(_root));
        Assert.Empty(PluginEnablement.Read(_root));
        Assert.Empty(CommunityInstalls.Read(_root));
    }

    [Fact]
    public async Task InstallLocal_WithoutPlugins_ShowsCard_DirectInstall_CancelLeavesNothing()
    {
        var zip = ModZip("Ann", "A", "1.0.0");
        var zipPath = WriteZipFile(zip);

        var cancelled = await Assert.ThrowsAsync<CommunityInstallException>(() =>
            CommunityInstalls.InstallLocalAsync(InstallerFor(zip), _root, zipPath, "Ann-A", allowCommunityMods: false,
                curated: null, confirm: _ => false));
        Assert.Equal("cancelled", cancelled.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.Empty(StagedEntries(_root));

        ModCapabilities? shown = null;
        var result = await CommunityInstalls.InstallLocalAsync(InstallerFor(zip), _root, zipPath, "Ann-A",
            allowCommunityMods: false, curated: null, confirm: cap => { shown = cap; return true; });
        Assert.NotNull(shown);
        Assert.Null(result.Record);
        Assert.Empty(result.Plugins);
        Assert.True(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
        Assert.False(File.Exists(Path.Combine(_root, ".r5f", "community.json")));
        Assert.False(File.Exists(Path.Combine(_root, "platform", "plugins", "community.json")));
    }

    [Fact]
    public async Task Promote_Failure_RestoresModFolder_OldPluginVersion_RecordsAndEnabledPins()
    {
        var pluginId = "ann_a__filter";
        var wasm1 = PluginWasm("v1");
        var zip1 = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm1));
        await CommunityInstalls.InstallAsync(InstallerFor(zip1), _root, Pkg("Ann", "A", "1.0.0", zip1.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);
        var oldModVdf = File.ReadAllText(Path.Combine(_root, "mods", "Ann-A", "mod.vdf"));
        var oldDir = Path.Combine(_root, "platform", "plugins", pluginId, "1.2.3");
        Assert.True(Directory.Exists(oldDir));

        var wasm2 = PluginWasm("v2");
        var zip2 = ModZip("Ann", "A", "1.1.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.3.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", wasm2),
            ("plugins/ann_a__second/plugin.json",
                Utf8("{\"id\":\"ann_a__second\",\"version\":\"1.0.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/ann_a__second/plugin.wasm", PluginWasm("second")));
        var zip2Path = WriteZipFile(zip2);
        var staged = await InstallerFor(zip2).StageFromZipAsync(_root, zip2Path, "Ann-A");
        var community = CommunityInstalls.PrepareLocal(_root, staged);
        File.Delete(Path.Combine(_root, ".r5f", "staged", "Ann-A", "plugins", "ann_a__second", "plugin.wasm"));

        Assert.ThrowsAny<Exception>(() => CommunityInstalls.Promote(_root, community, null, null));

        Assert.Equal(oldModVdf, File.ReadAllText(Path.Combine(_root, "mods", "Ann-A", "mod.vdf")));
        Assert.True(Directory.Exists(oldDir));
        Assert.False(Directory.Exists(Path.Combine(_root, "platform", "plugins", pluginId, "1.3.0")));
        Assert.False(Directory.Exists(Path.Combine(_root, "platform", "plugins", "ann_a__second")));
        Assert.Equal(wasm1, File.ReadAllBytes(Path.Combine(oldDir, "plugin.wasm")));
        Assert.Equal(new[] { pluginId + "@1.2.3" }, PluginEnablement.Read(_root));
        var plugins = CommunityPlugins.Read(_root);
        var onlyPlugin = Assert.Single(plugins);
        Assert.Equal("1.2.3", onlyPlugin.Version);
        var installs = CommunityInstalls.Read(_root);
        var onlyInstall = Assert.Single(installs);
        Assert.Equal("Ann-A-1.0.0", onlyInstall.Pin);
        Assert.False(onlyInstall.Local);
    }

    [Fact]
    public async Task Promote_UnreadablePluginList_FailsBeforeChanges_AndKeepsTheFile()
    {
        var zip = ModZip("Ann", "A", "1.0.0");
        var staged = await InstallerFor(zip).StageFromZipAsync(_root, WriteZipFile(zip), "Ann-A");
        var community = CommunityInstalls.PrepareLocal(_root, staged);
        var list = Path.Combine(_root, "platform", "plugins", "community.json");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        File.WriteAllText(list, "{\"v\":1,\"plugins\":[]}");
        using (new FileStream(list, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
            Assert.ThrowsAny<Exception>(() => CommunityInstalls.Promote(_root, community, null, null));

        Assert.Equal("{\"v\":1,\"plugins\":[]}", File.ReadAllText(list));
        Assert.False(Directory.Exists(Path.Combine(_root, "mods", "Ann-A")));
    }

    [Fact]
    public async Task Promote_Upgrade_DoesNotReenableDisabledPlugin()
    {
        var pluginId = "ann_a__filter";
        var zip1 = ModZip("Ann", "A", "1.0.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.2.3\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", PluginWasm("v1")));
        await CommunityInstalls.InstallAsync(InstallerFor(zip1), _root, Pkg("Ann", "A", "1.0.0", zip1.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);
        PluginEnablement.Disable(_root, pluginId);
        Assert.Empty(PluginEnablement.Read(_root));

        var zip2 = ModZip("Ann", "A", "1.1.0",
            ("plugins/" + pluginId + "/plugin.json",
                Utf8("{\"id\":\"" + pluginId + "\",\"version\":\"1.3.0\",\"tier\":\"wasm\",\"realm\":\"both\",\"api\":2,\"caps\":[\"log\"]}")),
            ("plugins/" + pluginId + "/plugin.wasm", PluginWasm("v2")));
        await CommunityInstalls.InstallAsync(InstallerFor(zip2), _root, Pkg("Ann", "A", "1.1.0", zip2.Length), null,
            allowCommunityMods: true, curated: null, confirm: _ => true);

        Assert.Empty(PluginEnablement.Read(_root));
        Assert.True(Directory.Exists(Path.Combine(_root, "platform", "plugins", pluginId, "1.3.0")));
        Assert.False(Directory.Exists(Path.Combine(_root, "platform", "plugins", pluginId, "1.2.3")));
        Assert.Equal("1.3.0", Assert.Single(CommunityPlugins.Read(_root)).Version);

        var err = CommunityInstalls.EnableCommunityPlugin(_root, pluginId, "1.3.0", EmptyList());
        Assert.Null(err);
        Assert.Equal(new[] { pluginId + "@1.3.0" }, PluginEnablement.Read(_root));
    }

    sealed class FixedHandler : HttpMessageHandler
    {
        readonly byte[] _body;
        public FixedHandler(byte[] body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_body) });
    }
}
