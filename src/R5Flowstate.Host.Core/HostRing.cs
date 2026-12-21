using R5Flowstate.Contracts;

namespace R5Flowstate.Host;

public enum HostRing
{
    Live,
    Playtest,
}

public static class HostRings
{
    public const string CdnBase = "https://cdn.r5flowstate.org";

    /// <summary>Flip when channel/dedicated/s30-playtest.json is published.</summary>
    public const bool S30PlaytestPublished = false;

    public const string S30PlaytestRefusal =
        "There is no S30 playtest channel yet (channel/dedicated/s30-playtest.json). Use the live ring.";

    public static string DedicatedChannelUrl(GameBuild game, HostRing ring) =>
        CdnBase + "/channel/dedicated/" + (game == GameBuild.S30 ? "s30-" : string.Empty) + Name(ring) + ".json";

    public static string Name(HostRing ring) => ring == HostRing.Playtest ? "playtest" : "live";

    public static string Name(GameBuild game) => game == GameBuild.S30 ? "s30" : "s21";

    public static bool RingAvailable(GameBuild game, HostRing ring) =>
        game != GameBuild.S30 || ring != HostRing.Playtest || S30PlaytestPublished;

    public static bool TryParse(string? text, out HostRing ring)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "live":
                ring = HostRing.Live;
                return true;
            case "playtest":
                ring = HostRing.Playtest;
                return true;
            default:
                ring = HostRing.Live;
                return false;
        }
    }

    public static bool TryParseGame(string? text, out GameBuild game)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "s21":
                game = GameBuild.S21;
                return true;
            case "s30":
                game = GameBuild.S30;
                return true;
            default:
                game = GameBuild.S21;
                return false;
        }
    }
}
