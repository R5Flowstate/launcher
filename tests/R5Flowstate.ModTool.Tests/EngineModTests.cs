using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using R5Flowstate.Content;
using R5Flowstate.Contracts;
using Xunit;

namespace R5Flowstate.ModToolTests;

[Collection("curated")]
public sealed class EngineModTests : IDisposable
{
    static readonly RSA s_plg = RSA.Create(3072);
    static readonly DateTimeOffset s_now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    readonly string _root;

    public EngineModTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "r5f-engine-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "r5apex.exe"), Array.Empty<byte>());
        Directory.CreateDirectory(Path.Combine(_root, "mods", "TestHost-EngineHost"));
        File.WriteAllText(Path.Combine(_root, "mods", "TestHost-EngineHost", "mod.vdf"),
            "\"mod\"\n{\n\t\"id\" \"TestHost.EngineHost\"\n}\n", Encoding.ASCII);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    static byte[] MakeDll()
    {
        var b = new byte[0x400];
        b[0] = (byte)'M';
        b[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
        b[0x80] = (byte)'P';
        b[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(b, 0x84);
        BitConverter.GetBytes((ushort)1).CopyTo(b, 0x86);
        BitConverter.GetBytes((ushort)0xF0).CopyTo(b, 0x94);
        BitConverter.GetBytes((ushort)0x2000).CopyTo(b, 0x96);
        var opt = 0x98;
        BitConverter.GetBytes((ushort)0x20B).CopyTo(b, opt);
        BitConverter.GetBytes(0x400u).CopyTo(b, opt + 56);
        BitConverter.GetBytes(16u).CopyTo(b, opt + 108);
        BitConverter.GetBytes(0x200u).CopyTo(b, opt + 112);
        BitConverter.GetBytes(0x80u).CopyTo(b, opt + 116);
        var sec = opt + 0xF0;
        BitConverter.GetBytes(0x300u).CopyTo(b, sec + 8);
        BitConverter.GetBytes(0x100u).CopyTo(b, sec + 12);
        BitConverter.GetBytes(0x300u).CopyTo(b, sec + 16);
        BitConverter.GetBytes(0x100u).CopyTo(b, sec + 20);
        BitConverter.GetBytes(0x60000020u).CopyTo(b, sec + 36);
        BitConverter.GetBytes(1u).CopyTo(b, 0x200 + 24);
        BitConverter.GetBytes(0x240u).CopyTo(b, 0x200 + 28);
        BitConverter.GetBytes(0x240u).CopyTo(b, 0x200 + 32);
        BitConverter.GetBytes(0x250u).CopyTo(b, 0x200 + 36);
        BitConverter.GetBytes(0x260u).CopyTo(b, 0x240);
        BitConverter.GetBytes((ushort)0).CopyTo(b, 0x250);
        BitConverter.GetBytes(0x100u).CopyTo(b, 0x270);
        Encoding.ASCII.GetBytes("FlowstateEngine_Init\0").CopyTo(b, 0x260);
        return b;
    }

    static byte[] MakeZip(params (string rel, byte[] data)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (rel, data) in files)
            {
                var e = zip.CreateEntry(rel);
                using var s = e.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }

    static byte[] Manifest(string id, byte[] dll, string? shaOverride = null, long? sizeOverride = null,
        string product = "client", bool withSrc = true)
    {
        var sha = shaOverride ?? Sha(dll);
        var size = sizeOverride ?? dll.Length;
        var products = "{\"file\":\"" + product + ".dll\",\"sha256\":\"" + sha + "\",\"size\":" + size + ",\"builds\":[123]}";
        var json = "{\"id\":\"" + id + "\",\"version\":\"1.0.0\",\"api\":1,\"products\":{\"" + product + "\":" + products + "}}";
        return Encoding.ASCII.GetBytes(json);
    }

    static string ZipPath(string root, string name, byte[] bytes)
    {
        var p = Path.Combine(root, name + ".zip");
        File.WriteAllBytes(p, bytes);
        return p;
    }

    void InstallHostMod(string folder, string id)
    {
        var dir = Path.Combine(_root, "mods", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mod.vdf"), "\"mod\"\n{\n\t\"id\" \"" + id + "\"\n}\n", Encoding.ASCII);
    }

    byte[] GoodZip(string eid = "testhost_enginehost__sample", byte[]? dll = null)
    {
        dll ??= MakeDll();
        return MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, dll)),
            ("engine/" + eid + "/client.dll", dll),
            ("engine/" + eid + "/src/main.cpp", Encoding.ASCII.GetBytes("int x;\n")));
    }

    [Fact]
    public void Policy_MissingOrMalformed_IsOffAndEmpty()
    {
        var p = EngineMods.ReadPolicy(_root);
        Assert.False(p.Enabled);
        Assert.Empty(p.Approvals);
        var path = Path.Combine(_root, "platform", "plugins", "engine_mods.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        p = EngineMods.ReadPolicy(_root);
        Assert.False(p.Enabled);
        Assert.Empty(p.Approvals);
        File.WriteAllText(path, "{\"v\":1,\"enabled\":true,\"approvals\":[{\"id\":\"bad\",\"version\":\"1.0.0\",\"product\":\"client\",\"sha256\":\"" + new string('a', 64) + "\",\"date\":\"2026-12-22\"}]}");
        p = EngineMods.ReadPolicy(_root);
        Assert.False(p.Enabled);
        Assert.Empty(p.Approvals);
    }

    [Fact]
    public void Consent_And_Approval_PinExactHash()
    {
        var dll = MakeDll();
        var sha = Sha(dll);
        var id = "testhost_enginehost__sample";
        Assert.False(EngineMods.Approve(_root, id, "1.0.0", "client", sha, "2026-12-22"));
        Assert.True(EngineMods.SetEnabled(_root, true));
        Assert.True(EngineMods.ReadPolicy(_root).Enabled);
        Assert.False(EngineMods.Approve(_root, "bad", "1.0.0", "client", sha, "2026-12-22"));
        Assert.False(EngineMods.Approve(_root, id, "1.0.0", "client", "A" + sha[1..], "2026-12-22"));
        Assert.True(EngineMods.Approve(_root, id, "1.0.0", "client", sha, "2026-12-22"));
        var p = EngineMods.ReadPolicy(_root);
        Assert.True(EngineMods.IsApproved(p, id, "1.0.0", "client", sha));
        Assert.False(EngineMods.IsApproved(p, id, "1.0.0", "client", Sha(new byte[] { 1 })));
        Assert.True(EngineMods.RemoveApproval(_root, id));
        Assert.Empty(EngineMods.ReadPolicy(_root).Approvals);
    }

    [Fact]
    public void Statement_EngineTier_HasPerProductHashes_AndOldShapeIsRefused()
    {
        var keys = new[] { new CuratedKey("plg1", s_plg.ExportSubjectPublicKeyInfoPem()) };
        var sha = new string('a', 64);
        var engine = new[] { PluginStatement.CanonicalEngineEntry("client", sha, 1234), PluginStatement.CanonicalEngineEntry("server", new string('b', 64), 4321) };
        var bytes = PluginStatement.Format(1, "engmod", "1.0.0", "engine", "both", false, 1,
            Array.Empty<string>(), sha, 100, new string('c', 64), new[] { "b1", "b2" }, new[] { "rev1" }, engine);
        var sig = s_plg.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var ok = PluginStatement.Check(bytes, sig, keys, null);
        Assert.True(ok.Ok);
        Assert.Equal("engine", ok.Plugin!.Tier);
        Assert.Equal(2, ok.Plugin.EngineProducts.Count);
        Assert.Equal(1234, ok.Plugin.EngineProducts[0].Size);
        Assert.False(PluginStatement.ClientInstallable(ok.Plugin));

        var noEngine = PluginStatement.Format(1, "engmod", "1.0.0", "engine", "both", false, 1,
            Array.Empty<string>(), sha, 100, new string('c', 64), new[] { "b1", "b2" }, new[] { "rev1" });
        Assert.False(PluginStatement.Check(noEngine, s_plg.SignData(noEngine, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), keys, null).Ok);

        var wasmWithEngine = PluginStatement.Format(1, "engmod", "1.0.0", "wasm", "both", false, 1,
            new[] { "log" }, sha, 100, new string('c', 64), new[] { "b1", "b2" }, new[] { "rev1" }, engine);
        Assert.False(PluginStatement.Check(wasmWithEngine, s_plg.SignData(wasmWithEngine, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), keys, null).Ok);

        var caps = PluginStatement.Format(1, "engmod", "1.0.0", "engine", "both", false, 1,
            new[] { "log" }, sha, 100, new string('c', 64), new[] { "b1", "b2" }, new[] { "rev1" }, engine);
        Assert.False(PluginStatement.Check(caps, s_plg.SignData(caps, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), keys, null).Ok);
    }

    [Fact]
    public void InstallFromFile_Refusals_And_GoodPath_And_Uninstall()
    {
        var eid = "testhost_enginehost__sample";
        var dll = MakeDll();
        var sha = Sha(dll);
        EngineMods.SetEnabled(_root, true);
        var date = "2026-12-22";

        // switch off
        EngineMods.SetEnabled(_root, false);
        Assert.Equal("engine mods are off in settings", EngineMods.InstallFromFile(_root, ZipPath(_root, "off", GoodZip(eid, dll)), date));
        EngineMods.SetEnabled(_root, true);

        // zip slip
        var slip = MakeZip(("engine/" + eid + "/../evil.txt", Encoding.ASCII.GetBytes("x")));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "slip", slip), date));

        // renamed executable in src
        var renamed = MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, dll)),
            ("engine/" + eid + "/client.dll", dll),
            ("engine/" + eid + "/src/main.txt", new byte[] { (byte)'M', (byte)'Z', 0, 0 }));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "renamed", renamed), date));

        // wrong hash
        var badHash = MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, dll, shaOverride: new string('0', 64))),
            ("engine/" + eid + "/client.dll", dll),
            ("engine/" + eid + "/src/main.cpp", Encoding.ASCII.GetBytes("x")));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "badhash", badHash), date));

        // missing src
        var noSrc = MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, dll)),
            ("engine/" + eid + "/client.dll", dll));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "nosrc", noSrc), date));

        // unexpected file
        var extra = MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, dll)),
            ("engine/" + eid + "/client.dll", dll),
            ("engine/" + eid + "/src/main.cpp", Encoding.ASCII.GetBytes("x")),
            ("engine/" + eid + "/notes.exe", Encoding.ASCII.GetBytes("x")));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "extra", extra), date));

        // unknown host mod
        var orphan = GoodZip("nohost_here__sample", dll);
        Assert.Equal("the mod this engine mod belongs to is not installed",
            EngineMods.InstallFromFile(_root, ZipPath(_root, "orphan", orphan), date));

        // bad PE export
        var badPe = new byte[0x400];
        badPe[0] = (byte)'M';
        badPe[1] = (byte)'Z';
        var badPeZip = MakeZip(
            ("engine/" + eid + "/engine.json", Manifest(eid, badPe)),
            ("engine/" + eid + "/client.dll", badPe),
            ("engine/" + eid + "/src/main.cpp", Encoding.ASCII.GetBytes("x")));
        Assert.NotNull(EngineMods.InstallFromFile(_root, ZipPath(_root, "badpe", badPeZip), date));

        // good
        var z = ZipPath(_root, "good", GoodZip(eid, dll));
        Assert.Null(EngineMods.InstallFromFile(_root, z, date));
        var dest = Path.Combine(_root, "mods", "TestHost-EngineHost", "engine", eid, "client.dll");
        Assert.True(File.Exists(dest));
        var policy = EngineMods.ReadPolicy(_root);
        Assert.True(EngineMods.IsApproved(policy, eid, "1.0.0", "client", sha));
        var scan = EngineMods.Scan(_root);
        var got = Assert.Single(scan, e => e.Id == eid);
        Assert.True(got.Approved);
        Assert.Equal("ok", got.State);

        // changed file: not loaded, one log line, not approved
        var changedDll = MakeDll();
        changedDll[0x300] ^= 0x42;
        File.WriteAllBytes(dest, changedDll);
        var logs = new List<string>();
        scan = EngineMods.Scan(_root, logs.Add);
        got = Assert.Single(scan, e => e.Id == eid);
        Assert.Equal("changed", got.State);
        Assert.False(got.Approved);
        Assert.Contains(logs, l => l.Contains("file changed", StringComparison.Ordinal) && l.Contains(eid, StringComparison.Ordinal));

        // uninstall removes files and approvals
        Assert.Null(EngineMods.Uninstall(_root, eid));
        Assert.False(File.Exists(dest));
        Assert.DoesNotContain(EngineMods.ReadPolicy(_root).Approvals, a => a.Id == eid);
    }

    [Fact]
    public void RevokedHash_IsQuarantined_WithReason_AndRetryClears()
    {
        var eid = "testhost_enginehost__sample";
        var dll = MakeDll();
        var sha = Sha(dll);
        EngineMods.SetEnabled(_root, true);
        Assert.Null(EngineMods.InstallFromFile(_root, ZipPath(_root, "revgood", GoodZip(eid, dll)), "2026-12-22"));
        var plugin = new CuratedPlugin(eid, "1.0.0", "engine", "client", false, 1, Array.Empty<string>(),
            sha, 10, new string('b', 64), new[] { "b1", "b2" }, new[] { "rev1" },
            "https://cdn.r5flowstate.org/plugins/" + sha + ".zip")
        {
            EngineProducts = new[] { new EngineProductHash("client", sha, dll.Length) },
        };
        var list = new CuratedList(1, s_now, s_now.AddDays(1), Array.Empty<CuratedPackage>(),
            Array.Empty<CuratedRevoked>(), new[] { plugin },
            new[] { new CuratedPluginRevoked(eid, "1.0.0", "broken | unsafe") });
        var logs = new List<string>();
        EngineMods.ReconcileRevoked(_root, list, "2026-12-22", logs.Add);
        var q = EngineMods.ReadQuarantine(_root);
        var entry = Assert.Single(q, e => e.Id == eid);
        Assert.Equal(sha, entry.Sha256);
        Assert.Contains("revoked", entry.Reason, StringComparison.Ordinal);
        Assert.Contains("broken", entry.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(EngineMods.ReadPolicy(_root).Approvals, a => a.Id == eid);
        var scan = EngineMods.Scan(_root);
        Assert.Equal("unapproved", Assert.Single(scan, e => e.Id == eid).State);
        Assert.Contains(logs, l => l.Contains("disabled: revoked", StringComparison.Ordinal));
        EngineMods.Retry(_root, eid);
        Assert.Empty(EngineMods.ReadQuarantine(_root));
    }

    [Fact]
    public void ReviewedEngineInstall_ChecksStatementHashes_AndInstalls()
    {
        var eid = "testhost_enginehost__sample";
        var dll = MakeDll();
        var sha = Sha(dll);
        var zip = GoodZip(eid, dll);
        Directory.CreateDirectory(Path.Combine(_root, "platform", "plugins"));
        EngineMods.SetEnabled(_root, true);
        var zpath = ZipPath(_root, "reviewed", zip);
        var plugin = new CuratedPlugin(eid, "1.0.0", "engine", "client", false, 1, Array.Empty<string>(),
            Sha(zip), zip.Length, new string('b', 64), new[] { "b1", "b2" }, new[] { "rev1" },
            "https://cdn.r5flowstate.org/plugins/" + Sha(zip))
        {
            EngineProducts = new[] { new EngineProductHash("client", sha, dll.Length) },
        };
        var err = EngineMods.InstallReviewedAsync(_root, plugin, new BodyHandler(zip), CancellationToken.None, "2026-12-22").GetAwaiter().GetResult();
        Assert.Null(err);
        Assert.True(File.Exists(Path.Combine(_root, "mods", "TestHost-EngineHost", "engine", eid, "client.dll")));
        EngineMods.Uninstall(_root, eid);

        var wrong = plugin with { EngineProducts = new[] { new EngineProductHash("client", new string('0', 64), dll.Length) } };
        Assert.Equal("product hash does not match the statement",
            EngineMods.InstallReviewedAsync(_root, wrong, new BodyHandler(zip), CancellationToken.None, "2026-12-22").GetAwaiter().GetResult());
        Assert.Equal("bad_url",
            EngineMods.InstallReviewedAsync(_root, plugin with { ArtifactUrl = "https://evil.example/x.zip" }, new BodyHandler(zip), CancellationToken.None, "2026-12-22").GetAwaiter().GetResult());
    }

    [Fact]
    public void NormalModLane_RefusesEngineFolderAndRenamedBinaries()
    {
        Assert.False(ModInstaller.IsShippableEntry("engine/testhost_enginehost__sample/client.dll"));
        Assert.False(ModInstaller.IsShippableEntry("engine/testhost_enginehost__sample/engine.json"));
        Assert.False(ModInstaller.IsShippableEntry("scripts/a.json.dll"));
        Assert.True(ModInstaller.IsShippableEntry("scripts/a.nut"));
        var z = ZipPath(_root, "normal-engine", MakeZip(
            ("engine/testhost_enginehost__sample/engine.json", Encoding.ASCII.GetBytes("{}"))));
        var staging = Path.Combine(_root, ".r5f", "st");
        Assert.Throws<EngineModPackageException>(() => ModInstaller.ExtractValidated(z, staging, null, CancellationToken.None));
        var z2 = ZipPath(_root, "normal-renamed", MakeZip(("scripts/a.json", new byte[] { (byte)'M', (byte)'Z', 0, 0, 0, 0 })));
        Assert.Throws<InvalidOperationException>(() => ModInstaller.ExtractValidated(z2, Path.Combine(_root, ".r5f", "st2"), null, CancellationToken.None));
    }

    sealed class BodyHandler : HttpMessageHandler
    {
        readonly byte[] _body;
        public BodyHandler(byte[] body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_body) });
    }

    [Fact]
    public void ApproveManifest_covers_extras_and_drops_older_approvals()
    {
        var one = new string('1', 64);
        var two = new string('2', 64);
        Assert.True(EngineMods.SetEnabled(_root, true));
        Assert.True(EngineMods.Approve(_root, "ns_mod__thing", "0.9.0", "client", two, "2026-12-22"));
        var man = new EngineManifest
        {
            Id = "ns_mod__thing", Version = "1.0.0", Api = 1,
            Products = new() { ["client"] = new EngineProductSpec("client.dll", one, 1, new uint[] { 1 }) },
            Extras = new[] { new EngineExtraSpec("helper.dll", two, 1) },
        };
        Assert.True(EngineMods.ApproveManifest(_root, man, "2026-12-22"));
        var policy = EngineMods.ReadPolicy(_root);
        Assert.Equal(2, policy.Approvals.Count);
        Assert.True(EngineMods.IsApproved(policy, man.Id, "1.0.0", "client", two));
        Assert.False(EngineMods.IsApproved(policy, man.Id, "0.9.0", "client", two));
    }
}
