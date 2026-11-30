// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>
/// Keeps the AGPL-3.0 app and the Elastic License 2.0 <c>pro/</c> folder apart (see LICENSING.md).
/// Do not weaken these tests: code may go into <c>pro/</c>, or be combined with the app, only after
/// the maintainer says the legally reviewed terms for that are published.
/// </summary>
public class LicenseBoundaryTests
{
    // SHA-256 of the official license texts, with LF line endings.
    private const string AgplSha256 = "0d96a4ff68ad6d4b6f1f30f713b18d5184912ba8dd389f86aa7710db079abcb0";
    private const string ElasticSha256 = "48255018b41fc0e965b1115af7e6779bc218bb8a6747d561da800d5022622aa2";

    private static readonly string[] SourceExtensions = [".cs", ".xaml", ".ps1", ".iss"];
    private static readonly string[] BuildExtensions = [".csproj", ".props", ".targets", ".sln", ".slnx", ".ps1", ".iss", ".yml", ".yaml"];

    // Build output and local folders that are not part of the repository.
    private static readonly string[] SkippedFolders = ["bin", "obj", ".git", ".vs", ".tools", "artifacts", "dist", "node_modules", "TestResults"];

    // A path into the folder: "pro/", "..\pro\", "$(Root)pro/", but not "repro/" or "CtrlZ-pro/".
    private static readonly Regex ProPath = new(@"(?<![A-Za-z0-9_-])pro[\\/]", RegexOptions.IgnoreCase);

    // The folder as a separate argument, for example Join-Path $root "pro".
    private static readonly Regex ProArgument = new(@"[""']pro[""']", RegexOptions.IgnoreCase);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CTRL+Z.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not find the repository root above the test output.");
    }

    private static IEnumerable<string> Files(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(folder))
        {
            if (SkippedFolders.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var file in Files(child))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<string> FilesOutsidePro(string root, string[] extensions)
    {
        var pro = Path.Combine(root, "pro") + Path.DirectorySeparatorChar;
        return Files(root).Where(file =>
            !file.StartsWith(pro, StringComparison.OrdinalIgnoreCase) &&
            extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase));
    }

    private static string Sha256WithLf(string path)
    {
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static bool RefersToPro(string text) => ProPath.IsMatch(text) || ProArgument.IsMatch(text);

    [Fact]
    public void Both_license_texts_are_the_official_unmodified_ones()
    {
        var root = RepoRoot();

        Assert.Equal(AgplSha256, Sha256WithLf(Path.Combine(root, "LICENSE")));
        Assert.Equal(ElasticSha256, Sha256WithLf(Path.Combine(root, "pro", "LICENSE")));
    }

    [Fact]
    public void Every_source_file_outside_the_Pro_folder_is_marked_AGPL()
    {
        var root = RepoRoot();
        var sources = FilesOutsidePro(root, SourceExtensions).ToList();
        var unmarked = sources
            .Where(file => !File.ReadLines(file).Take(5).Any(line =>
                line.Contains("SPDX-License-Identifier: AGPL-3.0-only", StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        Assert.True(sources.Count > 200, $"Only {sources.Count} source files were checked.");
        Assert.True(unmarked.Count == 0, "Missing the AGPL-3.0-only header: " + string.Join(", ", unmarked));
    }

    [Fact]
    public void The_Pro_folder_holds_only_its_license_and_readme_for_now()
    {
        // No skipped folders here: nothing at all may be hidden in pro/.
        var pro = Path.Combine(RepoRoot(), "pro");
        var files = Directory.EnumerateFiles(pro, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(pro, file))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["LICENSE", "README.md"], files);
    }

    [Fact]
    public void No_build_release_or_installer_file_refers_to_the_Pro_folder()
    {
        var root = RepoRoot();
        var files = FilesOutsidePro(root, BuildExtensions).ToList();
        var references = files
            .Where(file => RefersToPro(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        Assert.Contains(files, file => file.EndsWith("CtrlZ.App.csproj", StringComparison.Ordinal));
        Assert.Contains(files, file => file.EndsWith("CTRL+Z.sln", StringComparison.Ordinal));
        Assert.Contains(files, file => file.EndsWith("CTRL+Z.iss", StringComparison.Ordinal));
        Assert.Contains(files, file => file.EndsWith("release.yml", StringComparison.Ordinal));
        Assert.True(references.Count == 0, "These refer to pro/: " + string.Join(", ", references));
    }

    [Theory]
    [InlineData(@"<ProjectReference Include=""..\..\pro\src\CtrlZ.Pro\CtrlZ.Pro.csproj"" />", true)]
    [InlineData(@"dotnet publish pro/src/CtrlZ.Pro", true)]
    [InlineData(@"<Compile Include=""$(RepoRoot)pro/src/**/*.cs"" />", true)]
    [InlineData(@"Join-Path $root ""pro""", true)]
    [InlineData(@"Source: ""..\Pro\x.dll""", true)]
    [InlineData(@"gh repo view IAM-GROOT1/ctrlz-pro/", false)]
    [InlineData(@"tests/repro/case.ps1", false)]
    [InlineData(@"src\Profiles\x.cs and Products/", false)]
    public void References_to_the_Pro_folder_are_recognised(string text, bool refers)
    {
        Assert.Equal(refers, RefersToPro(text));
    }
}
