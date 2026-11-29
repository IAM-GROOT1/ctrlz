// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.Tweaks;

namespace CtrlZ.Core.Tests;

public sealed class TweakServiceTests : IDisposable
{
    private readonly TestDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>An in-memory HKCU: keys and their values, case-insensitive like the real one.</summary>
    private sealed class FakeRegistry : IUserRegistry
    {
        public Dictionary<string, Dictionary<string, (TweakValueKind Kind, object Value, bool Unsupported)>> Keys { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public RegistrySnapshot Read(string subKey, string name)
        {
            Assert.True(TweakCatalog.IsAllowedSubKey(subKey));
            return Keys.TryGetValue(subKey, out var values) && values.TryGetValue(name, out var value)
                ? new RegistrySnapshot(true, value.Kind, value.Unsupported ? null : value.Value, value.Unsupported)
                : RegistrySnapshot.Absent;
        }

        public bool KeyExists(string subKey) => Keys.ContainsKey(subKey);

        public void Write(string subKey, string name, TweakValueKind kind, object value)
        {
            Assert.True(TweakCatalog.IsAllowedSubKey(subKey));
            var path = subKey;
            while (path.Contains('\\'))
            {
                Keys.TryAdd(path, new Dictionary<string, (TweakValueKind, object, bool)>(StringComparer.OrdinalIgnoreCase));
                path = path[..path.LastIndexOf('\\')];
            }

            Keys[subKey][name] = (kind, value, false);
        }

        public void Delete(string subKey, string name, string keepAbove)
        {
            if (Keys.TryGetValue(subKey, out var values))
            {
                values.Remove(name);
            }

            var path = subKey;
            while (path.Length > keepAbove.Length && path.StartsWith(keepAbove + @"\", StringComparison.OrdinalIgnoreCase))
            {
                var hasChildren = Keys.Keys.Any(key => key.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase));
                if (Keys.TryGetValue(path, out var held) && (held.Count > 0 || hasChildren))
                {
                    return;
                }

                Keys.Remove(path);
                path = path[..path.LastIndexOf('\\')];
            }
        }

        public void Seed(string subKey, string name, TweakValueKind kind, object value) => Write(subKey, name, kind, value);
    }

    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    private TweakService Service(FakeRegistry registry) =>
        new(registry, _temp.PathOf(Path.Combine("state", "tweak-undo.json")), TestFactory.Log);

    private static TweakDefinition Tweak(string id) => TweakCatalog.Find(id)!;

    [Fact]
    public void Dark_mode_tells_Windows_so_it_applies_without_signing_out()
    {
        var announced = new List<string>();
        var service = new TweakService(new FakeRegistry(), _temp.PathOf(Path.Combine("state", "tweak-undo.json")), TestFactory.Log, announced.Add);

        service.Apply(Tweak("dark-mode"));
        service.Undo(Tweak("dark-mode"));
        service.Apply(Tweak("explorer-opens-this-pc"));
        service.Apply(Tweak("show-file-extensions"));

        // Windows Settings sends the same "ImmersiveColorSet" notice after a light/dark change. A
        // tweak with no area sends nothing; file extensions go to open folder windows instead.
        Assert.Equal([WindowsSettingChange.ColorSet, WindowsSettingChange.ColorSet, WindowsSettingChange.FolderView], announced);
    }

    [Fact]
    public void A_failed_announcement_does_not_undo_the_tweak()
    {
        var registry = new FakeRegistry();
        var service = new TweakService(registry, _temp.PathOf(Path.Combine("state", "tweak-undo.json")), TestFactory.Log,
            _ => throw new InvalidOperationException("no desktop"));

        service.Apply(Tweak("dark-mode"));

        Assert.Equal(TweakState.On, service.StateOf(Tweak("dark-mode")));
    }

    [Fact]
    public void An_edited_undo_file_cannot_write_outside_the_tweaks_own_values()
    {
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "HideFileExt", TweakValueKind.DWord, 1);
        var service = Service(registry);
        service.Apply(Tweak("show-file-extensions"));

        // Rewrite the saved original (in the service's own format) to point at the Run key.
        var undoPath = _temp.PathOf("state", "tweak-undo.json");
        var json = File.ReadAllText(undoPath);
        Assert.Contains("HideFileExt", json);
        File.WriteAllText(undoPath, json
            .Replace(Advanced.Replace(@"\", @"\\"), run.Replace(@"\", @"\\"))
            .Replace("HideFileExt", "evil"));

        service.Undo(Tweak("show-file-extensions"));

        Assert.False(File.Exists(undoPath + ".damaged")); // the edited file was read, not discarded
        Assert.False(registry.KeyExists(run));
        Assert.False(registry.Read(Advanced, "HideFileExt").Exists);
    }

    [Fact]
    public void An_old_entry_for_a_value_the_catalog_no_longer_has_still_lets_undo_restore_exactly()
    {
        // Saved by an older build that used the read-only Policies key for this tweak.
        const string search = @"Software\Microsoft\Windows\CurrentVersion\Search";
        var registry = new FakeRegistry();
        registry.Seed(search, "BingSearchEnabled", TweakValueKind.DWord, 1);
        var undoPath = _temp.PathOf("state", "tweak-undo.json");
        Directory.CreateDirectory(Path.GetDirectoryName(undoPath)!);
        File.WriteAllText(undoPath, """
            { "no-web-search-in-start": [ { "subKey": "Software\\Policies\\Microsoft\\Windows\\Explorer",
              "name": "DisableSearchBoxSuggestions", "existed": false, "kind": "dWord",
              "deepestExistingKey": "Software\\Policies\\Microsoft\\Windows" } ] }
            """);
        var service = Service(registry);

        service.Apply(Tweak("no-web-search-in-start"));
        Assert.Equal(0, registry.Read(search, "BingSearchEnabled").Value);
        service.Undo(Tweak("no-web-search-in-start"));

        Assert.False(File.Exists(undoPath + ".damaged"));
        Assert.Equal(1, registry.Read(search, "BingSearchEnabled").Value);
    }

    [Fact]
    public void A_null_entry_in_the_undo_file_does_not_break_undo()
    {
        var registry = new FakeRegistry();
        var service = Service(registry);
        service.Apply(Tweak("show-file-extensions"));
        var undoPath = _temp.PathOf("state", "tweak-undo.json");
        File.WriteAllText(undoPath, """{ "show-file-extensions": [ null, { "existed": true } ] }""");

        service.Undo(Tweak("show-file-extensions"));

        Assert.False(File.Exists(undoPath + ".damaged")); // parsed, not discarded
        Assert.False(registry.Read(Advanced, "HideFileExt").Exists);
    }

    [Fact]
    public void An_edited_deepest_key_cannot_widen_what_undo_removes()
    {
        const string explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        var registry = new FakeRegistry();
        registry.Seed(explorer, "kept", TweakValueKind.DWord, 1);
        var service = Service(registry);
        service.Apply(Tweak("show-file-extensions"));

        var undoPath = _temp.PathOf("state", "tweak-undo.json");
        var json = File.ReadAllText(undoPath);
        var escapedExplorer = "\"" + explorer.Replace(@"\", @"\\") + "\"";
        Assert.Contains(escapedExplorer, json); // the deepest existing key was recorded
        File.WriteAllText(undoPath, json.Replace(escapedExplorer, "\"S\""));

        service.Undo(Tweak("show-file-extensions"));

        Assert.False(File.Exists(undoPath + ".damaged"));
        Assert.False(registry.Read(Advanced, "HideFileExt").Exists);
        Assert.True(registry.KeyExists(Advanced)); // the key was there before; only the value goes
        Assert.True(registry.KeyExists(@"Software\Microsoft\Windows\CurrentVersion\Explorer"));
    }

    [Fact]
    public void Undo_without_a_saved_original_removes_the_classic_menu_keys_too()
    {
        // Set outside CTRL+Z: no saved original, so Undo falls back to removing the tweak's values.
        const string clsid = @"Software\Classes\CLSID";
        const string owned = clsid + @"\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
        var registry = new FakeRegistry();
        registry.Seed(clsid, "kept", TweakValueKind.DWord, 1);
        registry.Seed(clsid + @"\{other}", "kept", TweakValueKind.DWord, 1);
        registry.Seed(owned + @"\InprocServer32", string.Empty, TweakValueKind.String, string.Empty);
        var service = Service(registry);
        Assert.False(service.CanUndo(Tweak("classic-context-menu")));

        service.Undo(Tweak("classic-context-menu"));

        Assert.False(registry.KeyExists(owned + @"\InprocServer32"));
        Assert.False(registry.KeyExists(owned));
        Assert.True(registry.KeyExists(clsid));
        Assert.True(registry.KeyExists(clsid + @"\{other}"));
        Assert.Equal(TweakState.Off, service.StateOf(Tweak("classic-context-menu")));
    }

    [Fact]
    public void Every_owned_root_is_an_allowed_parent_of_its_value()
    {
        foreach (var value in TweakCatalog.All.SelectMany(tweak => tweak.Values).Where(value => value.OwnedBelow is not null))
        {
            Assert.True(TweakCatalog.IsAllowedSubKey(value.OwnedBelow!));
            Assert.StartsWith(value.OwnedBelow + @"\", value.SubKey, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void End_task_removes_only_its_own_key_on_undo()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "HideFileExt", TweakValueKind.DWord, 0);
        var service = Service(registry);

        service.Apply(Tweak("taskbar-end-task"));
        Assert.Equal(1, registry.Read(Advanced + @"\TaskbarDeveloperSettings", "TaskbarEndTask").Value);

        service.Undo(Tweak("taskbar-end-task"));

        Assert.False(registry.KeyExists(Advanced + @"\TaskbarDeveloperSettings"));
        Assert.True(registry.KeyExists(Advanced));
        Assert.Equal(0, registry.Read(Advanced, "HideFileExt").Value);
    }

    [Fact]
    public void Fewer_tips_restores_each_switch_to_what_it_was()
    {
        const string cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
        var registry = new FakeRegistry();
        registry.Seed(cdm, "SubscribedContent-338389Enabled", TweakValueKind.DWord, 1);
        registry.Seed(cdm, "SubscribedContent-353694Enabled", TweakValueKind.DWord, 0);
        var service = Service(registry);
        var tweak = Tweak("fewer-tips");
        Assert.Equal(TweakState.Partly, service.StateOf(tweak));

        service.Apply(tweak);
        Assert.Equal(TweakState.On, service.StateOf(tweak));
        Assert.All(tweak.Values, value => Assert.Equal(0, registry.Read(value.SubKey, value.Name).Value));

        service.Undo(tweak);

        Assert.Equal(1, registry.Read(cdm, "SubscribedContent-338389Enabled").Value);
        Assert.Equal(0, registry.Read(cdm, "SubscribedContent-353694Enabled").Value);
        Assert.False(registry.Read(cdm, "SubscribedContent-310093Enabled").Exists);
        Assert.False(registry.KeyExists(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement"));
    }

    [Fact]
    public void Every_tweak_has_its_text_in_every_language()
    {
        // Reads each language's own resources (no fallback), without changing the app's language,
        // so tests running in parallel are not affected.
        var manager = new System.Resources.ResourceManager("CtrlZ.Core.Resources.CoreStrings", typeof(TweakCatalog).Assembly);
        var neutral = manager.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, true, false)!
            .Cast<System.Collections.DictionaryEntry>().ToList();
        var keys = TweakCatalog.All
            .SelectMany(t => new[] { t.Title, t.Description })
            .Select(text => (string)neutral.Single(entry => Equals(entry.Value, text) && ((string)entry.Key).StartsWith("Tweak_", StringComparison.Ordinal)).Key)
            .ToList();
        Assert.Equal(TweakCatalog.All.Count * 2, keys.Distinct().Count());

        foreach (var culture in new[] { "ar", "es", "ru", "de" })
        {
            var own = manager.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo(culture), true, false)!;
            foreach (var key in keys)
            {
                Assert.False(string.IsNullOrWhiteSpace(own.GetString(key)), $"{culture}: {key}");
            }
        }
    }

    [Fact]
    public void Apply_then_undo_restores_the_previous_value_exactly()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "HideFileExt", TweakValueKind.DWord, 1);
        var service = Service(registry);

        Assert.Equal(TweakState.Off, service.StateOf(Tweak("show-file-extensions")));
        service.Apply(Tweak("show-file-extensions"));
        Assert.Equal(TweakState.On, service.StateOf(Tweak("show-file-extensions")));
        Assert.True(service.CanUndo(Tweak("show-file-extensions")));

        service.Undo(Tweak("show-file-extensions"));

        Assert.Equal(1, registry.Read(Advanced, "HideFileExt").Value);
        Assert.False(service.CanUndo(Tweak("show-file-extensions")));
    }

    [Fact]
    public void A_value_that_did_not_exist_is_removed_on_undo_along_with_keys_the_tweak_created()
    {
        var registry = new FakeRegistry();
        registry.Seed(@"Software\Classes\CLSID\{other}", "x", TweakValueKind.DWord, 1);
        var tweak = Tweak("classic-context-menu");
        var service = Service(registry);

        service.Apply(tweak);
        Assert.True(registry.KeyExists(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32"));

        service.Undo(tweak);

        Assert.False(registry.KeyExists(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}"));
        Assert.True(registry.KeyExists(@"Software\Classes\CLSID"));
        Assert.True(registry.KeyExists(@"Software\Classes\CLSID\{other}"));
    }

    [Fact]
    public void Applying_twice_keeps_the_first_original()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "LaunchTo", TweakValueKind.DWord, 2);
        var service = Service(registry);
        var tweak = Tweak("explorer-opens-this-pc");

        service.Apply(tweak);
        service.Apply(tweak);
        service.Undo(tweak);

        Assert.Equal(2, registry.Read(Advanced, "LaunchTo").Value);
    }

    [Fact]
    public void A_tweak_with_two_values_reports_partly_on()
    {
        var registry = new FakeRegistry();
        registry.Seed(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", TweakValueKind.DWord, 0);

        Assert.Equal(TweakState.Partly, Service(registry).StateOf(Tweak("dark-mode")));
    }

    [Fact]
    public void A_value_of_another_type_is_never_overwritten()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "Hidden", TweakValueKind.DWord, 2);
        registry.Keys[Advanced]["Hidden"] = (TweakValueKind.String, string.Empty, true);
        var service = Service(registry);

        var ex = Assert.Throws<InvalidOperationException>(() => service.Apply(Tweak("show-hidden-files")));

        Assert.Contains("was not changed", ex.Message);
        Assert.True(registry.Read(Advanced, "Hidden").Unsupported);
        Assert.False(service.CanUndo(Tweak("show-hidden-files")));
    }

    [Fact]
    public void The_original_survives_a_restart_of_the_app()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "HideFileExt", TweakValueKind.DWord, 1);
        Service(registry).Apply(Tweak("show-file-extensions"));

        Service(registry).Undo(Tweak("show-file-extensions"));

        Assert.Equal(1, registry.Read(Advanced, "HideFileExt").Value);
    }

    [Fact]
    public void Undo_without_a_saved_original_returns_the_setting_to_the_windows_default()
    {
        var registry = new FakeRegistry();
        registry.Seed(Advanced, "HideFileExt", TweakValueKind.DWord, 0);

        Service(registry).Undo(Tweak("show-file-extensions"));

        Assert.False(registry.Read(Advanced, "HideFileExt").Exists);
        Assert.True(registry.KeyExists(Advanced));
    }

    [Fact]
    public void Every_tweak_stays_inside_the_users_software_hive()
    {
        Assert.Equal(TweakCatalog.All.Count, TweakCatalog.All.Select(t => t.Id).Distinct().Count());
        Assert.All(TweakCatalog.All.SelectMany(t => t.Values), value => Assert.True(TweakCatalog.IsAllowedSubKey(value.SubKey)));
    }

    [Theory]
    [InlineData(@"SYSTEM\CurrentControlSet")]
    [InlineData(@"\Software\x")]
    [InlineData(@"Software\..\SYSTEM")]
    [InlineData(@"C:\Software")]
    [InlineData("")]
    public void Keys_outside_software_are_refused(string subKey)
    {
        Assert.False(TweakCatalog.IsAllowedSubKey(subKey));
        Assert.Throws<ArgumentException>(() => new WindowsUserRegistry().Read(subKey, "x"));
    }

    [Fact]
    public void The_real_registry_round_trip_removes_only_the_keys_it_created()
    {
        // A throwaway key under the current user's Software hive, removed at the end whatever happens.
        var root = @"Software\CtrlZ.Tests\" + Guid.NewGuid().ToString("n");
        var registry = new WindowsUserRegistry();
        try
        {
            registry.Write(root + @"\Keep", "marker", TweakValueKind.DWord, 1);
            var deep = root + @"\Made\By\Tweak";

            registry.Write(deep, "Value", TweakValueKind.DWord, 7);
            registry.Write(deep, string.Empty, TweakValueKind.String, string.Empty);
            Assert.Equal(7, registry.Read(deep, "Value").Value);
            Assert.Equal(string.Empty, registry.Read(deep, string.Empty).Value);

            registry.Delete(deep, "Value", root);
            Assert.True(registry.KeyExists(deep));
            registry.Delete(deep, string.Empty, root);

            Assert.False(registry.KeyExists(root + @"\Made"));
            Assert.True(registry.KeyExists(root + @"\Keep"));
            Assert.True(registry.KeyExists(root));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            using var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\CtrlZ.Tests");
            if (parent is { SubKeyCount: 0, ValueCount: 0 })
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\CtrlZ.Tests", throwOnMissingSubKey: false);
            }
        }
    }

    [Fact]
    public void Profiles_keep_tweak_ids_and_drop_blanks_and_repeats()
    {
        using var temp = new TestDirectory();
        var paths = new CtrlZ.Core.Infrastructure.AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var store = new ProfileStore(paths, TestFactory.Log);
        var file = temp.PathOf("p.json");

        store.SaveAs(new AppProfile { Tweaks = ["dark-mode", "DARK-MODE", " ", "from-a-newer-version"] }, file);
        var loaded = store.Load(file);
        store.SaveAs(new AppProfile(), temp.PathOf("plain.json"));

        Assert.Equal(["dark-mode", "from-a-newer-version"], loaded.Tweaks);
        Assert.DoesNotContain("tweaks", File.ReadAllText(temp.PathOf("plain.json")));
        Assert.Equal(loaded.Tweaks, loaded.Clone().Tweaks);
        Assert.NotSame(loaded.Tweaks, loaded.Clone().Tweaks);
    }

    [Theory]
    [InlineData(0, 1, 0x3u)]
    [InlineData(1, 2, 0x0u)]
    [InlineData(0, 2, 0x2u)]
    [InlineData(1, 1, 0x1u)]
    [InlineData(null, null, 0x0u)]
    public void Folder_view_flags_follow_the_registry_values(int? hideFileExt, int? hidden, uint flags)
    {
        Assert.Equal(flags, WindowsSettingChange.FolderViewFlags(hideFileExt, hidden));
    }

    [Fact]
    public void Extension_and_hidden_file_tweaks_redraw_open_folders_instead_of_restarting_Explorer()
    {
        foreach (var id in new[] { "show-file-extensions", "show-hidden-files" })
        {
            var tweak = TweakCatalog.All.Single(t => t.Id == id);
            Assert.Equal(WindowsSettingChange.FolderView, tweak.SettingArea);
            Assert.False(tweak.NeedsExplorerRestart);
        }
    }
}
