using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using R5Flowstate.Contracts;

namespace R5Flowstate.Shell;

/// <summary>
/// The Basic shell: Play, Mods and Servers only. Everything else sits behind the
/// header's More button (Settings, Full launcher). The panels themselves are the
/// Simple shell's; only chrome and the Basic Play surface differ.
/// </summary>
public partial class MainWindow
{
    private bool IsBasicLayout => _settings.ShellMode == LauncherLayout.Basic;

    private void ApplyBasicChrome()
    {
        var basic = IsBasicLayout;
        static void Vis(UIElement? el, bool show)
        {
            if (el is not null)
                el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        Vis(BtnTabLeaderboards, !basic);
        Vis(BtnTabReplays, !basic);
        Vis(BtnTabConsole, !basic);
        Vis(BtnTabNews, !basic);
        Vis(BtnTabAdvanced, !basic);
        Vis(BtnTabToolSettings, !basic);
        Vis(BtnBasicMore, basic);
        Vis(BtnFooterNotes, basic);

        Vis(BtnModsSectionPlugins, !basic);
        Vis(BtnModsShare, !basic);
        Vis(BtnModsRefresh, !basic);
        Vis(TxtModsOrderHint, !basic);

        Vis(SegServersBuild, !basic);
        Vis(BtnServersClientOptions, !basic);
        if (basic && PanelServersClientOptions is not null)
            PanelServersClientOptions.Visibility = Visibility.Collapsed;

        // Basic reads Play, Mods, Servers.
        if (PanelNavTabs is not null && BtnTabMods is not null && BtnTabServers is not null)
        {
            PanelNavTabs.Children.Remove(BtnTabMods);
            PanelNavTabs.Children.Remove(BtnTabServers);
            if (basic)
            {
                PanelNavTabs.Children.Insert(1, BtnTabMods);
                PanelNavTabs.Children.Insert(2, BtnTabServers);
            }
            else
            {
                PanelNavTabs.Children.Insert(1, BtnTabServers);
                PanelNavTabs.Children.Insert(4, BtnTabMods);
            }
        }

        if (!basic && PanelBasicPicker is not null)
            PanelBasicPicker.Visibility = Visibility.Collapsed;
    }

    private void PaintLayoutSegments()
    {
        PaintSegment(BtnLayoutBasic, IsBasicLayout);
        PaintSegment(BtnLayoutSimple, !IsBasicLayout);
        if (BtnHeaderLayout is not null)
            BtnHeaderLayout.ToolTip = Loc.Format("tip_cycle_layout",
                Loc.Get(IsBasicLayout ? "layout_basic" : "layout_standard"),
                Loc.Get(IsBasicLayout ? "layout_standard" : "layout_basic"));
    }

    private void OnToggleLayoutClick(object sender, RoutedEventArgs e) =>
        ApplyShellMode(IsBasicLayout ? LauncherLayout.Simple : LauncherLayout.Basic, persist: true);

    private void OnLauncherLayoutClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse(tag, out LauncherLayout mode))
            return;
        if (_settings.ShellMode == mode)
            return;
        ApplyShellMode(mode, persist: true);
    }

    private void OnBasicMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn)
            return;

        var itemStyle = (Style)FindResource("DarkMenuItem");
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = btn,
            Placement = PlacementMode.Bottom,
        };
        MenuItem Item(string key, Action act)
        {
            var mi = new MenuItem { Header = Loc.Get(key), Style = itemStyle };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
            return mi;
        }

        Item("header_settings", () => ApplySimpleTab(SimpleTab.Settings)).IsEnabled = !InstallGateLocked;
        menu.Items.Add(new Separator { Style = (Style)FindResource("DarkMenuSeparator") });
        Item("basic_full_launcher", () => ApplyShellMode(LauncherLayout.Simple, persist: true));
        menu.IsOpen = true;
    }

    private void OnBasicOpenPicker(object sender, RoutedEventArgs e)
    {
        if (PanelBasicPicker is null)
            return;
        var opening = PanelBasicPicker.Visibility != Visibility.Visible;
        ClearMapSearch();
        PanelBasicPicker.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening)
            EnsureBasicPickerTiles();
        else
            _thumbCts?.Cancel();
    }

    private void OnBasicPickerClose(object sender, RoutedEventArgs e)
    {
        if (PanelBasicPicker is not null)
            PanelBasicPicker.Visibility = Visibility.Collapsed;
        _thumbCts?.Cancel();
    }

    private void OnBasicModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ModeCardViewModel card })
            return;
        if (!ReferenceEquals(card, _selectedMode))
            SelectModeCard(card, persist: true);
        if (PanelBasicPicker?.Visibility == Visibility.Visible)
            EnsureBasicPickerTiles();
    }

    private void EnsureBasicPickerTiles()
    {
        if (_selectedMode is null)
            return;
        if (!ReferenceEquals(_tileMode, _selectedMode) || !TilesMatch(_selectedMode.Maps))
            BuildMapTiles();
        if (TxtBasicPickerTitle is not null)
            TxtBasicPickerTitle.Text = Loc.Format("basic_picker_maps", _selectedMode.Title, _mapTiles.Count);
        StartMissingThumbs();
    }
}
