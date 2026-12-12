// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

public class WingetBootstrapMessageTests
{
    [Fact]
    public void Missing_framework_becomes_one_short_line()
    {
        const string error = """
            Add-AppxPackage : Deployment failed with HRESULT: 0x80073CF3, Package failed updates, dependency or conflict
            validation.
            Windows cannot install package Microsoft.DesktopAppInstaller_1.27.0.0_x64__8wekyb3d8bbwe because this package
            depends on a framework that could not be found. Provide the framework "Microsoft.WindowsAppRuntime.1.8" published by
            "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", with neutral or x64 processor
            architecture and minimum version 8000.0.0.0, along with this package to install.
            At line:1 char:1
            + Add-AppxPackage -Path 'C:\ctrlzdata\downloads\Microsoft.DesktopAppIns ...
            + ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
                + CategoryInfo          : WriteError: (C:\ctrlzdata\do...ller.msixbundle:String) [Add-AppxPackage], IOException
                + FullyQualifiedErrorId : DeploymentError,Microsoft.Windows.Appx.PackageManager.Commands.AddAppxPackageCommand
            """;

        Assert.Equal("error 0x80073CF3: it needs Microsoft.WindowsAppRuntime.1.8, which is missing",
            WingetBootstrapService.ShortReason(error));
    }

    [Fact]
    public void Error_code_alone_is_kept()
    {
        Assert.Equal("error 0x80073D02",
            WingetBootstrapService.ShortReason("Add-AppxPackage : Deployment failed with HRESULT: 0x80073d02, The package could not be installed."));
    }

    [Fact]
    public void Plain_text_keeps_the_first_real_line()
    {
        Assert.Equal("Access is denied",
            WingetBootstrapService.ShortReason("Add-AppxPackage : Access is denied.\nAt line:1 char:1\n+ Add-AppxPackage"));
        Assert.Equal("no details", WingetBootstrapService.ShortReason("  "));
    }
}
