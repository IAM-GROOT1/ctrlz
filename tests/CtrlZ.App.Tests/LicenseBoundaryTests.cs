// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>
/// Keeps the AGPL-3.0 app and the Elastic License 2.0 <c>pro/</c> folder apart (see LICENSING.md).
/// Do not weaken these tests: code may go into <c>pro/</c>, or be combined with the app, only after
/// the maintainer says the legally reviewed terms for that are published. They catch direct
/// references and parent-folder wildcards, not every indirect one, so reviews must still look for
/// those. They also pass when <c>pro/</c> is missing, because the app must work without it.
/// </summary>
public class LicenseBoundaryTests
{
    // SHA-256 of the official license texts, with LF line endings.
    private const string AgplSha256 = "0d96a4ff68ad6d4b6f1f30f713b18d5184912ba8dd389f86aa7710db079abcb0";
    private const string ElasticSha256 = "48255018b41fc0e965b1115af7e6779bc218bb8a6747d561da800d5022622aa2";

    private static readonly string[] SourceExtensions = [".cs", ".xaml", ".ps1", ".iss", ".js"];

    private static readonly string[] BuildExtensions =
    [
        ".csproj", ".props", ".targets", ".sln", ".slnx", ".pubxml", ".rsp", ".config",
        ".ps1", ".cmd", ".bat", ".sh", ".js", ".iss", ".yml", ".yaml"
    ];

    // Used only when git cannot list the files, for example in a source ZIP.
    private static readonly string[] SkippedFolders =
        ["bin", "obj", ".git", ".vs", ".tools", ".claude", "artifacts", "dist", "publish", "coverage", "node_modules", "TestResults"];

    private static readonly Regex WebAddress = new(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase);

    private static readonly Regex[] ProReferences =
    [
        // "pro/src", "..\Pro\x.dll", "$(Root)pro/", but not "repro/" or "CtrlZ-pro/".
        new(@"(?<![A-Za-z0-9_-])pro[\\/]", RegexOptions.IgnoreCase),
        // "..\pro", "$(Root)pro", "${root}pro" as the end of a path.
        new(@"[\\/)}]pro(?![A-Za-z0-9_-])", RegexOptions.IgnoreCase),
        // Join-Path $root "pro"
        new(@"[""']pro[""']", RegexOptions.IgnoreCase),
        // cd pro, working-directory: pro, Join-Path $root pro (lower case, so "Windows 11 Pro" is fine).
        new(@"(?<!\S)pro(?=[\s;,)]|$)", RegexOptions.Multiline),
        // "..\..\**\*.cs" or "..\*": a wildcard over a parent folder can take in pro/ without naming it.
        new(@"\.\.[\\/]+\*")
    ];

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

    /// <summary>
    /// Every file in the repository outside <c>pro/</c> with one of these extensions: tracked files,
    /// plus new ones git does not ignore. Build output and nested checkouts are left out.
    /// </summary>
    private static List<string> FilesOutsidePro(string root, string[] extensions) =>
        (GitFiles(root) ?? DiskFiles(root).Select(file => Path.GetRelativePath(root, file)))
        .Select(file => file.Replace('\\', '/'))
        .Where(file => !file.StartsWith("pro/", StringComparison.OrdinalIgnoreCase))
        .Where(file => extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
        .Where(file => File.Exists(Path.Combine(root, file)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static List<string>? GitFiles(string root)
    {
        // Without its own .git, git could answer for an outer repository that ignores this copy.
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
        {
            return null;
        }

        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "ls-files", "--cached", "--others", "--exclude-standard", "-z" })
            {
                start.ArgumentList.Add(argument);
            }

            using var git = Process.Start(start);
            if (git is null)
            {
                return null;
            }

            var output = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            return git.ExitCode == 0
                ? output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList()
                : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // git is not installed
        }
    }

    private static IEnumerable<string> DiskFiles(string folder) =>
        Directory.EnumerateFiles(folder).Concat(
            Directory.EnumerateDirectories(folder)
                .Where(child => !SkippedFolders.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                .SelectMany(DiskFiles));

    private static string Sha256WithLf(string path)
    {
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static bool RefersToPro(string text)
    {
        var withoutAddresses = WebAddress.Replace(text, " ");
        return ProReferences.Any(pattern => pattern.IsMatch(withoutAddresses));
    }

    private static bool IsMarkedAgplOnly(IEnumerable<string> lines)
    {
        var header = lines.Take(5).ToList();
        return header.Any(line => line.Contains("SPDX-License-Identifier: AGPL-3.0-only", StringComparison.Ordinal)) &&
               !header.Any(line => line.Contains("Elastic-2.0", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Both_license_texts_are_the_official_unmodified_ones()
    {
        var root = RepoRoot();
        var pro = Path.Combine(root, "pro");

        Assert.Equal(AgplSha256, Sha256WithLf(Path.Combine(root, "LICENSE")));
        if (Directory.Exists(pro))
        {
            Assert.Equal(ElasticSha256, Sha256WithLf(Path.Combine(pro, "LICENSE")));
        }
    }

    [Fact]
    public void Every_source_file_outside_the_Pro_folder_is_marked_AGPL_only()
    {
        var root = RepoRoot();
        var sources = FilesOutsidePro(root, SourceExtensions);
        var wrong = sources.Where(file => !IsMarkedAgplOnly(File.ReadLines(Path.Combine(root, file)))).ToList();

        Assert.True(sources.Count > 200, $"Only {sources.Count} source files were checked.");
        Assert.True(wrong.Count == 0, "Not marked AGPL-3.0-only: " + string.Join(", ", wrong));
    }

    [Fact]
    public void A_header_with_both_licenses_is_not_AGPL_only()
    {
        Assert.True(IsMarkedAgplOnly(["// SPDX-License-Identifier: AGPL-3.0-only"]));
        Assert.False(IsMarkedAgplOnly(["// SPDX-License-Identifier: Elastic-2.0"]));
        Assert.False(IsMarkedAgplOnly(["// SPDX-License-Identifier: AGPL-3.0-only", "// SPDX-License-Identifier: Elastic-2.0"]));
        Assert.False(IsMarkedAgplOnly(["using System;"]));
    }

    [Fact]
    public void The_Pro_folder_holds_only_its_license_and_readme_for_now()
    {
        var pro = Path.Combine(RepoRoot(), "pro");
        if (!Directory.Exists(pro))
        {
            return; // The app must build and pass its tests without this folder.
        }

        // Reads the disk, with no skipped folders: nothing at all may be hidden in pro/.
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
        var files = FilesOutsidePro(root, BuildExtensions);
        var references = files.Where(file => RefersToPro(File.ReadAllText(Path.Combine(root, file)))).ToList();

        foreach (var expected in new[] { "src/CtrlZ.App/CtrlZ.App.csproj", "CTRL+Z.sln", "installer/CTRL+Z.iss", "build/publish.ps1", ".github/workflows/release.yml" })
        {
            Assert.Contains(expected, files);
        }

        Assert.True(references.Count == 0, "These refer to pro/: " + string.Join(", ", references));
    }

    [Theory]
    [InlineData(@"<ProjectReference Include=""..\..\pro\src\CtrlZ.Pro\CtrlZ.Pro.csproj"" />", true)]
    [InlineData(@"dotnet publish pro/src/CtrlZ.Pro", true)]
    [InlineData(@"dotnet publish ../pro", true)]
    [InlineData(@"<Compile Include=""$(RepoRoot)pro/src/**/*.cs"" />", true)]
    [InlineData(@"<ProDir>$(Root)pro</ProDir>", true)]
    [InlineData(@"Join-Path $root ""pro""", true)]
    [InlineData(@"Join-Path $root pro", true)]
    [InlineData(@"(Join-Path $root pro)", true)]
    [InlineData("        working-directory: pro\n", true)]
    [InlineData("cd pro\r\n", true)]
    [InlineData(@"Source: ""..\Pro\x.dll""", true)]
    [InlineData(@"<Dir>..\pro</Dir>", true)]
    [InlineData(@"<Compile Include=""..\..\**\*.cs"" />", true)]
    [InlineData(@"Source: ""..\*""; DestDir: ""{app}""", true)]
    [InlineData(@"gh repo view IAM-GROOT1/ctrlz-pro/", false)]
    [InlineData(@"tests/repro/case.ps1", false)]
    [InlineData(@"src\Profiles\x.cs and Products/", false)]
    [InlineData(@"# see https://example.com/pro/ for details", false)]
    [InlineData(@"# Windows 11 Pro only", false)]
    [InlineData(@"Source: ""..\artifacts\publish\portable\CTRL+Z.exe""", false)]
    public void References_to_the_Pro_folder_are_recognised(string text, bool refers)
    {
        Assert.Equal(refers, RefersToPro(text));
    }
}
