using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.App.ViewModels;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using Xunit;

namespace FolderSyncEr.Client.Tests;

public class AutoStartTests : IDisposable
{
    private readonly string _tempDir;

    public AutoStartTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"FolderSyncEr_AutoStart_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private sealed class StubAutoStartService : IAutoStartService
    {
        public bool IsSupported { get; set; } = true;
        public bool EnabledState { get; set; }
        public bool ShouldFail { get; set; }
        public int SetEnabledCalls { get; private set; }

        public bool IsEnabled() => EnabledState;

        public bool SetEnabled(bool enabled, out string? errorMessage)
        {
            SetEnabledCalls++;
            if (ShouldFail)
            {
                errorMessage = "Simulated OS permission error";
                return false;
            }

            EnabledState = enabled;
            errorMessage = null;
            return true;
        }
    }

    private sealed class DummySecretStore : ISecretStore
    {
        public SecretStoreType StoreType => SecretStoreType.EncryptedFileFallback;
        public bool IsInsecureFallback => false;
        public string Description => "Dummy";
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetSecretAsync(string key, string secret, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void AutoStartService_Linux_CreatesAndDeletesDesktopEntry()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var autostartDir = Path.Combine(_tempDir, "autostart");
        var svc = new AutoStartService(
            processPathProvider: () => "/usr/local/bin/foldersyncer-client",
            entryAssemblyPathProvider: () => null,
            customLinuxAutostartDir: autostartDir);

        Assert.True(svc.IsSupported);
        Assert.False(svc.IsEnabled());

        Assert.True(svc.SetEnabled(true, out var err));
        Assert.Null(err);
        Assert.True(svc.IsEnabled());

        var desktopFile = Path.Combine(autostartDir, "foldersyncer.desktop");
        Assert.True(File.Exists(desktopFile));
        var content = File.ReadAllText(desktopFile);
        Assert.Contains("Exec=\"/usr/local/bin/foldersyncer-client\"", content);
        Assert.Contains("X-GNOME-Autostart-enabled=true", content);

        Assert.True(svc.SetEnabled(false, out err));
        Assert.Null(err);
        Assert.False(svc.IsEnabled());
        Assert.False(File.Exists(desktopFile));
    }

    [Fact]
    public void AutoStartService_DotnetHost_IncludesEntryDllArgument()
    {
        var svc = new AutoStartService(
            processPathProvider: () => "/usr/bin/dotnet",
            entryAssemblyPathProvider: () => "/app/FolderSyncEr.Client.App.dll");

        var (exe, arg) = svc.ResolveLaunchCommand();
        Assert.Equal("/usr/bin/dotnet", exe);
        Assert.Equal("/app/FolderSyncEr.Client.App.dll", arg);
    }

    [Fact]
    public async Task SettingsViewModel_StartOnSystemStartup_PersistsAndRevertsOnFailure()
    {
        var settingsPath = Path.Combine(_tempDir, "settings.json");
        var settingsManager = new ClientSettingsManager(settingsPath);
        var autoStart = new StubAutoStartService();

        var vm = new SettingsViewModel(
            getApi: () => null,
            secretStore: new DummySecretStore(),
            settingsManager: settingsManager,
            getSyncFolder: () => null,
            setSyncFolder: _ => Task.CompletedTask,
            setConflictPolicy: _ => { },
            autoStartService: autoStart)
        {
            IsInitialized = true
        };

        // Enable startup
        vm.StartOnSystemStartup = true;
        Assert.True(autoStart.EnabledState);
        Assert.True(vm.StartOnSystemStartup);
        Assert.True(vm.HasAutoStartStatusMessage);

        await Task.Delay(50);
        var saved = await settingsManager.LoadSettingsAsync();
        Assert.True(saved.StartOnSystemStartup);

        // Simulate failure when trying to disable -> toggle should revert back to true
        autoStart.ShouldFail = true;
        vm.StartOnSystemStartup = false;
        Assert.True(vm.StartOnSystemStartup);
        Assert.Contains("Simulated OS permission error", vm.AutoStartStatusMessage);
    }
}
