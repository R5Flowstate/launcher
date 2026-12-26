using R5Flowstate.Content;
using R5Flowstate.Contracts;

namespace R5Flowstate.Shell;

public sealed class PluginRowViewModel
{
    public CuratedPlugin? Plugin { get; init; }
    public string Id { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Meta { get; init; } = string.Empty;
    public string Caps { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string NativeNote { get; init; } = string.Empty;
    public bool ShowNativeNote { get; init; }
    public bool ShowInstall { get; init; }
    public bool ShowEnable { get; init; }
    public bool ShowDisable { get; init; }
    public bool ShowRemove { get; init; }
    public bool ShowApprove { get; init; }
    public bool ShowRetry { get; init; }
    public bool Removed { get; init; }
    public bool IsCommunity { get; init; }
    public bool IsEngine { get; init; }
    public EngineInstalledMod? EngineInstalled { get; init; }
}

public partial class MainWindow
{
    bool _pluginsBusy;
    bool _suppressEngineToggle;
    bool _sessionPluginsForceRelaunch;

    void OnPluginsRefresh(object sender, System.Windows.RoutedEventArgs e) => _ = RefreshPluginsAsync();

    void OnPluginInstall(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
            _ = InstallPluginRowAsync(row);
    }

    void OnPluginEnable(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
            _ = SetPluginEnabledAsync(row, enabled: true);
    }

    void OnPluginDisable(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
            _ = SetPluginEnabledAsync(row, enabled: false);
    }

    void OnPluginRemove(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
            _ = RemovePluginRowAsync(row);
    }

    void OnPluginApprove(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
            _ = ApproveEngineRowAsync(row);
    }

    void OnPluginRetry(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: PluginRowViewModel row })
        {
            var root = ModsInstallRoot();
            if (!ModsRootUsable(root))
                return;
            EngineMods.Retry(root, row.IsEngine ? row.Id : null, line => Log("Engine mods: " + line));
            _ = RefreshPluginsAsync();
        }
    }

    void OnPluginEngineInstall(object sender, System.Windows.RoutedEventArgs e)
    {
        _ = InstallEngineFromFileAsync();
    }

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

    void OnAllowEngineModsChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_suppressEngineToggle || ChkAllowEngineMods is null)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
        {
            SyncEngineToggle();
            return;
        }
        var wanted = ChkAllowEngineMods.IsChecked == true;
        if (wanted == EngineMods.ReadPolicy(root).Enabled)
            return;
        if (wanted && System.Windows.MessageBox.Show(this, Loc.Get("engine_mods_allow_confirm"), Loc.Get("engine_mods_allow"),
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
        {
            SyncEngineToggle();
            return;
        }

        EngineMods.SetEnabled(root, wanted, line => Log("Engine mods: " + line));
        Log("Engine mods: " + (wanted ? "allowed" : "blocked"));
        SyncEngineToggle();
    }

    bool EnsureEngineConsent()
    {
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return false;
        if (EngineMods.ReadPolicy(root).Enabled)
            return true;
        if (System.Windows.MessageBox.Show(this, Loc.Get("engine_mods_allow_confirm"), Loc.Get("engine_mods_allow"),
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            return false;
        EngineMods.SetEnabled(root, true, line => Log("Engine mods: " + line));
        SyncEngineToggle();
        return true;
    }

    async Task InstallEngineFromFileAsync()
    {
        if (_pluginsBusy)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return;
        if (!EnsureEngineConsent())
            return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Engine mod package (*.zip)|*.zip", Multiselect = false };
        if (dlg.ShowDialog(this) != true)
            return;
        if (System.Windows.MessageBox.Show(this, Loc.Get("engine_mods_install_confirm"), Loc.Get("engine_mods_unreviewed_badge"),
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            return;
        _pluginsBusy = true;
        try
        {
            var date = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var err = EngineMods.InstallFromFile(root, dlg.FileName, date, line => Log("Engine mods: " + line));
            SetPluginsStatus(err is null ? Loc.Get("engine_mods_install_ok") : Loc.Format("engine_mods_install_failed", err));
        }
        finally
        {
            _pluginsBusy = false;
        }
        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task ApproveEngineRowAsync(PluginRowViewModel row)
    {
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root) || row.EngineInstalled is null)
            return;
        if (!EnsureEngineConsent())
            return;
        _pluginsBusy = true;
        try
        {
            var date = DateTime.UtcNow.ToString("yyyy-MM-dd");
            EngineMods.ApproveManifest(root, row.EngineInstalled.Manifest, date, line => Log("Engine mods: " + line));
        }
        finally
        {
            _pluginsBusy = false;
        }
        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task<bool> RefreshPluginsForPlayAsync(string root)
    {
        if (!ModsRootUsable(root))
            return true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await CuratedCatalog.LoadAsync(root, refresh: true, cts.Token,
                log: line => Log("Plugins: " + line)).ConfigureAwait(true);
            return true;
        }
        catch (CuratedListException ex) when (ex.Code == "plugin_list_copy")
        {
            Log("Plugins: " + ex.Message);
            var text = Loc.Format("plugins_status_failed", ex.Message);
            SetPluginsStatus(text);
            if (_settings.SimpleMode)
                SetSimpleStatus(text);
            else
            {
                SetError(text);
                System.Windows.MessageBox.Show(this, text, Loc.Get("tab_plugins"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }

            return false;
        }
        catch (Exception ex)
        {
            Log("Plugins: list refresh failed: " + ex.Message);
            return true;
        }
    }

    async Task RefreshPluginsAsync()
    {
        if (ListPlugins is null || _pluginsBusy)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
        {
            SetPluginsStatus(Loc.Get("status_install_first"));
            return;
        }

        _pluginsBusy = true;
        try
        {
            SyncEngineToggle();
            var list = await CuratedCatalog.LoadAsync(root, refresh: true, CancellationToken.None,
                log: line => Log("Plugins: " + line)).ConfigureAwait(true);
            EngineMods.ReconcileRevoked(root, list, DateTime.UtcNow.ToString("yyyy-MM-dd"), line => Log("Engine mods: " + line));
            var engineState = EngineMods.Scan(root, line => Log("Engine mods: " + line));
            var enginePolicy = EngineMods.ReadPolicy(root);
            var quarantine = EngineMods.ReadQuarantine(root);
            var enabled = new HashSet<string>(PluginEnablement.Read(root), StringComparer.Ordinal);
            var community = new Dictionary<string, CommunityPluginRecord>(StringComparer.Ordinal);
            foreach (var rec in CommunityPlugins.Read(root, line => Log("Plugins: " + line)))
                community[rec.Id + "@" + rec.Version] = rec;
            var rows = new List<PluginRowViewModel>();
            var shown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var plugin in list.Plugins.OrderBy(p => p.Id, StringComparer.Ordinal)
                         .ThenByDescending(p => p.Version, Comparer<string>.Create(ModVersion.Compare)))
            {
                var pin = plugin.Id + "@" + plugin.Version;
                if (plugin.Tier == "engine")
                {
                    shown.Add("engine:" + pin);
                    var installedEngine = engineState.FirstOrDefault(e => e.Id == plugin.Id);
                    var revokedEngine = list.IsPluginRevoked(plugin.Id, plugin.Version);
                    var products = string.Join(", ", plugin.EngineProducts.Select(p => p.Product + " " + p.Sha256[..12]));
                    rows.Add(new PluginRowViewModel
                    {
                        Plugin = plugin,
                        Id = plugin.Id,
                        Version = plugin.Version,
                        Title = plugin.Id,
                        Meta = Loc.Get("engine_mods_reviewed_badge") + " | " + Loc.Get("engine_mods_built") + " | " + products,
                        Caps = plugin.EngineProducts.Count > 0 ? Loc.Format("engine_mods_products", products) + " | " + Loc.Format("engine_mods_hash", plugin.EngineProducts[0].Sha256) : string.Empty,
                        Status = revokedEngine ? Loc.Get("plugins_removed") : installedEngine is not null ? EngineRowStatus(installedEngine, enginePolicy, quarantine) : string.Empty,
                        Removed = revokedEngine,
                        IsEngine = true,
                        EngineInstalled = installedEngine,
                        ShowInstall = !revokedEngine && installedEngine is null,
                        ShowApprove = !revokedEngine && installedEngine is not null && !installedEngine.Approved && installedEngine.State != "changed",
                        ShowDisable = !revokedEngine && installedEngine is not null && installedEngine.Approved,
                        ShowRemove = installedEngine is not null || revokedEngine,
                        ShowRetry = quarantine.Any(q => q.Id == plugin.Id),
                    });
                    continue;
                }
                shown.Add(pin);
                var removed = list.IsPluginRevoked(plugin.Id, plugin.Version);
                var installed = PluginInstaller.IsInstalled(root, plugin);
                var on = installed && enabled.Contains(pin) && !removed;
                rows.Add(PluginRow(plugin, installed, on, removed));
            }

            foreach (var eng in engineState)
            {
                if (engineState.Any() && list.Plugins.Any(p => p.Tier == "engine" && p.Id == eng.Id))
                    continue;
                var products = eng.Manifest.Products.Count > 0
                    ? string.Join(", ", eng.Manifest.Products.Select(kv => kv.Key + " " + kv.Value.Sha256[..12]))
                    : string.Empty;
                var q = quarantine.FirstOrDefault(x => x.Id == eng.Id);
                rows.Add(new PluginRowViewModel
                {
                    Id = eng.Id,
                    Version = eng.Version,
                    Title = eng.Id,
                    Meta = Loc.Get("engine_mods_unreviewed_badge") + " | " + products,
                    Caps = eng.Manifest.Products.Count > 0 ? Loc.Format("engine_mods_products", products) : eng.Reason,
                    Status = EngineRowStatus(eng, enginePolicy, quarantine),
                    IsEngine = true,
                    EngineInstalled = eng,
                    ShowApprove = !eng.Approved && eng.State != "changed",
                    ShowRemove = true,
                    ShowRetry = q is not null,
                });
                if (q is not null)
                    SetPluginsStatus(Loc.Format("engine_mods_status_quarantined", q.Id, q.Reason));
            }

            foreach (var file in PluginInstaller.Scan(root, line => Log("Plugins: " + line)))
            {
                if (file.Tier == "engine")
                    continue;
                var pin = file.Id + "@" + file.Version;
                if (!shown.Add(pin))
                    continue;
                if (community.TryGetValue(pin, out var rec))
                {
                    var revoked = list.IsPluginRevoked(file.Id, file.Version);
                    var on = enabled.Contains(pin) && !revoked;
                    var tier = file.Tier == "native" ? Loc.Get("plugins_tier_native") : Loc.Get("plugins_tier_wasm");
                    rows.Add(new PluginRowViewModel
                    {
                        Id = file.Id,
                        Version = file.Version,
                        Title = file.Id,
                        Meta = Loc.Get("plugins_community") + " | " + tier,
                        Caps = PluginCapsText(rec.Caps, rec.Hosts),
                        Status = revoked ? Loc.Get("plugins_removed") : on ? Loc.Get("plugins_on") : string.Empty,
                        Removed = revoked,
                        IsCommunity = true,
                        ShowEnable = !revoked && !on,
                        ShowDisable = !revoked && on,
                        ShowRemove = true,
                    });
                    continue;
                }

                rows.Add(new PluginRowViewModel
                {
                    Id = file.Id,
                    Version = file.Version,
                    Title = file.Id,
                    Status = Loc.Get("plugins_removed"),
                    Meta = file.Version,
                    Removed = true,
                    ShowRemove = true,
                });
            }

            ListPlugins.ItemsSource = rows;
            if (TxtPluginsEmpty is not null)
                TxtPluginsEmpty.Visibility = rows.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            SetPluginsStatus(Loc.Format("plugins_status_n", rows.Count));
        }
        catch (Exception ex)
        {
            Log("Plugins: " + ex.Message);
            ListPlugins.ItemsSource = null;
            if (TxtPluginsEmpty is not null)
                TxtPluginsEmpty.Visibility = System.Windows.Visibility.Visible;
            SetPluginsStatus(Loc.Format("plugins_status_failed", ex.Message));
        }
        finally
        {
            _pluginsBusy = false;
        }
    }

    static string EngineRowStatus(EngineInstalledMod eng, EnginePolicy policy, IReadOnlyList<EngineMods.QuarantineEntry> quarantine)
    {
        var q = quarantine.FirstOrDefault(e => e.Id == eng.Id);
        if (q is not null)
            return Loc.Format("engine_mods_status_quarantined", q.Id, q.Reason);
        if (eng.State == "changed")
            return Loc.Get("engine_mods_status_changed");
        if (eng.Approved && policy.Enabled)
            return Loc.Get("engine_mods_status_approved");
        if (!policy.Enabled)
            return Loc.Get("engine_mods_off");
        return Loc.Get("engine_mods_status_unapproved");
    }

    async Task InstallEngineRowAsync(PluginRowViewModel row)
    {
        if (_pluginsBusy || row.Plugin is null || row.Plugin.Tier != "engine")
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return;
        if (!EnsureEngineConsent())
            return;
        _pluginsBusy = true;
        try
        {
            var err = await EngineMods.InstallReviewedAsync(root, row.Plugin, handler: null, CancellationToken.None,
                DateTime.UtcNow.ToString("yyyy-MM-dd"), line => Log("Engine mods: " + line)).ConfigureAwait(true);
            SetPluginsStatus(err is null ? Loc.Get("engine_mods_install_ok") : Loc.Format("engine_mods_install_failed", err));
        }
        catch (Exception ex)
        {
            Log("Engine mods: " + ex.Message);
            SetPluginsStatus(Loc.Format("engine_mods_install_failed", ex.Message));
        }
        finally
        {
            _pluginsBusy = false;
        }
        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task InstallPluginRowAsync(PluginRowViewModel row)
    {
        if (row.IsEngine)
        {
            await InstallEngineRowAsync(row).ConfigureAwait(true);
            return;
        }
        if (_pluginsBusy || row.Plugin is null || row.Removed)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return;
        _pluginsBusy = true;
        try
        {
            SetPluginsStatus(Loc.Get("plugins_install") + " " + row.Id);
            await PluginInstaller.InstallAsync(root, row.Plugin, handler: null, CancellationToken.None,
                line => Log("Plugins: " + line)).ConfigureAwait(true);
            SetPluginsStatus(Loc.Format("plugins_install_ok", row.Id));
        }
        catch (Exception ex)
        {
            Log("Plugins: " + ex.Message);
            SetPluginsStatus(Loc.Format("plugins_install_failed", row.Id, ex.Message));
        }
        finally
        {
            _pluginsBusy = false;
        }

        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task SetPluginEnabledAsync(PluginRowViewModel row, bool enabled)
    {
        if (_pluginsBusy || row.Removed)
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return;
        _pluginsBusy = true;
        try
        {
            if (row.IsEngine)
            {
                var err = EngineMods.RemoveApproval(root, row.Id, line => Log("Engine mods: " + line));
                if (!err)
                    Log("Engine mods: disable " + row.Id + " failed");
            }
            else if (!enabled)
            {
                PluginEnablement.Disable(root, row.Id);
            }
            else if (row.Plugin is not null)
            {
                var list = await CuratedCatalog.LoadAsync(root, refresh: false, CancellationToken.None,
                    log: line => Log("Plugins: " + line)).ConfigureAwait(true);
                var err = PluginEnablement.TryEnable(root, row.Plugin, list);
                if (err is not null)
                {
                    SetPluginsStatus(Loc.Format("plugins_enable_failed", row.Id));
                    Log("Plugins: enable " + row.Id + " " + err);
                }
            }
            else if (row.IsCommunity)
            {
                var list = await CuratedCatalog.LoadAsync(root, refresh: false, CancellationToken.None,
                    log: line => Log("Plugins: " + line)).ConfigureAwait(true);
                var err = CommunityInstalls.EnableCommunityPlugin(root, row.Id, row.Version, list);
                if (err is not null)
                {
                    SetPluginsStatus(Loc.Format("plugins_enable_failed", row.Id));
                    Log("Plugins: enable " + row.Id + " " + err);
                }
            }
        }
        catch (Exception ex)
        {
            Log("Plugins: " + ex.Message);
            SetPluginsStatus(ex.Message);
        }
        finally
        {
            _pluginsBusy = false;
        }

        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task RemovePluginRowAsync(PluginRowViewModel row)
    {
        if (_pluginsBusy || string.IsNullOrEmpty(row.Id))
            return;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return;
        _pluginsBusy = true;
        try
        {
            var err = row.IsEngine
                ? EngineMods.Uninstall(root, row.Id, line => Log("Engine mods: " + line))
                : PluginInstaller.Uninstall(root, row.Id, line => Log("Plugins: " + line));
            if (err is not null)
                SetPluginsStatus(err);
        }
        catch (Exception ex)
        {
            Log("Plugins: " + ex.Message);
            SetPluginsStatus(ex.Message);
        }
        finally
        {
            _pluginsBusy = false;
        }

        await RefreshPluginsAsync().ConfigureAwait(true);
    }

    async Task<bool> EnsureJoinPluginsAsync(ServerListing listing)
    {
        if (listing.RequiredPlugins.Count == 0)
            return true;
        var root = ModsInstallRoot();
        if (!ModsRootUsable(root))
            return true;

        CuratedList list;
        try
        {
            SetBrowserStatus(Loc.Get("plugins_join_checking"));
            list = await CuratedCatalog.LoadAsync(root, refresh: true, CancellationToken.None,
                log: line => Log("Plugins: " + line)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log("Plugins: " + ex.Message);
            System.Windows.MessageBox.Show(this, Loc.Get("plugins_join_unavailable"), Loc.Get("tab_plugins"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return true;
        }

        var enabled = new HashSet<string>(PluginEnablement.Read(root), StringComparer.Ordinal);
        var rows = new List<ModPlanRow>();
        var toInstall = new List<CuratedPlugin>();
        var toEnable = new List<CuratedPlugin>();
        var seenRaw = new HashSet<string>(StringComparer.Ordinal);
        var seenPin = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var raw in listing.RequiredPlugins)
        {
            if (!seenRaw.Add(raw))
                continue;
            var plugin = PickClientPlugin(list, raw);
            if (plugin is not null && !seenPin.Add(plugin.Id + "@" + plugin.Version))
                continue;
            if (plugin is null)
            {
                rows.Add(new ModPlanRow
                {
                    Name = raw,
                    Detail = Loc.Get("plugins_join_skip"),
                    Tag = Loc.Get("plugins_join_skipped"),
                    TagKind = "off",
                    SizeText = "-",
                });
                Log("Plugins: not installing " + raw);
                continue;
            }

            var pin = plugin.Id + "@" + plugin.Version;
            if (PluginInstaller.IsInstalled(root, plugin))
            {
                if (!enabled.Contains(pin))
                    toEnable.Add(plugin);
                rows.Add(new ModPlanRow
                {
                    Name = plugin.Id,
                    Detail = plugin.Version,
                    Tag = Loc.Get("plugins_join_have"),
                    TagKind = "on",
                    SizeText = "-",
                });
                continue;
            }

            toInstall.Add(plugin);
            bytes += Math.Max(0, plugin.ArtifactSize);
            rows.Add(new ModPlanRow
            {
                Name = plugin.Id,
                Detail = PluginCapsText(plugin.Caps),
                Tag = Loc.Get("plugins_join_install"),
                TagKind = "new",
                SizeText = FormatBytes(plugin.ArtifactSize),
            });
        }

        if (toInstall.Count == 0 && toEnable.Count == 0)
            return true;

        var server = string.IsNullOrWhiteSpace(listing.Name) ? Loc.Get("join_server") : listing.Name;
        var ok = ModPlanWindow.Ask(this, new ModPlanSpec
        {
            Kicker = Loc.Get("plugins_join_kicker"),
            Headline = Loc.Format("plugins_join_headline", server),
            Body = Loc.Get("plugins_join_body"),
            Rows = rows,
            PrimaryText = Loc.Get("plugins_join_primary"),
            DownloadBytes = toInstall.Count > 0 ? bytes : -1,
            NeededBytes = bytes,
            FreeBytes = -1,
        });
        if (!ok)
        {
            SetBrowserStatus(Loc.Get("plugins_join_cancelled"));
            return false;
        }

        var changed = false;
        foreach (var plugin in toInstall)
        {
            try
            {
                await PluginInstaller.InstallAsync(root, plugin, handler: null, CancellationToken.None,
                    line => Log("Plugins: " + line)).ConfigureAwait(true);
                toEnable.Add(plugin);
                changed = true;
            }
            catch (Exception ex)
            {
                Log("Plugins: " + ex.Message);
                System.Windows.MessageBox.Show(this,
                    Loc.Format("plugins_install_failed", plugin.Id, ex.Message),
                    Loc.Get("tab_plugins"),
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                if (changed)
                    _sessionPluginsForceRelaunch = true;
                return false;
            }
        }

        foreach (var plugin in toEnable)
        {
            var err = PluginEnablement.TryEnable(root, plugin, list);
            if (err is null)
            {
                changed = true;
                continue;
            }

            Log("Plugins: enable " + plugin.Id + " " + err);
            SetBrowserStatus(Loc.Format("plugins_enable_failed", plugin.Id));
            if (changed)
                _sessionPluginsForceRelaunch = true;
            return false;
        }

        if (changed)
            _sessionPluginsForceRelaunch = true;
        return true;
    }

    static CuratedPlugin? PickClientPlugin(CuratedList list, string raw)
    {
        var at = raw.IndexOf('@');
        var id = at < 0 ? raw : raw[..at];
        var version = at < 0 ? null : raw[(at + 1)..];
        if (version is not null)
        {
            var exact = list.FindPlugin(id, version);
            return exact is not null && exact.ClientInstallable ? exact : null;
        }

        CuratedPlugin? best = null;
        foreach (var plugin in list.Plugins)
        {
            if (plugin.Id != id || list.IsPluginRevoked(plugin.Id, plugin.Version) || !plugin.ClientInstallable)
                continue;
            if (best is null || ModVersion.Compare(plugin.Version, best.Version) > 0)
                best = plugin;
        }

        return best;
    }

    static PluginRowViewModel PluginRow(CuratedPlugin plugin, bool installed, bool enabled, bool removed)
    {
        var tier = plugin.Tier == "native" ? Loc.Get("plugins_tier_native") : Loc.Get("plugins_tier_wasm");
        var realm = plugin.Realm switch
        {
            "client" => Loc.Get("plugins_realm_client"),
            "both" => Loc.Get("plugins_realm_both"),
            _ => Loc.Get("plugins_realm_server"),
        };
        var native = plugin.Tier == "native" && plugin.FirstParty;
        return new PluginRowViewModel
        {
            Plugin = plugin,
            Id = plugin.Id,
            Version = plugin.Version,
            Title = plugin.Id,
            Meta = tier + " | " + realm,
            Caps = PluginCapsText(plugin.Caps),
            Status = removed ? Loc.Get("plugins_removed") : enabled ? Loc.Get("plugins_on") : string.Empty,
            NativeNote = native ? Loc.Get("plugins_native_first_party") : string.Empty,
            ShowNativeNote = native,
            Removed = removed,
            ShowInstall = !removed && !installed,
            ShowEnable = !removed && installed && !enabled,
            ShowDisable = !removed && enabled,
            ShowRemove = installed || removed,
        };
    }

    static string PluginCapsText(IReadOnlyList<string> caps, IReadOnlyList<string>? hosts = null)
    {
        var parts = new List<string>();
        foreach (var cap in caps)
        {
            var sentence = cap switch
            {
                "log" => Loc.Get("plugins_cap_log"),
                "convars" => Loc.Get("plugins_cap_convars"),
                "script" => Loc.Get("plugins_cap_script"),
                "events" => Loc.Get("plugins_cap_events"),
                "usercmd" => Loc.Get("plugins_cap_usercmd"),
                "entities" => Loc.Get("plugins_cap_entities"),
                "net" => Loc.Get("plugins_cap_net"),
                "storage" => Loc.Get("plugins_cap_storage"),
                "files" => Loc.Get("plugins_cap_files"),
                "timers" => Loc.Get("plugins_cap_timers"),
                "http" => Loc.Get("plugins_cap_http"),
                _ => string.Empty,
            };
            if (sentence.Length > 0)
                parts.Add(sentence);
        }

        if (hosts is not null)
            parts.Add(Loc.Format("plugins_hosts", hosts.Count == 0 ? Loc.Get("n_a") : string.Join(", ", hosts)));
        return string.Join("; ", parts);
    }

    void SetPluginsStatus(string text)
    {
        if (TxtPluginsStatus is not null)
            TxtPluginsStatus.Text = text;
    }
}
