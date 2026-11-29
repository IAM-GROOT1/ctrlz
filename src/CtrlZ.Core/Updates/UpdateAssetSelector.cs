// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

namespace CtrlZ.Core.Updates;

/// <summary>Which artifact an update must download for the copy that is running.</summary>
public enum UpdateInstallKind
{
    /// <summary>Installed by the Inno Setup installer: update with the new Setup.exe.</summary>
    Installed,

    /// <summary>Standalone single exe: update by replacing the exe.</summary>
    Portable
}

/// <summary>Which processor a build is for. A copy only ever updates to a build of its own kind.</summary>
public enum UpdateArchitecture
{
    X64,
    Arm64
}

public sealed record UpdateAssetSelection(UpdateAsset Asset, string ExpectedName);

/// <summary>
/// Chooses the one correct asset for a release. Selection is by exact name, because the
/// build produces <c>CTRL+Z-Setup-&lt;version&gt;.exe</c> and
/// <c>CTRL+Z-Portable-&lt;version&gt;.exe</c> for x64, and the same names ending in
/// <c>-arm64.exe</c> for ARM64; nothing is guessed by heuristic.
/// </summary>
public static class UpdateAssetSelector
{
    public const string SetupPrefix = "CTRL+Z-Setup-";
    public const string PortablePrefix = "CTRL+Z-Portable-";
    public const string ChecksumsFileName = "SHA256SUMS.txt";

    /// <summary>Hosts a GitHub release asset may legitimately redirect to.</summary>
    private static readonly string[] AllowedHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "github-releases.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private static readonly string[] ForeignArchitectureTokens = ["arm64", "aarch64", "x86", "win32", "arm", "x64", "amd64"];

    /// <summary>The suffix an ARM64 asset carries before <c>.exe</c>.</summary>
    public const string Arm64Suffix = "-arm64";

    /// <summary>The build this process is. An x64 copy running under emulation on ARM64 stays x64.</summary>
    public static UpdateArchitecture Current =>
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? UpdateArchitecture.Arm64
            : UpdateArchitecture.X64;

    private static string Suffix(UpdateArchitecture architecture) =>
        architecture == UpdateArchitecture.Arm64 ? Arm64Suffix : string.Empty;

    public static string SetupName(SemanticVersion version, UpdateArchitecture architecture) =>
        $"{SetupPrefix}{version}{Suffix(architecture)}.exe";

    public static string PortableName(SemanticVersion version, UpdateArchitecture architecture) =>
        $"{PortablePrefix}{version}{Suffix(architecture)}.exe";

    public static string ExpectedName(UpdateInstallKind kind, SemanticVersion version, UpdateArchitecture architecture) =>
        kind == UpdateInstallKind.Installed ? SetupName(version, architecture) : PortableName(version, architecture);

    public static bool TrySelect(
        ReleaseInfo release,
        UpdateInstallKind kind,
        UpdateArchitecture architecture,
        out UpdateAssetSelection? selection,
        out string error) =>
        TrySelectByName(release, ExpectedName(kind, release.Version, architecture), architecture, out selection, out error);

    public const string CliPrefix = "ctrlz-";

    /// <summary>File name of the command line's release asset, <c>ctrlz-&lt;version&gt;[-arm64].exe</c>.</summary>
    public static string CliName(SemanticVersion version, UpdateArchitecture architecture) =>
        $"{CliPrefix}{version}{Suffix(architecture)}.exe";

    /// <summary>
    /// The command line asset of this exact release, with the same checks as the app's own asset.
    /// Used to update a portable <c>ctrlz.exe</c> that sits next to the portable app.
    /// </summary>
    public static bool TrySelectCli(
        ReleaseInfo release,
        UpdateArchitecture architecture,
        out UpdateAssetSelection? selection,
        out string error) =>
        TrySelectByName(release, CliName(release.Version, architecture), architecture, out selection, out error);

    private static bool TrySelectByName(
        ReleaseInfo release,
        string expected,
        UpdateArchitecture architecture,
        out UpdateAssetSelection? selection,
        out string error)
    {
        selection = null;
        error = string.Empty;

        var asset = release.Assets.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, expected, StringComparison.OrdinalIgnoreCase));

        if (asset is null)
        {
            error = DescribeMissing(release, expected, architecture);
            return false;
        }

        if (!asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            error = $"The release asset '{asset.Name}' is not an executable.";
            return false;
        }

        if (HasForeignArchitecture(asset.Name, architecture))
        {
            error = $"The release asset '{asset.Name}' is not an {Describe(architecture)} build.";
            return false;
        }

        if (asset.Size <= 0)
        {
            error = $"The release did not declare a size for '{asset.Name}', so it cannot be verified.";
            return false;
        }

        if (!IsAllowedDownloadUrl(asset.DownloadUrl, out error))
        {
            return false;
        }

        selection = new UpdateAssetSelection(asset, expected);
        return true;
    }

    public static UpdateAsset? FindChecksumsAsset(ReleaseInfo release) =>
        release.Assets.FirstOrDefault(asset =>
            string.Equals(asset.Name, ChecksumsFileName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// HTTPS only, and only GitHub's own hosts. Anything else is refused so a tampered
    /// release cannot point the updater at an arbitrary server.
    /// </summary>
    public static bool IsAllowedDownloadUrl(string? url, out string error)
    {
        error = string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            error = "The release asset does not have a valid download URL.";
            return false;
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "The release asset is not served over HTTPS.";
            return false;
        }

        var host = uri.Host;
        var allowed = AllowedHosts.Any(candidate =>
            host.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase));

        if (!allowed)
        {
            error = $"The release asset is hosted on '{host}', which is not a GitHub download host.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// True when a name mentions a processor other than <paramref name="architecture"/>. The
    /// <c>-arm64.exe</c> ending an ARM64 build is required to have is not counted.
    /// </summary>
    public static bool HasForeignArchitecture(string name, UpdateArchitecture architecture)
    {
        var lower = name.ToLowerInvariant();
        if (architecture == UpdateArchitecture.Arm64)
        {
            var ending = Arm64Suffix + ".exe";
            if (!lower.EndsWith(ending, StringComparison.Ordinal))
            {
                return true;
            }

            lower = lower[..^ending.Length];
        }

        foreach (var token in ForeignArchitectureTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Describe(UpdateArchitecture architecture) =>
        architecture == UpdateArchitecture.Arm64 ? "ARM64" : "x64";

    private static string DescribeMissing(ReleaseInfo release, string expected, UpdateArchitecture architecture)
    {
        var prefix = expected.StartsWith(SetupPrefix, StringComparison.OrdinalIgnoreCase) ? SetupPrefix
            : expected.StartsWith(CliPrefix, StringComparison.OrdinalIgnoreCase) ? CliPrefix
            : PortablePrefix;

        var nearMatches = release.Assets
            .Where(asset => asset.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (nearMatches.Count > 0)
        {
            var listed = string.Join(", ", nearMatches.Select(asset => asset.Name));
            if (nearMatches.All(asset => HasForeignArchitecture(asset.Name, architecture)))
            {
                return $"Release {release.Version} has no {Describe(architecture)} build ({listed}). " +
                       $"This copy of CTRL+Z needs the {Describe(architecture)} build.";
            }

            return $"Release {release.Version} does not contain '{expected}'. It contains: {listed}.";
        }

        return $"Release {release.Version} does not contain '{expected}'.";
    }
}
