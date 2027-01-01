using System.IO.Compression;
using System.Text.RegularExpressions;
using Rxdk.Engine.Platform;

namespace Rxdk.Engine.Bootstrap;

/// <summary>
/// Downloads the RXDK host tools into the staged tools root. C# port of RXDK-VSCode
/// hostTools.ts installHostTools. Pulls the RXDK-Tools managed bundle (imagebld, xbcp,
/// xbox-launch, xboxdbg-bridge, xbwatson) plus xdvdfs (separate repo) for the current
/// platform. Layout matches the VS Code extension so both share one …/RXDK/tools.
/// </summary>
public static partial class HostToolsInstaller
{
    private const string RxdkToolsRepo = "Team-Resurgent/RXDK-Tools";
    private const string XdvdfsRepo = "Team-Resurgent/xdvdfs";

    /// <summary>
    /// Host tools that must be present for RXDK to build, pack, and deploy. Mirrors
    /// scripts/required-tools.txt / hostTools.ts REQUIRED_HOST_TOOLS.
    /// </summary>
    public static readonly string[] RequiredHostTools =
    {
        "imagebld", "bundler", "xactbld", "xsasm", "xbcp", "xbox-launch", "xboxdbg-bridge", "xbwatson", "xdvdfs",
    };

    /// <summary>Marker file recording which RXDK-Tools release version is installed.</summary>
    private const string VersionMarkerFile = "VERSION";

    /// <summary>True when every required tool exists in the staged tools root.</summary>
    public static bool IsInstalled()
    {
        var root = RxdkPaths.GetStagedToolsRoot();
        return RequiredHostTools.All(t =>
            File.Exists(Path.Combine(root, RxdkPaths.HostToolExecutableName(t))));
    }

    /// <summary>
    /// The installed host-tools version, from the VERSION marker written at install time.
    /// Null when tools aren't installed or predate the marker.
    /// </summary>
    public static string? GetInstalledVersion()
    {
        var path = Path.Combine(RxdkPaths.GetStagedToolsRoot(), VersionMarkerFile);
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    [GeneratedRegex(@"(^|/)tools/(?<rel>.+)$")]
    private static partial Regex ToolsEntryRegex();

    /// <summary>
    /// Where a file of the RXDK-Tools archive goes under the tools root: everything inside its
    /// tools/ folder, keeping subfolders (tools/cmake/Platform/XboxOG.cmake lands in
    /// cmake/Platform/), or null for anything else.
    /// </summary>
    internal static string? ToolsArchiveTarget(string entryName)
    {
        var m = ToolsEntryRegex().Match(entryName.Replace('\\', '/'));
        return m.Success ? m.Groups["rel"].Value : null;
    }

    // xdvdfs ships a per-OS build (windows x64, linux x64, macos x64/arm64). The engine now
    // runs under VS Code on Linux/macOS as well as VS20XX on Windows, so pick the asset for the
    // current platform rather than always the Windows variant. (Upstream ships no arm64 Windows
    // or arm64 Linux build; those hosts fall back to the x64 asset.)
    private static string XdvdfsAssetPrefix()
    {
        var arm64 = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture
                        == System.Runtime.InteropServices.Architecture.Arm64;
        // arm64 hosts need the explicit -arm64- asset (only present once xdvdfs ships it).
        // x64 keeps the legacy bare "xdvdfs-{os}-" prefix, which also StartsWith-matches the
        // newer "xdvdfs-{os}-x64-" name and sorts above "-arm64-", so it works with both the
        // current release (bare) and a future normalized one without a flag day.
        if (OperatingSystem.IsWindows()) return arm64 ? "xdvdfs-windows-arm64-" : "xdvdfs-windows-";
        if (OperatingSystem.IsMacOS()) return arm64 ? "xdvdfs-macos-arm64-" : "xdvdfs-macos-x64-";
        return arm64 ? "xdvdfs-linux-arm64-" : "xdvdfs-linux-";
    }

    /// <summary>
    /// Download + extract host tools into the staged root. <paramref name="hostToolsTag"/> /
    /// <paramref name="xdvdfsTag"/> pin releases (null = latest). Returns the tools root.
    /// </summary>
    public static async Task<string> InstallAsync(
        string? hostToolsTag = null,
        string? xdvdfsTag = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var root = RxdkPaths.GetStagedToolsRoot();
        Directory.CreateDirectory(root);

        // Clear any ".old-*" leftovers from a previous update that ran while a tool was in use.
        SweepStaleUpdates(root);

        // 1. RXDK-Tools managed bundle.
        log?.Invoke("Resolving RXDK-Tools release…");
        var toolsRelease = await GitHubReleases.FetchReleaseAsync(RxdkToolsRepo, hostToolsTag, ct);
        var toolsAsset = GitHubReleases.RequireAsset(
            toolsRelease, $"rxdk-managed-{RxdkPaths.ToolRid}.zip", RxdkToolsRepo);
        log?.Invoke($"RXDK: host tools {toolsRelease.TagName} → {root}");
        var wrote = await DownloadAndExtractAsync(
            toolsAsset.BrowserDownloadUrl, root,
            // Everything inside the archive's tools/ dir (dist/rxdk-managed-<rid>/tools/...).
            ToolsArchiveTarget,
            "RXDK-Tools", log, ct);
        log?.Invoke($"RXDK: extracted {wrote} file(s) from RXDK-Tools");

        // 2. xdvdfs (separate repo).
        log?.Invoke("Resolving xdvdfs release…");
        var xdvdfsRelease = await GitHubReleases.FetchReleaseAsync(XdvdfsRepo, xdvdfsTag, ct);
        var prefix = XdvdfsAssetPrefix();
        var xdvdfsAsset = xdvdfsRelease.Assets
            .Where(a => a.Name.StartsWith(prefix, StringComparison.Ordinal)
                        && a.Name.EndsWith(".zip", StringComparison.Ordinal)
                        && !a.Name.StartsWith("xdvdfs-fsd-", StringComparison.Ordinal))
            .OrderByDescending(a => a.Name, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"xdvdfs {xdvdfsRelease.TagName} has no asset matching \"{prefix}*.zip\"");
        log?.Invoke($"RXDK: xdvdfs {xdvdfsRelease.TagName} ({xdvdfsAsset.Name})");
        var xdvdfsName = RxdkPaths.HostToolExecutableName("xdvdfs");
        await DownloadAndExtractAsync(
            xdvdfsAsset.BrowserDownloadUrl, root,
            name => PosixBasename(name) == xdvdfsName ? xdvdfsName : null,
            "xdvdfs", log, ct);

        var missing = RequiredHostTools
            .Where(t => !File.Exists(Path.Combine(root, RxdkPaths.HostToolExecutableName(t))))
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Host tools install incomplete — missing: {string.Join(", ", missing)}");

        // Record which version we installed so the tool window can compare current vs available.
        // Prefer a published VERSION asset (a clean semver like v1.0.0); fall back to the tag.
        try
        {
            var versionAsset = toolsRelease.Assets.FirstOrDefault(
                a => string.Equals(a.Name, "VERSION", StringComparison.OrdinalIgnoreCase));
            var version = versionAsset is not null
                ? await GitHubReleases.GetAssetTextAsync(versionAsset, ct)
                : toolsRelease.TagName;
            if (!string.IsNullOrWhiteSpace(version))
                File.WriteAllText(Path.Combine(root, VersionMarkerFile), version.Trim());
        }
        catch { /* marker is best-effort; never fail the install over it */ }

        log?.Invoke($"RXDK: host tools ready at {root}");
        return root;
    }

    private static async Task<int> DownloadAndExtractAsync(
        string url, string destRoot, Func<string, string?> pick, string label,
        Action<string>? log, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"rxdk-hosttool-{Guid.NewGuid():N}.zip");
        try
        {
            log?.Invoke($"Downloading {label}…");
            await DownloadFile.DownloadToPathAsync(url, tmp, progress: null, ct: ct);

            log?.Invoke($"Extracting {label}…");
            var wrote = 0;
            using (var archive = ZipFile.OpenRead(tmp))
            {
                foreach (var entry in archive.Entries)
                {
                    // Directory entries have empty Name; entry.FullName is forward-slashed.
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var normalized = entry.FullName.Replace('\\', '/');
                    if (pick(normalized) is not { } relative) continue;

                    var target = ResolveTarget(destRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    ExtractOverwriteResilient(entry, target);
                    wrote++;
                }
            }
            if (wrote == 0)
                throw new InvalidOperationException($"No matching files found inside the {label} archive");
            return wrote;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Extract <paramref name="entry"/> to <paramref name="target"/>, overwriting even when the
    /// existing file is locked by a running process. Updating tools while a host tool
    /// (xbox-launch, xbWatson, the debug bridge, Neighborhood) is still running would otherwise
    /// fail with a sharing violation. On NTFS a running executable can still be *renamed*, so we
    /// move the in-use file aside and write the new one in its place; the orphaned .old file is
    /// deleted once its process exits (swept on the next install).
    /// </summary>
    internal static void ExtractOverwriteResilient(ZipArchiveEntry entry, string target)
    {
        try
        {
            ExtractStamped(entry, target, overwrite: true);
            return;
        }
        catch (IOException) when (File.Exists(target))
        {
            // Fall through to the rename-aside path below.
        }

        var aside = $"{target}.old-{Guid.NewGuid():N}";
        try
        {
            File.Move(target, aside);
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"Could not update {Path.GetFileName(target)} — it is in use (Visual Studio may " +
                "have launched it). Close and reopen Visual Studio, then run the update again.", ex);
        }

        try
        {
            ExtractStamped(entry, target, overwrite: false);
        }
        catch
        {
            try { File.Move(aside, target); } catch { /* leave aside file; original is gone */ }
            throw;
        }
        // The aside file is the still-running tool, so we don't try to delete it here — it's
        // cleaned by SweepStaleUpdates at the start of the next install, once that process exits.
    }

    /// <summary>
    /// Extract <paramref name="entry"/> and date the file now. A zip entry's time is a local time
    /// with no zone, and the release zips are built in UTC, so keeping it dates files in the future
    /// west of UTC. Ninja then never considers a build that depends on them up to date.
    /// </summary>
    private static void ExtractStamped(ZipArchiveEntry entry, string target, bool overwrite)
    {
        entry.ExtractToFile(target, overwrite);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
    }

    /// <summary>
    /// Delete stale ".old-*" files left by a previous in-use update (best-effort). Called once at
    /// the start of an install: by then any tool that held a lock last time has almost certainly
    /// exited, so the leftover deletes cleanly. Only touches the ".old-&lt;guid&gt;" copies we create
    /// when overwriting a locked tool; anything still locked is simply skipped and swept next time.
    /// </summary>
    private static void SweepStaleUpdates(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var stale in Directory.EnumerateFiles(root, "*.old-*"))
        {
            try { File.Delete(stale); } catch { /* still locked; swept next install */ }
        }
    }

    /// <summary>
    /// The path a picked archive entry is written to: <paramref name="relative"/> under
    /// <paramref name="destRoot"/>. An entry that would land outside it (a "..") is refused.
    /// </summary>
    internal static string ResolveTarget(string destRoot, string relative)
    {
        var root = Path.GetFullPath(destRoot);
        var target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException($"Archive entry {relative} would extract outside {root}");
        return target;
    }

    private static string PosixBasename(string p)
    {
        var slash = p.LastIndexOf('/');
        return slash >= 0 ? p[(slash + 1)..] : p;
    }
}
