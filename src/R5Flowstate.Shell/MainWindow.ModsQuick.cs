using System.IO;
using System.Windows;
using System.Windows.Threading;
using R5Flowstate.Content;

namespace R5Flowstate.Shell;

/// <summary>Drop a mod zip on the window; turn every mod off and back on.</summary>
public partial class MainWindow
{
    // DragOver repeats while the pointer is held over the window, so silence means it left.
    const int ModDropHideMs = 300;

    DispatcherTimer? _modDropTimer;

    static List<string> DroppedZips(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return [];
        return paths.Where(p => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    void OnModDragOver(object sender, DragEventArgs e)
    {
        // Text dragged into a search box is not ours.
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Handled = true;
        var ok = !InstallGateLocked && DroppedZips(e).Count > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (!ok)
            return;

        PanelModDrop.Visibility = Visibility.Visible;
        if (_modDropTimer is null)
        {
            _modDropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ModDropHideMs) };
            _modDropTimer.Tick += (_, _) => HideModDrop();
        }
        _modDropTimer.Stop();
        _modDropTimer.Start();
    }

    void HideModDrop()
    {
        _modDropTimer?.Stop();
        PanelModDrop.Visibility = Visibility.Collapsed;
    }

    void OnModDrop(object sender, DragEventArgs e)
    {
        HideModDrop();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Handled = true;
        var zips = DroppedZips(e);
        if (zips.Count == 0 || InstallGateLocked)
            return;
        // Explorer waits for this handler, so the questions are asked after it returns.
        Dispatcher.BeginInvoke(() => _ = InstallDroppedModsAsync(zips));
    }

    async Task InstallDroppedModsAsync(IReadOnlyList<string> zips)
    {
        try
        {
            Activate();
            ApplySimpleTab(SimpleTab.Mods);
            OnModsSectionInstalled(this, new RoutedEventArgs());
            await RefreshModsPanelAsync().ConfigureAwait(true);
            await InstallModZipsAsync(ModsInstallRoot(), zips).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetModsStatus(Loc.Format("mods_install_failed", ex.Message));
        }
    }

    void PaintModsPause()
    {
        if (BtnModsPause is null)
            return;
        var root = ModsInstallRoot();
        var paused = ModsRootUsable(root) ? ModsStore.PausedMods(root).Count : 0;
        BtnModsPause.Visibility = paused > 0 || _modRows.Any(r => r.Enabled) ? Visibility.Visible : Visibility.Collapsed;
        BtnModsPause.Content = paused > 0 ? Loc.Format("mods_resume_all", paused) : Loc.Get("mods_pause_all");
        BtnModsPause.ToolTip = Loc.Get("tip_mods_pause_all");
    }

    async void OnModsPauseClick(object sender, RoutedEventArgs e)
    {
        var root = ModsInstallRoot();
        if (_modsBusy || !ModsRootUsable(root))
            return;
        try
        {
            var resume = ModsStore.PausedMods(root).Count > 0;
            foreach (var mod in resume ? ModsStore.ResumeAll(root) : ModsStore.PauseAll(root))
                SyncModPlugins(root, mod.FolderName, resume);
        }
        catch (Exception ex)
        {
            SetModsStatus(Loc.Format("mods_enable_failed", ex.Message));
            return;
        }
        await RefreshInstalledModsAsync().ConfigureAwait(true);
        UpdateGameRunningBar();
    }
}
