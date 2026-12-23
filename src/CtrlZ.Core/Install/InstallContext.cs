// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Install;

public sealed class NullInstallLogSink : IInstallLogSink
{
    public static readonly NullInstallLogSink Instance = new();
    public void Line(string message) { }
    public void Progress(InstallProgress progress) { }
}

public sealed class InstallContext
{
    public InstallContext(AppPaths paths, IInstallLogSink sink, IAppLog log, bool isElevated)
    {
        Paths = paths;
        Sink = sink;
        Log = log;
        IsElevated = isElevated;
    }

    public AppPaths Paths { get; }
    public IInstallLogSink Sink { get; }
    public IAppLog Log { get; }
    public bool IsElevated { get; }

    /// <summary>This app's installer when it was downloaded before its turn; used only if it is the file needed.</summary>
    public PreparedDownload? Prepared { get; set; }

    /// <summary>This GitHub app's newest release when it was looked up earlier in this run, so it is not asked for twice.</summary>
    public GitHubRelease? Release { get; set; }

    public void Line(string message)
    {
        Sink.Line(message);
    }

    public void Report(AppEntry app, InstallStatus status, string? detail = null, double? fraction = null)
    {
        Sink.Progress(new InstallProgress(app.Name, status, detail, fraction));
    }

    public void Warn(string message) => Log.Write(LogLevel.Warning, message);
}
