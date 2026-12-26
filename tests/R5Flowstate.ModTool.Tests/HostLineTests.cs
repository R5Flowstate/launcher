using R5Flowstate.Spawn;
using Xunit;

namespace R5Flowstate.ModToolTests;

public sealed class HostLineTests
{
    [Theory]
    [InlineData("[LOCAL-HOST] start survival_dev on mp_rr_aqueduct in process settings=0", "survival_dev", "mp_rr_aqueduct")]
    [InlineData("[  108.532] [42216] [LOCAL-HOST] switch survival_firingrange_classic on mp_rr_canyonlands_staging from Manage Local", "survival_firingrange_classic", "mp_rr_canyonlands_staging")]
    [InlineData("[LOCAL-HOST] start lobby on mp_lobby in process", "lobby", "mp_lobby")]
    public void LocalHostChangeIsRead(string line, string playlist, string map)
    {
        Assert.True(HostReadyGate.TryParseLocalHostChange(line, out var gotPlaylist, out var gotMap));
        Assert.Equal((playlist, map), (gotPlaylist, gotMap));
    }

    [Theory]
    [InlineData("[LOCAL-HOST] switch survival_dev on mp_rr_one from Manage Local -- could not start")]
    [InlineData("[LOCAL-HOST] switch refused: a level change is already running")]
    [InlineData("[LOCAL-HOST] match on mp_rr_one ended, back to the lobby")]
    [InlineData("[LOCAL-HOST] start a;quit on mp_rr_one in process")]
    [InlineData("start survival_dev on mp_rr_one")]
    [InlineData(null)]
    public void OtherLinesAreNotAChange(string? line) =>
        Assert.False(HostReadyGate.TryParseLocalHostChange(line, out _, out _));

    [Fact]
    public void ReadyLineNamesItsMap()
    {
        Assert.True(HostReadyGate.TryParseReadyMap("Native(E):[R5F-HOST] ready mp_rr_one\n", out var map));
        Assert.Equal("mp_rr_one", map);
        Assert.False(HostReadyGate.TryParseReadyMap("[s21-dedi] ODL precache replay: 1 engine", out _));
        Assert.False(HostReadyGate.TryParseReadyMap("[R5F-HOST] ready", out _));
    }
}
