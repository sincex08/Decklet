using Decklet.Contracts;
using Decklet.Core;
using Xunit;

namespace Decklet.Core.Tests;

public class SettingsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _previousDataEnv;

    public SettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"decklet-settings-tests-{Guid.NewGuid():N}");
        _previousDataEnv = Environment.GetEnvironmentVariable("DECKLET_DATA");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DECKLET_DATA", _previousDataEnv);
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private ConfigStore CreateStore() => new(_tempDir);

    [Fact]
    public void SaveLoad_Settings_RoundTrip()
    {
        var store = CreateStore();
        var settings = new Settings
        {
            Hotkey = "Ctrl+Alt+Delete",
            Theme = AppTheme.Dark,
            StartWithWindows = true,
            WatchdogEnabled = true,
            Panel = new PanelSettings { Columns = 7, ButtonSize = 64, Opacity = 0.8 }
        };

        store.SaveSettings(settings);
        var loaded = store.LoadSettings();

        Assert.Equal("Ctrl+Alt+Delete", loaded.Hotkey);
        Assert.Equal(AppTheme.Dark, loaded.Theme);
        Assert.True(loaded.StartWithWindows);
        Assert.True(loaded.WatchdogEnabled);
        Assert.Equal(7, loaded.Panel.Columns);
        Assert.Equal(64, loaded.Panel.ButtonSize);
        Assert.Equal(0.8, loaded.Panel.Opacity);
    }

    [Fact]
    public void Load_AnonymousTempDir_SeedsSettingsFileWithDefaults()
    {
        var store = CreateStore();
        Assert.False(File.Exists(store.SettingsFile));

        var settings = store.LoadSettings();

        Assert.Equal(_tempDir, store.Root);
        Assert.Equal(Path.Combine(_tempDir, "settings.json"), store.SettingsFile);
        Assert.Equal("Ctrl+Shift+Space", settings.Hotkey);
        Assert.Equal(4, settings.Panel.Columns);
        Assert.Equal(80, settings.Panel.ButtonSize);
        Assert.Equal(0.97, settings.Panel.Opacity);
        Assert.True(File.Exists(store.SettingsFile), "seeded defaults must be written to disk");
        Assert.False(File.Exists(store.SettingsFile + ".tmp"));
    }

    [Fact]
    public void Load_CorruptSettingsFile_ReturnsDefaultsWithoutOverwriting()
    {
        var store = CreateStore();
        const string corrupt = "NOT VALID JSON {{{";
        File.WriteAllText(store.SettingsFile, corrupt);

        var settings = store.LoadSettings();

        Assert.Equal("Ctrl+Shift+Space", settings.Hotkey);
        Assert.Equal(4, settings.Panel.Columns);
        Assert.Equal(80, settings.Panel.ButtonSize);
        Assert.Equal(0.97, settings.Panel.Opacity);
        Assert.Equal(corrupt, File.ReadAllText(store.SettingsFile));
        Assert.False(File.Exists(store.SettingsFile + ".tmp"));
    }

    [Fact]
    public void SaveSettings_AtomicWrite_LeavesNoTempFile()
    {
        var store = CreateStore();
        store.LoadSettings();

        store.SaveSettings(new Settings { Hotkey = "Ctrl+K" });

        Assert.True(File.Exists(store.SettingsFile));
        Assert.False(File.Exists(store.SettingsFile + ".tmp"));
        Assert.Equal("Ctrl+K", store.LoadSettings().Hotkey);
    }

    [Fact]
    public void DataPaths_Resolve_HonorsDeckletDataEnvironmentVariable()
    {
        var expected = Path.Combine(_tempDir, "custom-data");
        Directory.CreateDirectory(expected);
        Environment.SetEnvironmentVariable("DECKLET_DATA", expected);

        Assert.Equal(expected, DataPaths.Resolve());
    }
}
