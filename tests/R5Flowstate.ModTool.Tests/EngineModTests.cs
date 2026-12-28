using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using R5Flowstate.Content;
using R5Flowstate.Contracts;
using R5Flowstate.Spawn;
using Xunit;

namespace R5Flowstate.ModToolTests;

[Collection("curated")]
public sealed class EngineModTests : IDisposable
{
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

    [Fact]
    public async Task ModInstall_CarriesPlugin_OnlyWhenAllowed_AndLeavesItOff()
    {
        var eid = "ann_plug__sample";
        var dll = MakeDll();
        var vdf = Encoding.ASCII.GetBytes("\"Plug\"\n{\n\t\"id\" \"Ann.Plug\"\n\t\"name\" \"Plug\"\n\t\"version\" \"1.0.0\"\n}\n");
        var manifest = Encoding.ASCII.GetBytes("{\"name\":\"Plug\",\"version_number\":\"1.0.0\",\"description\":\"d\",\"dependencies\":[]}");
        byte[] Zip(byte[] body, params (string, byte[])[] more) => MakeZip(new[]
        {
            ("mod.vdf", vdf), ("manifest.json", manifest),
            ("engine/" + eid + "/engine.json", Manifest(eid, dll)),
            ("engine/" + eid + "/client.dll", body),
            ("engine/" + eid + "/src/main.cpp", Encoding.ASCII.GetBytes("int x;\n")),
        }.Concat(more).ToArray());
        ModInstaller Installer(bool allow) => new(new ThunderstoreClient(), allow);

        var good = ZipPath(_root, "carry", Zip(dll));
        await Assert.ThrowsAsync<EngineModPackageException>(() => Installer(false).InstallFromZipAsync(_root, good, "Ann-Plug"));
        await Installer(true).InstallFromZipAsync(_root, good, "Ann-Plug");
        var found = Assert.Single(EngineMods.Scan(_root), e => e.Id == eid);
        Assert.False(found.Approved);
        Assert.False(EngineMods.ReadPolicy(_root).Enabled);

        var changed = (byte[])dll.Clone();
        changed[0x3F0] ^= 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(true).InstallFromZipAsync(
            _root, ZipPath(_root, "changed", Zip(changed)), "Ann-Plug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(true).InstallFromZipAsync(
            _root, ZipPath(_root, "renamed", Zip(dll, ("engine/" + eid + "/src/x.txt", new byte[] { (byte)'M', (byte)'Z', 0, 0 }))), "Ann-Plug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(true).InstallFromZipAsync(
            _root, ZipPath(_root, "slip", Zip(dll, ("engine/" + eid + "/../../../x.txt", new byte[] { 1 }))), "Ann-Plug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(true).InstallFromZipAsync(
            _root, ZipPath(_root, "loose", Zip(dll, ("scripts/x.dll", dll))), "Ann-Plug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(true).InstallFromZipAsync(
            _root, ZipPath(_root, "unlisted", Zip(dll, ("engine/" + eid + "/other.dll", dll))), "Ann-Plug"));

        EngineMods.SetEnabled(_root, true);
        Assert.True(EngineMods.ApproveManifest(_root, found.Manifest, "2026-12-22"));
        Assert.True(Assert.Single(EngineMods.Scan(_root), e => e.Id == eid).Approved);
        File.WriteAllBytes(Path.Combine(_root, "mods", "Ann-Plug", "engine", eid, "client.dll"), changed);
        var now = Assert.Single(EngineMods.Scan(_root), e => e.Id == eid);
        Assert.Equal("changed", now.State);
        Assert.False(now.Approved);
    }

    [Fact]
    public void LaunchArgs_PlayerProfileDropsPluginDevFlags()
    {
        var extra = "-engine_dev C:\\evil -engine_dev=C:\\also -engine_mods C:\\evil.json -windowed";
        var player = LaunchArgs.BuildClientArgs(LaunchProfile.ShippingPlayer, new ClientArgOptions { Extra = extra });
        Assert.Contains("-windowed", player);
        Assert.DoesNotContain(player, t => t.Contains("engine_", StringComparison.Ordinal) || t.Contains("evil", StringComparison.Ordinal));
        var dedi = LaunchArgs.BuildDediArgs(LaunchProfile.ShippingPlayer, new DediArgOptions { Extra = extra });
        Assert.DoesNotContain(dedi, t => t.Contains("engine_", StringComparison.Ordinal) || t.Contains("evil", StringComparison.Ordinal));
        var dev = LaunchArgs.BuildClientArgs(LaunchProfile.ShippingDev, new ClientArgOptions { Extra = "-engine_dev C:\\plug" }).ToList();
        Assert.Equal("C:\\plug", dev[dev.IndexOf("-engine_dev") + 1]);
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
