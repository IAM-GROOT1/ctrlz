// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

namespace CtrlZ.App.Services;

public enum UiErrorAction
{
    /// <summary>Log it and tell the user.</summary>
    Show,

    /// <summary>Log it; a message is already open, or this same error was just shown.</summary>
    LogOnly,

    /// <summary>A repeat that is already in the log often enough.</summary>
    Ignore
}

/// <summary>
/// Decides what to do with an error nothing else handled. An error that comes back on every redraw
/// (one bad row in a list, as in #92) must not stack message boxes, fill the log or end the app.
/// </summary>
public sealed class UiErrorGate
{
    private const int LoggedRepeats = 5;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, (DateTimeOffset Since, int Count)> _recent = new(StringComparer.Ordinal);
    private bool _showing;

    public UiErrorAction Next(Exception exception, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(exception);
        foreach (var old in _recent.Where(pair => now - pair.Value.Since >= Quiet).Select(pair => pair.Key).ToList())
        {
            _recent.Remove(old);
        }

        var key = Signature(exception);
        var repeats = _recent.TryGetValue(key, out var seen) ? seen.Count + 1 : 0;
        _recent[key] = (repeats == 0 ? now : seen.Since, repeats);
        if (repeats == 0 && !_showing)
        {
            _showing = true;
            return UiErrorAction.Show;
        }

        return repeats <= LoggedRepeats ? UiErrorAction.LogOnly : UiErrorAction.Ignore;
    }

    /// <summary>The message was closed, so a different error may show again.</summary>
    public void Closed() => _showing = false;

    private static string Signature(Exception exception)
    {
        var trace = exception.StackTrace ?? string.Empty;
        var end = trace.IndexOf('\n');
        return exception.GetType().FullName + "|" + (end < 0 ? trace : trace[..end]);
    }
}
