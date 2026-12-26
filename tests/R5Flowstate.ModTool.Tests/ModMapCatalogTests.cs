using R5Flowstate.Spawn;
using Xunit;

namespace R5Flowstate.ModToolTests;

public sealed class ModMapCatalogTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "r5f-mod-maps-" + Guid.NewGuid().ToString("N"));

    const string Base = """
        playlists { Playlists {
          survival { vars { max_players 60 } }
          survival_dev { inherit survival vars { r5f_mode 1 r5f_mode_order 10 r5f_mode_group apex r5f_mode_family freeroam r5f_mode_family_title "Free Roam" r5f_mode_title "FREE ROAM" }
            gamemodes { survival { maps { mp_rr_one 1 } } } }
          ffa_one { inherit survival vars { r5f_mode 1 r5f_mode_order 50 r5f_mode_group apex r5f_mode_family ffa r5f_mode_family_title "FFA" r5f_mode_title "FFA One" r5f_mode_map mp_rr_one }
            gamemodes { freedm { maps { mp_rr_one 1 } } } }
          ffa_two { inherit survival vars { r5f_mode 1 r5f_mode_order 51 r5f_mode_group apex r5f_mode_family ffa r5f_mode_title "FFA Two" r5f_mode_map mp_rr_two }
            gamemodes { freedm { maps { mp_rr_two 1 } } } }
          anymap { inherit survival vars { r5f_mode 1 r5f_mode_order 60 r5f_mode_title "Any Map" } }
        } }
        """;

    public ModMapCatalogTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "platform"));
        Directory.CreateDirectory(Path.Combine(_root, "platform", "maps"));
        File.WriteAllText(Path.Combine(_root, "platform", "playlists_r5_patch.txt"), Base);
        foreach (var m in new[] { "mp_rr_one", "mp_rr_two" })
            File.WriteAllText(Path.Combine(_root, "platform", "maps", m + ".bsp"), "x");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    ModPlaylistSource Mod(string id, string[] maps, string playlists)
    {
        var dir = Path.Combine(_root, "mods", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "playlists_r5_patch.txt"), "playlists { Playlists { " + playlists + " } }");
        return new ModPlaylistSource { Id = id, Folder = dir, Maps = maps };
    }

    static string Pl(string id, string inherit, string mod, string map, string extra) =>
        $"{id} {{ inherit {inherit} vars {{ for_mod \"{mod}\" {extra} }} gamemodes {{ survival {{ maps {{ {map} 1 }} }} }} }} ";

    PlaylistCatalog Load(params ModPlaylistSource[] mods) => PlaylistCatalogLoader.Load(_root, mods: mods);

    [Fact]
    public void Map_mod_joins_free_roam_and_ffa_with_its_own_playlists()
    {
        var c = Load(Mod("A.Pit", new[] { "mp_a_pit" },
            Pl("pit_ffa", "ffa_one", "A.Pit", "mp_a_pit", "r5f_mode_family ffa r5f_mode_family_title \"FFA: Pit\" r5f_mode_title \"FFA: Pit\" map_name \"The Pit\"") +
            Pl("pit", "survival_dev", "A.Pit", "mp_a_pit", "r5f_mode_title \"Halo 3: The Pit\" map_name \"The Pit\"")));

        Assert.DoesNotContain(c.Families, f => f.Group == ModeGroups.Custom);
        var roam = c.FindFamily("freeroam")!;
        Assert.Equal("Free Roam", roam.Title);
        Assert.Equal("pit", roam.FindVariant("mp_a_pit")!.PlaylistId);
        Assert.True(roam.Variants[^1].IsMod);
        Assert.False(roam.Variants[0].IsMod);
        var ffa = c.FindFamily("ffa")!;
        Assert.Equal("FFA", ffa.Title);
        Assert.Equal(3, ffa.Variants.Count);
        Assert.Equal("pit_ffa", ffa.Variants[^1].PlaylistId);
        Assert.Equal("Halo 3: The Pit", c.MapNames["mp_a_pit"]);
        Assert.DoesNotContain("mp_a_pit", c.MapChoicesForMode("anymap"));
    }

    [Fact]
    public void New_mode_stays_custom_and_its_map_is_open_to_free_roam()
    {
        var c = Load(Mod("B.Race", new[] { "mp_b_race" },
            Pl("race", "survival_dev", "B.Race", "mp_b_race", "r5f_mode_family race r5f_mode_title \"Race\" map_name \"Track\"")));

        Assert.Equal("Race", Assert.Single(c.Families, f => f.Group == ModeGroups.Custom).Title);
        var v = c.FindFamily("freeroam")!.FindVariant("mp_b_race")!;
        Assert.True(v.IsMod);
        Assert.Equal(PlaylistCatalog.FreeRoamPlaylist, v.PlaylistId);
    }

    [Fact]
    public void Mod_cannot_take_over_a_base_map()
    {
        var c = Load(Mod("C.Bad", new[] { "mp_rr_one" },
            Pl("bad", "ffa_one", "C.Bad", "mp_rr_one", "r5f_mode_family ffa r5f_mode_title \"Mine\"")));

        Assert.Equal("ffa_one", c.FindFamily("ffa")!.FindVariant("mp_rr_one")!.PlaylistId);
        Assert.Equal("FFA", c.FindFamily("ffa")!.Title);
    }

    [Fact]
    public void Without_mods_nothing_is_marked()
    {
        var c = Load();
        Assert.All(c.Families.SelectMany(f => f.Variants), v => Assert.False(v.IsMod));
    }
}
