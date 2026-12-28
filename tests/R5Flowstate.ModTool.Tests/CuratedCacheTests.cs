using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using R5Flowstate.Content;
using R5Flowstate.Spawn;
using Xunit;

namespace R5Flowstate.ModToolTests;

[Collection("curated")]
public sealed class CuratedCacheTests : IDisposable
{
    static readonly RSA s_cur = RSA.Create(3072);
    static readonly DateTimeOffset s_now = new(2026, 10, 22, 18, 0, 0, TimeSpan.Zero);

    readonly string _root;

    public CuratedCacheTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "r5f-curated-cache-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "r5apex.exe"), Array.Empty<byte>());
        ModTool.ModTool.Keys = CurKeys;
        ModTool.ModTool.Clock = () => s_now;
        ModTool.ModTool.CuratedHandler = () => null;
    }

    public void Dispose()
    {
        ModTool.ModTool.Keys = CuratedCatalog.PinnedKeys;
        ModTool.ModTool.Clock = () => DateTimeOffset.UtcNow;
        ModTool.ModTool.CuratedHandler = () => null;
        try { Directory.Delete(_root, recursive: true); } catch { /* scratch */ }
    }

    static IReadOnlyList<CuratedKey> CurKeys =>
        new[] { new CuratedKey("cur1", s_cur.ExportSubjectPublicKeyInfoPem()) };


    static string Sha(char c) => new(c, 64);

    [Fact]
    public async Task SerialWriteFailure_DoesNotAcceptTheNewList()
    {
        var first = Envelope(Payload(Array.Empty<JsonObject>(), serial: 1));
        var accepted = await CuratedCatalog.LoadAsync(_root, refresh: true, CancellationToken.None,
            new BodyHandler(first), CurKeys, () => s_now);
        Assert.Equal(1, accepted.Serial);
        var cache = Path.Combine(_root, ".r5f", "cache", "curated.json");
        var serialPath = Path.Combine(_root, ".r5f", "cache", "curated.serial");
        var cacheBefore = File.ReadAllBytes(cache);
        File.SetAttributes(serialPath, FileAttributes.ReadOnly);
        try
        {
            var second = Envelope(Payload(Array.Empty<JsonObject>(), serial: 2));
            var kept = await CuratedCatalog.LoadAsync(_root, refresh: true, CancellationToken.None,
                new BodyHandler(second), CurKeys, () => s_now);
            Assert.Equal(1, kept.Serial);
            Assert.Equal("1", File.ReadAllText(serialPath).Trim());
            Assert.Equal(cacheBefore, File.ReadAllBytes(cache));
        }
        finally
        {
            File.SetAttributes(serialPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task CacheWriteAfterSerialBump_RejectsOlderReplay()
    {
        var first = Envelope(Payload(Array.Empty<JsonObject>(), serial: 1));
        await CuratedCatalog.LoadAsync(_root, refresh: true, CancellationToken.None,
            new BodyHandler(first), CurKeys, () => s_now);
        var cache = Path.Combine(_root, ".r5f", "cache", "curated.json");
        var cacheBefore = File.ReadAllBytes(cache);
        File.SetAttributes(cache, FileAttributes.ReadOnly);
        try
        {
            var second = Envelope(Payload(Array.Empty<JsonObject>(), serial: 2));
            var ex = await Assert.ThrowsAsync<CuratedListException>(() =>
                CuratedCatalog.LoadAsync(_root, refresh: true, CancellationToken.None,
                    new BodyHandler(second), CurKeys, () => s_now));
            Assert.Equal("catalog_unavailable", ex.Code);
            Assert.Equal("cache_write", (ex.InnerException as CuratedListException)?.Code);
            Assert.Equal(2, CuratedCatalog.ReadSerial(_root));
            Assert.Equal(cacheBefore, File.ReadAllBytes(cache));

            var replay = await Assert.ThrowsAsync<CuratedListException>(() =>
                CuratedCatalog.LoadAsync(_root, refresh: true, CancellationToken.None,
                    new BodyHandler(first), CurKeys, () => s_now));
            Assert.Equal("catalog_unavailable", replay.Code);
        }
        finally
        {
            File.SetAttributes(cache, FileAttributes.Normal);
        }
    }

    static byte[] Payload(JsonObject[] plugins, long serial = 1, JsonArray? pluginsRevoked = null)
    {
        var pkg = new JsonObject
        {
            ["full_name"] = "Ann-A",
            ["owner"] = "Ann",
            ["name"] = "A",
            ["official"] = false,
            ["description"] = "desc",
            ["versions"] = new JsonArray(new JsonObject
            {
                ["version"] = "1.0.0",
                ["sha256"] = Sha('a'),
                ["size"] = 5,
                ["download_url"] = CuratedCatalog.CanonicalDownloadUrl("Ann", "A", "1.0.0"),
                ["approved_at"] = "2026-10-22T17:00:00Z",
                ["restart"] = false,
                ["deps"] = new JsonArray(),
            }),
        };
        var root = new JsonObject
        {
            ["v"] = 1,
            ["serial"] = serial,
            ["issued_at"] = "2026-10-22T12:00:00Z",
            ["expires_at"] = "2026-10-23T12:00:00Z",
            ["community"] = "r5flowstate",
            ["packages"] = new JsonArray(pkg),
            ["revoked"] = new JsonArray(),
            ["plugins"] = new JsonArray(plugins.Select(p => (JsonNode)p).ToArray()),
        };
        if (pluginsRevoked is not null)
            root["plugins_revoked"] = pluginsRevoked;
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    static CuratedList RevokedList(string reason) =>
        CuratedCatalog.Verify(Envelope(Payload(Array.Empty<JsonObject>(), pluginsRevoked: new JsonArray(new JsonObject
        {
            ["id"] = "chatfilter",
            ["version"] = "1.0.0",
            ["reason"] = reason,
        }))), CurKeys, s_now, 0);

    static string RevokedCode(string reason)
    {
        var ex = Assert.Throws<CuratedListException>(() => RevokedList(reason));
        return ex.Code;
    }

    static byte[] Envelope(byte[] payload)
    {
        var sig = s_cur.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["v"] = 1,
            ["key_id"] = "cur1",
            ["payload"] = Convert.ToBase64String(payload),
            ["sig"] = Convert.ToBase64String(sig),
        }.ToJsonString());
    }

    sealed class BodyHandler : HttpMessageHandler
    {
        readonly byte[] _body;
        public BodyHandler(byte[] body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_body) });
    }

    sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline");
    }
}
