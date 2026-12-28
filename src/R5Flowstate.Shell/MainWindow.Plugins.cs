using System.IO;
using System.Windows;
using R5Flowstate.Content;

namespace R5Flowstate.Shell;

public sealed class PluginRowViewModel
{
    public required EngineInstalledMod Plugin { get; init; }
    public string Id => Plugin.Id;
    public string Version => Plugin.Version;
    public string Title => Plugin.ModFolder;
    public string Meta { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public bool ShowDisable { get; init; }
    public bool ShowApprove { get; init; }
    public bool ShowRetry { get; init; }
}

public partial class MainWindow
{
    bool _suppressEngineToggle;

    void OnPluginsRefresh(object sender, RoutedEventArgs e) => RefreshPlugins();

    void OnPluginDisable(object sender, RoutedEventArgs e)
    {
        var root = ModsInstallRoot();
        if (sender is not FrameworkElement { Tag: PluginRowViewModel row } || !ModsRootUsable(root))
            return;
        if (!EngineMods.RemoveApproval(root, row.Id, LogPlugins))
            LogPlugins("disable " + row.Id + " failed");
        RefreshPlugins();
    }

    void OnPluginApprove(object sender, RoutedEventArgs e)
    {
        var root = ModsInstallRoot();
        if (sender is not FrameworkElement { Tag: PluginRowViewModel row } || !ModsRootUsable(root) || !EnsureEngineConsent())
            return;
        EngineMods.ApproveManifest(root, row.Plugin.Manifest, DateTime.UtcNow.ToString("yyyy-MM-dd"), LogPlugins);
        RefreshPlugins();
    }

    void OnPluginRetry(object sender, RoutedEventArgs e)
    {
        var root = ModsInstallRoot();
        if (sender is not FrameworkElement { Tag: PluginRowViewModel row } || !ModsRootUsable(root))
            return;
        EngineMods.Retry(root, row.Id, LogPlugins);
        RefreshPlugins();
    }

    void LogPlugins(string line) => Log("Plugins: " + line);

    void SyncEngineToggle()
    {
        if (ChkAllowEngineMods is null)
            return;
        var root = ModsInstallRoot();
        _suppressEngineToggle = true;
        try
        {
            ChkAllowEngineMods.IsChecked = ModsRootUsable(root) && EngineMods.ReadPolicy(root).Enabled;
        }
        finally
        {
            _suppressEngineToggle = false;
        }
    }

    void OnAllowEngineModsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEngineToggle || ChkAllowEngineMods is null)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
        {
            SyncEngineToggle();
            return;
        }

        if (ChkAllowEngineMods.IsChecked == true)
            EnsureEngineConsent();
        else if (EngineMods.ReadPolicy(root).Enabled)
            EngineMods.SetEnabled(root, false, LogPlugins);
        SyncEngineToggle();
        RefreshPlugins();
    }

    bool AskPlugins(string text) =>
        MessageBox.Show(this, text, Loc.Get("tab_plugins"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    bool EnsureEngineConsent()
    {
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return false;
        if (EngineMods.ReadPolicy(root).Enabled)
            return true;
        if (!AskPlugins(Loc.Get("plugins_allow_confirm")))
            return false;
        EngineMods.SetEnabled(root, true, LogPlugins);
        SyncEngineToggle();
        return true;
    }

    /// <summary>A just installed mod that carries plugins: ask once whether they may run.</summary>
    void OfferPluginApproval(string root, string modFolder)
    {
        var waiting = EngineMods.Scan(root, LogPlugins)
            .Where(p => string.Equals(p.ModFolder, modFolder, StringComparison.OrdinalIgnoreCase) && !p.Approved && p.State != "changed")
            .ToList();
        if (waiting.Count == 0 || !AskPlugins(Loc.Format("plugins_install_ask", modFolder)))
            return;
        EngineMods.SetEnabled(root, true, LogPlugins);
        foreach (var plugin in waiting)
            EngineMods.ApproveManifest(root, plugin.Manifest, DateTime.UtcNow.ToString("yyyy-MM-dd"), LogPlugins);
        SyncEngineToggle();
    }

    readonly HashSet<string> _pluginPlayAsked = new(StringComparer.Ordinal);

    /// <summary>Before a match: ask once per plugin file about enabled mods whose plugin was never approved.</summary>
    void OfferPluginsBeforePlay(string root)
    {
        if (!ModsRootUsable(root))
            return;
        var enabled = ModsStore.EnabledIds(root).Select(id => id.Replace('.', '_').ToLowerInvariant() + "__").ToList();
        foreach (var folder in EngineMods.Scan(root, LogPlugins)
                     .Where(p => !p.Approved && p.State != "changed" && enabled.Any(ns => p.Id.StartsWith(ns, StringComparison.Ordinal)))
                     .Where(p => EngineMods.ReadQuarantine(root).All(q => q.Id != p.Id))
                     .Where(p => _pluginPlayAsked.Add(p.Id + string.Join(",", p.Manifest.Products.Values.Select(x => x.Sha256))))
                     .Select(p => p.ModFolder).Distinct().ToList())
            OfferPluginApproval(root, folder);
        RefreshPlugins();
    }

    void RefreshPlugins()
    {
        if (ListPlugins is null)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
        {
            SetPluginsStatus(Loc.Get("status_install_first"));
            return;
        }

        try
        {
            SyncEngineToggle();
            var policy = EngineMods.ReadPolicy(root);
            var quarantine = EngineMods.ReadQuarantine(root);
            var rows = EngineMods.Scan(root, LogPlugins).Select(p => new PluginRowViewModel
            {
                Plugin = p,
                Meta = p.Manifest.Products.Count == 0
                    ? p.Reason
                    : string.Join(" | ", p.Manifest.Products.Select(kv =>
                        Loc.Get(kv.Key == "client" ? "plugins_runs_client" : "plugins_runs_server") + " " + kv.Value.Sha256[..12])),
                Status = PluginStatus(p, policy, quarantine),
                ShowApprove = !p.Approved && p.State != "changed",
                ShowDisable = p.Approved,
                ShowRetry = quarantine.Any(q => q.Id == p.Id),
            }).ToList();
            ListPlugins.ItemsSource = rows;
            if (TxtPluginsEmpty is not null)
                TxtPluginsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetPluginsStatus(string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogPlugins(ex.Message);
            ListPlugins.ItemsSource = null;
            SetPluginsStatus(Loc.Format("plugins_status_failed", ex.Message));
        }
    }

    static string PluginStatus(EngineInstalledMod plugin, EnginePolicy policy, IReadOnlyList<EngineMods.QuarantineEntry> quarantine)
    {
        var q = quarantine.FirstOrDefault(e => e.Id == plugin.Id);
        if (q is not null)
            return Loc.Format("plugins_status_quarantined", q.Reason);
        if (plugin.State == "changed")
            return Loc.Get("plugins_status_changed");
        if (!policy.Enabled)
            return Loc.Get("plugins_off");
        return Loc.Get(plugin.Approved ? "plugins_on" : "plugins_status_unapproved");
    }

    void SetPluginsStatus(string text)
    {
        if (TxtPluginsStatus is not null)
            TxtPluginsStatus.Text = text;
    }
}
