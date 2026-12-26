using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using R5Flowstate.Spawn;

namespace R5Flowstate.Shell;

/// <summary>One mode in the Simple-mode rail. Backed by a family, so the maps it
/// offers may come from one playlist or from a dozen -- picking one resolves the
/// id to launch.</summary>
public sealed class ModeCardViewModel : INotifyPropertyChanged
{
    private bool _isSelected;
    private MapOption? _selectedMap;

    public ModeCardViewModel(
        string id,
        string group,
        string title,
        string blurb,
        IReadOnlyList<MapOption> maps,
        MapOption? selectedMap,
        bool mapIsPinned = false,
        string? fallbackPlaylistId = null,
        bool titleIsAuthored = false)
    {
        Id = id;
        Group = ModeGroups.Normalize(group);
        Title = titleIsAuthored ? title.Trim() : DisplayTitle(title);
        Blurb = blurb;
        Maps = maps;
        _selectedMap = selectedMap;
        MapIsPinned = mapIsPinned;
        FallbackPlaylistId = fallbackPlaylistId ?? id;
    }

    public const string LobbyPlaylistId = "lobby";
    public const string LobbyMapStem = "mp_lobby";
    // UI card id is not a +launchplaylist. Host it like every other local play.
    public const string LobbyLaunchPlaylist = "survival_dev";

    public static ModeCardViewModel FromFamily(
        ModeFamily family,
        IReadOnlyDictionary<string, string>? mapNames,
        string? rememberedStem)
    {
        var maps = family.Variants
            .Select(v => MapOption.FromVariant(v, mapNames))
            .ToList();

        MapOption? selected = null;
        if (!string.IsNullOrWhiteSpace(rememberedStem))
        {
            selected = maps.FirstOrDefault(m =>
                string.Equals(m.Stem, rememberedStem, StringComparison.OrdinalIgnoreCase));
        }
        selected ??= maps.FirstOrDefault();

        var locTitle = LocalizedTitleOrNull(family.Id);
        return new ModeCardViewModel(
            family.Id,
            family.Group,
            locTitle ?? family.Title,
            LocalizedBlurb(family.Id, family.Blurb),
            maps,
            selected,
            family.MapIsPinned,
            maps.FirstOrDefault()?.PlaylistId,
            locTitle is not null || family.TitleIsAuthored);
    }

    public static string LocalizedTitle(string id, string fallback) =>
        LocalizedTitleOrNull(id) ?? fallback;

    public static string LocalizedBlurb(string id, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(id) && Loc.TryGet("mode_blurb." + id, out var s))
            return s;
        return fallback;
    }

    public static string LocalizedMap(
        string stem,
        string? mapTitle,
        IReadOnlyDictionary<string, string>? names)
    {
        if (!string.IsNullOrWhiteSpace(mapTitle))
        {
            var slug = PlaylistCatalogLoader.SlugMapTitle(mapTitle);
            if (slug.Length > 0 && Loc.TryGet("map_title." + slug, out var byTitle))
                return byTitle;
            return mapTitle.Trim();
        }
        return MapOption.PlayerName(stem, names);
    }

    static string? LocalizedTitleOrNull(string id) =>
        !string.IsNullOrWhiteSpace(id) && Loc.TryGet("mode_title." + id, out var s)
            ? s
            : null;

    /// <summary>Playlist labels come out of localization shouted (#PL_FREE_ROAM
    /// resolves to "FREE ROAM"). A title that already has lowercase is left alone,
    /// so "1v1" and hand-written names survive.</summary>
    public static string DisplayTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var t = title.Trim();
        var sawLatin = false;
        foreach (var ch in t)
        {
            if (ch is >= 'a' and <= 'z')
                return t;
            if (ch is >= 'A' and <= 'Z')
                sawLatin = true;
        }
        if (!sawLatin)
            return t;
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(t.ToLowerInvariant());
    }

    public static bool IsLobbyPlaylist(string? id) =>
        string.Equals(id, LobbyPlaylistId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Family id. The settings key and the rail's selection identity --
    /// never a +launchplaylist, because a family spans several.</summary>
    public string Id { get; }

    public string Group { get; }

    public bool IsApex => string.Equals(Group, ModeGroups.Apex, StringComparison.Ordinal);

    /// <summary>Sort key that keeps each rail section contiguous.</summary>
    public int GroupRank => ModeGroups.Rank(Group);

    public string GroupTitle => Group switch
    {
        ModeGroups.Apex => Loc.Get("group_apex"),
        ModeGroups.Custom => Loc.Get("group_custom"),
        ModeGroups.Training => Loc.Get("group_training"),
        _ => Loc.Get("group_flowstate"),
    };

    public string Title { get; }
    public string Blurb { get; }
    public IReadOnlyList<MapOption> Maps { get; }

    /// <summary>Used when the family has no variants left to resolve against.</summary>
    public string FallbackPlaylistId { get; }

    /// <summary>The +launchplaylist for the map currently chosen.</summary>
    public string PlaylistId => SelectedMap?.PlaylistId is { Length: > 0 } id
        ? id
        : FallbackPlaylistId;

    /// <summary>The mode declares its own map, so the card shows it as a label.</summary>
    public bool MapIsPinned { get; }

    public string FixedMapLabel => Maps.Count > 0 ? Maps[0].DisplayName : string.Empty;

    /// <summary>Rail row trailing count. A pinned mode plays one map, so it shows
    /// no count at all rather than a meaningless \"1\".</summary>
    public string MapCountLabel => MapIsPinned || Maps.Count <= 1
        ? string.Empty
        : Maps.Count.ToString(CultureInfo.InvariantCulture);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public MapOption? SelectedMap
    {
        get => _selectedMap;
        set
        {
            if (ReferenceEquals(_selectedMap, value))
                return;
            if (_selectedMap is not null && value is not null &&
                string.Equals(_selectedMap.Stem, value.Stem, StringComparison.OrdinalIgnoreCase))
            {
                _selectedMap = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PlaylistId));
                return;
            }
            _selectedMap = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlaylistId));
        }
    }

    public string SelectedMapStem =>
        SelectedMap?.Stem ?? (Maps.Count > 0 ? Maps[0].Stem : string.Empty);

    /// <summary>Every word must hit the title, the id, the group, or a map.</summary>
    public bool MatchesQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        foreach (var token in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!FieldHas(token))
                return false;
        }
        return true;

        bool FieldHas(string token) =>
            Has(Title, token) || Has(Id, token) || Has(Blurb, token) ||
            Has(PlaylistId, token) || Has(FallbackPlaylistId, token) ||
            Has(GroupTitle, token) ||
            Maps.Any(m => Has(m.DisplayName, token) || Has(m.Stem, token) || Has(m.PlaylistId, token));

        static bool Has(string? hay, string needle) =>
            !string.IsNullOrEmpty(hay) &&
            hay.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Map stem with a player-facing display label, and the playlist that
/// runs the owning mode on it.</summary>
public sealed class MapOption
{
    public MapOption(string stem, string displayName, string playlistId = "", bool isMod = false)
    {
        IsMod = isMod;
        Stem = stem;
        DisplayName = displayName;
        PlaylistId = playlistId;
    }

    public string Stem { get; }
    public string DisplayName { get; }

    /// <summary>+launchplaylist for this mode on this map; empty for a bare stem.</summary>
    public string PlaylistId { get; }

    public bool IsMod { get; }

    public override string ToString() => DisplayName;

    /// <summary>S30.1 reuses some stems for other content, so its own titles are looked up first.</summary>
    public static bool UseS30Titles { get; set; }

    static bool TryLocalized(string stem, out string name) =>
        (UseS30Titles && Loc.TryGet("map_title.s30." + stem, out name))
        || Loc.TryGet("map_title." + stem, out name);

    /// <summary>
    /// "World's Edge  (mp_rr_desertlands_hu)" when the stem has a name,
    /// otherwise the stem alone. The stem stays visible either way -- it is what
    /// gets passed to +map and what a bug report needs to quote.
    /// </summary>
    public static string Label(string stem, IReadOnlyDictionary<string, string>? names)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return string.Empty;
        var s = stem.Trim();
        if (TryLocalized(s, out var localized))
            return $"{localized}  ({s})";
        if (names is not null && names.TryGetValue(s, out var friendly) &&
            !string.IsNullOrWhiteSpace(friendly))
        {
            return $"{friendly.Trim()}  ({s})";
        }
        return s;
    }

    /// <summary>Player-facing name: loc string, else a prettified stem.</summary>
    public static string PlayerName(string stem, IReadOnlyDictionary<string, string>? names)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return string.Empty;
        var s = stem.Trim();
        if (TryLocalized(s, out var localized))
            return localized;
        if (names is not null && names.TryGetValue(s, out var friendly) &&
            !string.IsNullOrWhiteSpace(friendly))
            return friendly.Trim();
        if (s.StartsWith("mp_rr_", StringComparison.OrdinalIgnoreCase))
            s = s[6..];
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.Replace('_', ' '));
    }

    public static MapOption FromStem(string stem, IReadOnlyDictionary<string, string>? names = null) =>
        new(stem, PlayerName(stem, names));

    /// <summary>
    /// The variant's own r5f_mode_map_title wins over the map's install name:
    /// Apex names the arena for the mode ("Fragment", "Estates"), and that is
    /// what the mode's players call it.
    /// </summary>
    public static MapOption FromVariant(ModeVariant v, IReadOnlyDictionary<string, string>? names) =>
        new(v.MapStem,
            ModeCardViewModel.LocalizedMap(v.MapStem, v.MapTitle, names),
            v.PlaylistId,
            v.IsMod);
}
