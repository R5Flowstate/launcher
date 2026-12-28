using System.Security.Cryptography;
using System.Text;
using R5Flowstate.Content;
using R5Flowstate.Contracts;
using Xunit;

namespace R5Flowstate.ModToolTests;

public sealed class UpdateKeepsOnlyRealEditsTests : IDisposable
{
    const string Edited = "platform/scripts/edited.nut";
    const string Untouched = "platform/scripts/untouched.nut";
    const string Dll = "client_s30.dll";
    const string Added = "paks/Win64/added.rpak";

    readonly string _root = Path.Combine(Path.GetTempPath(), "r5f-edits-" + Guid.NewGuid().ToString("N"));

    public UpdateKeepsOnlyRealEditsTests()
    {
        var old = Manifest("1.0", (Edited, "old edited"), (Untouched, "old script"), (Dll, "old dll"));
        ContentManifestIO.Save(Path.Combine(_root, ProductConstants.ContentCacheDirName, "manifests", "client_1.0.json"), old);
        Write(Edited, "mine");
        Write(Untouched, "old script");
        Write(Dll, "old dll");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FileTheGameRewrites_IsNeitherRepairedNorDeleted()
    {
        const string generated = "audio/ship/audio.mprj.flowstate";
        Write(generated, "rewritten by the game");

        var shipped = Manifest("1.1", (generated, "seed"));
        var gone = Manifest("1.2", ("audio/ship/audio.mprj", "stock"));

        Assert.DoesNotContain(ContentReconciler.Plan(shipped, new InstallFilesIndex(), _root, OverlayExtractPolicy.WriteOfficial).Work, a => a.Path == generated);
        Assert.DoesNotContain(ContentReconciler.Plan(gone, new InstallFilesIndex(), _root, OverlayExtractPolicy.WriteOfficial).Deletions, a => a.Path == generated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeaveMyFiles_UpdatesOldOfficialFiles(bool recordedAsEdits)
    {
        var index = new InstallFilesIndex();
        foreach (var path in new[] { Edited, Untouched, Dll })
        {
            var info = new FileInfo(Path.Combine(_root, path));
            index.Files[path] = new InstallFileState
            {
                Size = info.Length,
                MTimeUtcTicks = info.LastWriteTimeUtc.Ticks,
                PlayerEdited = recordedAsEdits,
            };
        }
        if (!recordedAsEdits)
        {
            // Edited after the install recorded it.
            index.Files[Edited].MTimeUtcTicks--;
            index.Files[Edited].Sha256 = Sha("old edited");
        }

        // "new dll" has the old one's length, so only the hash can tell them apart.
        var tip = Manifest("1.1", (Edited, "new edited"), (Untouched, "new script!"), (Dll, "new dll"), (Added, "pak"));
        var plan = ContentReconciler.Plan(tip, index, _root, OverlayExtractPolicy.KeepEdits);

        Assert.Equal([Dll, Added, Untouched], plan.Work.Select(a => a.Path).Order(StringComparer.Ordinal));
        Assert.Equal(Edited, Assert.Single(plan.PlayerEdits).Path);
        Assert.Empty(plan.Deletions);
    }

    void Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    static ContentManifest Manifest(string version, params (string Path, string Text)[] files) => new()
    {
        Preset = "client",
        CatalogVersion = version,
        ContentHash = Sha(version),
        FileCount = files.Length,
        Files = files.Select(f => new ContentFile { Path = f.Path, Size = f.Text.Length, Sha256 = Sha(f.Text) }).ToList(),
    };

    static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
