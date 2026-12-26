using R5Flowstate.Contracts;

namespace R5Flowstate.Content;

/// <summary>
/// Every hash an earlier release shipped for a path, read from the content
/// manifests this install already downloaded. A file that matches one is an old
/// official copy, not something the player wrote.
/// </summary>
sealed class ShippedFileHistory
{
    readonly string _installPath;
    Dictionary<string, HashSet<string>>? _hashes;

    public ShippedFileHistory(string installPath) => _installPath = installPath;

    public bool Contains(string path, string fullPath)
    {
        _hashes ??= Load();
        if (!_hashes.TryGetValue(OverlayPaths.Norm(path), out var shipped))
            return false;
        try
        {
            return shipped.Contains(ContentReconciler.HashFile(fullPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    Dictionary<string, HashSet<string>> Load()
    {
        var all = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(_installPath, ProductConstants.ContentCacheDirName, "manifests");
        if (!Directory.Exists(dir))
            return all;

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            ContentManifest manifest;
            try
            {
                manifest = ContentManifestIO.Load(file);
            }
            catch (Exception e)
            {
                ContentDiagnostics.Write($"Skipped old manifest {Path.GetFileName(file)}: {e.Message}");
                continue;
            }

            foreach (var f in manifest.Files)
            {
                if (!OverlayPaths.IsOverlayOwned(f.Path) && !OverlayPaths.IsOverlayOptional(f.Path))
                    continue;
                var key = OverlayPaths.Norm(f.Path);
                if (!all.TryGetValue(key, out var set))
                    all[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(f.Sha256);
            }
        }
        return all;
    }
}
