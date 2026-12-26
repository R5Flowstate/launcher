using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using R5Flowstate.Contracts;
using R5Flowstate.Spawn;

namespace R5Flowstate.Shell;

/// <summary>
/// Local play on one process: the game's own exe hosts the lobby and every local
/// match, so there is one window and one console. A separate server is only for
/// hosting online, a password, or the Advanced tab.
/// </summary>
public partial class MainWindow
{
    const string ListenHostMarker = "local_host_start";

    bool _listenSession;
    string _listenProbeKey = string.Empty;
    bool _listenProbeResult;

    /// <summary>A client older than this launcher cannot take a match request, so it keeps the separate server.</summary>
    async Task<bool> UseListenHostAsync(string root)
    {
        if (!_settings.SimpleMode || IsDediHostOnlineOn() || IsPasswordProtectOn())
            return false;
        if (!ProcessSpawner.PreflightRole(root, LaunchRole.Dedicated, false).Ok)
            return false;

        var dll = Path.Combine(root, GameBuilds.IsS30(root) ? "client_s30.dll" : "client.dll");
        var info = new FileInfo(dll);
        if (!info.Exists)
            return false;
        var key = dll + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        if (key == _listenProbeKey)
            return _listenProbeResult;

        var found = await Task.Run(() =>
            File.ReadAllBytes(dll).AsSpan().IndexOf(Encoding.ASCII.GetBytes(ListenHostMarker)) >= 0).ConfigureAwait(true);
        _listenProbeKey = key;
        _listenProbeResult = found;
        Log("Listen host " + (found ? "available in " : "not in ") + Path.GetFileName(dll));
        return found;
    }

    // Goes onto the client command line as its own token: letters, digits and '_' only.
    static bool IsPlainLaunchName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 64
        && name.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_');

    async Task StartListenSessionAsync(string root, string playlist, string map)
    {
        if (_listenSession && SteerListenSession(playlist, map))
            return;

        DisarmHostedMatch();
        var killed = await Task.Run(() => ProcessSpawner.KillAll(root)).ConfigureAwait(true);
        if (killed > 0)
            Log($"Play: killed {killed} prior process(es)");
        await Task.Run(ProcessSpawner.KillAllDediImages).ConfigureAwait(true);
        DropLocalRcon();
        ResetClientConsoleForNewSession();

        var args = BuildClientArgs(includeConnect: false).ToList();
        args.Add("-local_boot");
        args.Add("-local_tickrate");
        args.Add(EffectiveTickRate.ToString(CultureInfo.InvariantCulture));
        if (_settings.Cheats)
        {
            args.Add("-local_cheats");
            args.Add("1");
        }
        if (!IsLobbyStem(map))
        {
            if (!IsPlainLaunchName(playlist) || !IsPlainLaunchName(map))
            {
                Log($"Local match refused: playlist or map name is not a plain identifier ({playlist} / {map}).");
                return;
            }
            args.Add("-local_playlist");
            args.Add(playlist);
            args.Add("-local_map");
            args.Add(map);
        }

        var result = SpawnRoleResult(LaunchRole.Client, args, quiet: true);
        if (!result.Ok)
        {
            SetSimpleError(Loc.Get("status_generic_error"));
            Log("Play failed: " + (result.Error ?? "client spawn failed"));
            return;
        }

        _listenSession = true;
        _livePlaylist = playlist;
        _liveMap = map;
        _lastClientPid = result.ProcessId;
        _replayClientPid = null;
        _localPlayClientPid = result.ProcessId;
        _localPlayClientModsStamp = ModListStamp(root);
        Log($"[Play] one process: {playlist} on {map}, client pid={result.ProcessId}");
        UpdateKillButtons();
        SetSimpleStatus(Loc.Get("status_playing"));
        MaybeOpenConsoleForLaunch();
    }

    bool SteerListenSession(string playlist, string map)
    {
        if (!ClientIsSteerable()
            || !LocalRcon.IsSafeIdentifier(playlist.ToLowerInvariant())
            || !LocalRcon.IsSafeIdentifier(map.ToLowerInvariant())
            || _consoleClient?.TryWriteCommand($"local_host_start {playlist} {map}") != true)
            return false;

        _livePlaylist = playlist;
        _liveMap = map;
        Log($"[Play] one process: switching to {playlist} on {map}");
        SetSimpleStatus(Loc.Format("status_changing_map", MapDisplayName(map)));
        RefreshSimplePlayButton();
        return true;
    }

    bool ListenChangePending()
    {
        var map = _selectedMode?.SelectedMapStem;
        var playlist = _selectedMode?.PlaylistId;
        if (string.IsNullOrWhiteSpace(map) || string.IsNullOrWhiteSpace(playlist))
            return false;
        if (IsLobbyStem(map))
            return !IsLobbyStem(_liveMap ?? string.Empty);
        return !string.Equals(playlist, _livePlaylist, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(map, _liveMap, StringComparison.OrdinalIgnoreCase);
    }

    void OnListenChangeMap()
    {
        var map = _selectedMode?.SelectedMapStem;
        var playlist = _selectedMode?.PlaylistId;
        if (string.IsNullOrWhiteSpace(map) || string.IsNullOrWhiteSpace(playlist) || !SteerListenSession(playlist, map))
            SetSimpleStatus(Loc.Get("status_change_map_pick"));
    }

    /// <summary>The match can also change from inside the game: its lobby's Play button or Manage Local.</summary>
    void NoteListenLine(string line)
    {
        if (!_listenSession || !HostReadyGate.TryParseLocalHostChange(line, out var playlist, out var map))
            return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_listenSession)
                FollowLiveMatch(playlist, map);
        });
    }

    /// <summary>A separate server's ready line names the map only, so the mode is taken to be unchanged.</summary>
    void NoteDediMapLine(string line)
    {
        if (!HostReadyGate.TryParseReadyMap(line, out var map))
            return;
        Dispatcher.BeginInvoke(() =>
        {
            // During boot or our own change, another map's ready line is a step on the way.
            if (_localRcon is null || _quickPlayBusy || _changeMapBusy || _pendingChangeMap is not null
                || string.IsNullOrEmpty(_livePlaylist))
                return;
            FollowLiveMatch(_livePlaylist, map);
        });
    }

    /// <summary>
    /// Shows the running match as the pick. The echo of a change this launcher asked for
    /// matches what is already live, so it never undoes a newer pick.
    /// </summary>
    void FollowLiveMatch(string playlist, string map)
    {
        if (string.Equals(playlist, _livePlaylist, StringComparison.OrdinalIgnoreCase)
            && string.Equals(map, _liveMap, StringComparison.OrdinalIgnoreCase))
            return;

        _livePlaylist = playlist;
        _liveMap = map;
        Log($"[Play] game moved to {playlist} on {map}");
        SelectLiveMatch(playlist, map);
        RefreshSimplePlayButton();
    }

    void SelectLiveMatch(string playlist, string map)
    {
        bool Runs(MapOption m) => string.Equals(m.Stem, map, StringComparison.OrdinalIgnoreCase);
        bool RunsMode(MapOption m) => Runs(m)
            && string.Equals(m.PlaylistId, playlist, StringComparison.OrdinalIgnoreCase);

        // The open mode wins a tie; a lobby has its own card whatever playlist it runs.
        var cards = _modeCards.OrderBy(c => ReferenceEquals(c, _selectedMode) ? 0 : 1).ToList();
        var card = IsLobbyStem(map)
            ? cards.FirstOrDefault(c => IsLobbyStem(c.SelectedMapStem))
            : cards.FirstOrDefault(c => c.Maps.Any(RunsMode)) ?? cards.FirstOrDefault(c => c.Maps.Any(Runs));
        if (card is null)
            return;

        var option = card.Maps.FirstOrDefault(RunsMode) ?? card.Maps.FirstOrDefault(Runs);
        if (!ReferenceEquals(card, _selectedMode))
            SelectModeCard(card, persist: false);
        if (option is not null)
            ShowMapPick(option);
        if (PanelBasicPicker?.Visibility == Visibility.Visible)
            EnsureBasicPickerTiles();
        BindConsoleMapPicker();
        QueueLoadscreen();
        StartMissingThumbs();
        PersistSettingsFromUi();
    }
}
