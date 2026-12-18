// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;

namespace CtrlZ.Core.Install;

/// <summary>
/// Sorts apps so a new PC is usable early: browsers and chat first, games and developer tools later, and the
/// apps known to be very large last. Sizes are not looked up, because that would take a request per app.
/// </summary>
public static class EverydayFirst
{
    // Winget ids (or their first parts) of apps that are about 300 MB or more, or take long to install.
    private static readonly string[] Large =
    [
        "Adobe.CreativeCloud", "Anaconda.", "Apache.OpenOffice", "Autodesk.", "BlackmagicDesign.", "BlenderFoundation.Blender",
        "Docker.DockerDesktop", "ElectronicArts.", "ElementLabs.LMStudio", "EpicGames.", "GIMP.GIMP", "GOG.Galaxy",
        "Google.AndroidStudio", "JetBrains.", "KiCad.KiCad", "MathWorks.", "MiKTeX.", "Microsoft.Office", "Microsoft.PowerBI",
        "Microsoft.SQLServer", "Microsoft.VisualStudio.20", "Microsoft.VisualStudio.Community", "Microsoft.VisualStudio.Enterprise",
        "Microsoft.VisualStudio.Professional", "Microsoft.WindowsSDK", "Microsoft.WindowsWDK", "Nvidia.CUDA", "Ollama.Ollama",
        "ONLYOFFICE.", "Oracle.VirtualBox", "RiotGames.", "TeXLive.", "TheDocumentFoundation.LibreOffice", "Ubisoft.", "Unity.",
        "VMware.", "WolframResearch."
    ];

    private static readonly string[] NotLarge = ["JetBrains.Toolbox", "Microsoft.OfficeDeploymentTool"];

    /// <summary>Lower installs sooner. Apps with the same number keep the order of the profile.</summary>
    public static int Rank(AppEntry app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.IsAutoDependency)
        {
            return 0;
        }

        var id = app.PackageId ?? string.Empty;
        if (Large.Any(start => id.StartsWith(start, StringComparison.OrdinalIgnoreCase)) &&
            !NotLarge.Any(start => id.StartsWith(start, StringComparison.OrdinalIgnoreCase)))
        {
            return 4;
        }

        return app.Category switch
        {
            AppCategory.Browser or AppCategory.Communication or AppCategory.Security => 1,
            AppCategory.Gaming or AppCategory.Development => 3,
            _ => 2
        };
    }
}
