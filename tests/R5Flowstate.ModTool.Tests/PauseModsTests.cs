using R5Flowstate.Content;
using Xunit;

namespace R5Flowstate.ModToolTests;

public sealed class PauseModsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "r5f-pause-" + Guid.NewGuid().ToString("N"));

    public PauseModsTests()
    {
        foreach (var name in new[] { "One", "Two", "Three", "Unlisted" })
        {
            var dir = Path.Combine(ModsStore.ModsDirectory(_root), name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mod.vdf"),
                "\"mod\"\n{\n\"name\" \"" + name + "\"\n\"id\" \"Ann." + name + "\"\n\"version\" \"1.0.0\"\n}\n");
        }
        ModsStore.SetModList(_root, [("Ann.Two", true), ("Ann.One", false), ("Ann.Three", true)]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    string On() => string.Join(",", ModsStore.Discover(_root).Where(m => m.Enabled).Select(m => m.Name).Order());
    string Order() => string.Join(",", ModsStore.Discover(_root).Select(m => m.Name));

    [Fact]
    public void PauseThenResume_RestoresTheSameSetAndOrder()
    {
        var (on, order) = (On(), Order());
        Assert.Equal(3, ModsStore.PauseAll(_root).Count);
        Assert.Equal(string.Empty, On());
        Assert.Equal(3, ModsStore.PausedMods(_root).Count);

        Assert.Equal(3, ModsStore.ResumeAll(_root).Count);
        Assert.Equal(on, On());
        Assert.Equal(order, Order());
        Assert.Empty(ModsStore.PausedMods(_root));
    }

    [Fact]
    public void Resume_LeavesPlayerChangesAlone()
    {
        ModsStore.PauseAll(_root);
        ModsStore.SetEnabled(_root, "Ann.Two", true);
        ModsStore.Uninstall(_root, "Three");
        Assert.Equal("Unlisted", Assert.Single(ModsStore.PausedMods(_root)).Name);

        ModsStore.ResumeAll(_root);
        Assert.Equal("Two,Unlisted", On());
    }

    [Fact]
    public void Pause_WithNothingOn_KeepsTheEarlierRecord()
    {
        ModsStore.PauseAll(_root);
        Assert.Empty(ModsStore.PauseAll(_root));
        Assert.Equal(3, ModsStore.PausedMods(_root).Count);
    }
}
