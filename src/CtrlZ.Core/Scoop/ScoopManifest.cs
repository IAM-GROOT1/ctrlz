// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Runtime.InteropServices;
using System.Text.Json;

namespace CtrlZ.Core.Scoop;

/// <summary>One file a Scoop manifest downloads for an architecture.</summary>
/// <param name="FileName">The name Scoop gives it: the part after "#/" in the URL, or the URL's own name.</param>
public sealed record ScoopDownload(string Url, string Sha256, string FileName);

/// <summary>
/// The parts of a Scoop app manifest CTRL+Z reads. Scoop manifests may run PowerShell scripts;
/// CTRL+Z never runs those itself, so such an app needs Scoop.
/// </summary>
public sealed record ScoopManifest(
    string Name,
    string Version,
    string? Description,
    string? Homepage,
    IReadOnlyDictionary<string, IReadOnlyList<(string Url, string Hash)>> Downloads,
    bool HasScripts,
    bool HasDependencies)
{
    private const string Any = "any";

    public static ScoopManifest Parse(string name, string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement;
        var version = Text(root, "version") ?? throw new FormatException("The Scoop manifest has no version.");
        var downloads = new Dictionary<string, IReadOnlyList<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        if (Files(root) is { Count: > 0 } files)
        {
            downloads[Any] = files;
        }

        if (root.TryGetProperty("architecture", out var architectures) && architectures.ValueKind == JsonValueKind.Object)
        {
            foreach (var architecture in architectures.EnumerateObject())
            {
                if (Files(architecture.Value) is { Count: > 0 } own)
                {
                    downloads[architecture.Name] = own;
                }
            }
        }

        // Also anything Scoop unpacks in its own way: an Inno Setup or extract_to download is not the app itself.
        var scripts = new[] { "installer", "uninstaller", "pre_install", "post_install", "pre_uninstall", "post_uninstall", "psmodule", "innosetup", "extract_to" }
            .Any(key => Has(root, key) || architectures.ValueKind == JsonValueKind.Object &&
                        architectures.EnumerateObject().Any(architecture => Has(architecture.Value, key)));
        return new ScoopManifest(
            name, version, DescriptionOf(root), Text(root, "homepage"), downloads, scripts, Has(root, "depends"));
    }

    /// <summary>
    /// The one file CTRL+Z can install for this PC by itself, or null: the app runs scripts, needs
    /// other apps, has several files, or has no SHA-256 to check it with.
    /// </summary>
    public ScoopDownload? ChooseForDirectInstall(Architecture? osArchitecture = null)
    {
        if (HasScripts || HasDependencies)
        {
            return null;
        }

        var order = (osArchitecture ?? RuntimeInformation.OSArchitecture) switch
        {
            Architecture.Arm64 => new[] { "arm64", Any, "64bit", "32bit" },
            Architecture.X86 => ["32bit", Any],
            _ => ["64bit", Any, "32bit"]
        };
        foreach (var architecture in order)
        {
            if (!Downloads.TryGetValue(architecture, out var files))
            {
                continue;
            }

            if (files.Count != 1 || Sha256Of(files[0].Hash) is not { } sha)
            {
                return null;
            }

            var (url, fileName) = SplitRename(files[0].Url);
            var extension = Path.GetExtension(fileName).ToLowerInvariant();
            return extension is ".zip" or ".exe" ? new ScoopDownload(url, sha, fileName) : null;
        }

        return null;
    }

    /// <summary>"https://x/app.exe#/app.exe" downloads https://x/app.exe and names it app.exe.</summary>
    internal static (string Url, string FileName) SplitRename(string url)
    {
        var hash = url.IndexOf("#/", StringComparison.Ordinal);
        var plain = hash < 0 ? url : url[..hash];
        var name = hash < 0
            ? Uri.TryCreate(plain, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.LocalPath) : Path.GetFileName(plain)
            : url[(hash + 2)..];
        return (plain, name);
    }

    /// <summary>A plain or "sha256:" hash; Scoop also allows SHA-1, SHA-512 and MD5, which CTRL+Z does not check.</summary>
    internal static string? Sha256Of(string hash)
    {
        var value = hash.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[7..];
        }

        return value.Length == 64 && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : null;
    }

    private static List<(string, string)>? Files(JsonElement element)
    {
        var urls = Strings(element, "url");
        var hashes = Strings(element, "hash");
        if (urls.Count == 0)
        {
            return null;
        }

        // A missing hash stays empty, so such a file is never installed without Scoop.
        return urls.Select((url, index) => (url, index < hashes.Count ? hashes[index] : string.Empty)).ToList();
    }

    private static List<string> Strings(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList(),
            _ => []
        };
    }

    private static string? DescriptionOf(JsonElement root) =>
        root.TryGetProperty("description", out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString()
            : value.ValueKind == JsonValueKind.Array ? string.Join(" ", value.EnumerateArray().Select(item => item.ToString())) : null
            : null;

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Has(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null;
}
