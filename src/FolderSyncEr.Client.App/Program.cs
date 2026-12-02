using System;
using System.IO;
using Avalonia;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.App.ViewModels;
using FolderSyncEr.Client.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FolderSyncEr.Client.App;

internal class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            var msg = $"[FATAL UNHANDLED] {DateTime.UtcNow:O} {ex?.ToString() ?? e.ExceptionObject?.ToString()}";
            Console.Error.WriteLine(msg);
            try { File.WriteAllText("crash.log", msg); } catch { }
        };

        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            // Ignore benign Avalonia Linux D-Bus global menu probe on desktops without com.canonical.AppMenu.Registrar
            if (e.Exception.Flatten().InnerExceptions.All(ex =>
                ex.Message.Contains("com.canonical.AppMenu.Registrar", StringComparison.OrdinalIgnoreCase)))
            {
                e.SetObserved();
                return;
            }

            var msg = $"[UNOBSERVED TASK EXCEPTION] {DateTime.UtcNow:O} {e.Exception}";
            Console.Error.WriteLine(msg);
            try { File.WriteAllText("crash.log", msg); } catch { }
        };

        try
        {
            var services = new ServiceCollection();

            // Logging (Console + Rolling Daily File Logger in ~/.config/foldersyncer/Logs/app-yyyy-MM-dd.log)
            var fileLoggerProvider = new ClientFileLoggerProvider();
            services.AddSingleton(fileLoggerProvider);
            services.AddLogging(builder =>
            {
                builder.AddConsole();
                builder.AddProvider(fileLoggerProvider);
                builder.SetMinimumLevel(LogLevel.Information);
            });

            // Platform & Secrets
            services.AddSingleton<ClientSettingsManager>();
            services.AddSingleton<IAutoStartService, AutoStartService>();
            services.AddSingleton<INetworkConnectivityService, NetworkConnectivityService>();
            services.AddSingleton<IClientActivityService, ClientActivityService>();
            services.AddSingleton<ISecretStore>(sp =>
            {
                var logger = sp.GetService<ILogger<ISecretStore>>();
                return SecretStoreFactory.Create(logger);
            });

            // Multi-account API Factory
            services.AddSingleton<IAccountApiFactory>(sp =>
            {
                var secretStore = sp.GetRequiredService<ISecretStore>();
                var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
                return new AccountApiFactory(secretStore, loggerFactory);
            });

            // Main ViewModel
            services.AddTransient<MainWindowViewModel>(sp => new MainWindowViewModel(
                secretStore: sp.GetRequiredService<ISecretStore>(),
                accountApiFactory: sp.GetRequiredService<IAccountApiFactory>(),
                settingsManager: sp.GetRequiredService<ClientSettingsManager>(),
                loggerFactory: sp.GetRequiredService<ILoggerFactory>(),
                networkConnectivity: sp.GetRequiredService<INetworkConnectivityService>(),
                activityService: sp.GetRequiredService<IClientActivityService>(),
                baseLogsDirectory: fileLoggerProvider.LogsDirectory,
                autoStartService: sp.GetRequiredService<IAutoStartService>()));

            App.Services = services.BuildServiceProvider();

            var startupLogger = App.Services.GetRequiredService<ILogger<Program>>();
            startupLogger.LogInformation("FolderSyncEr Client started. App log file: {LogFilePath}", fileLoggerProvider.GetCurrentLogPath());

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            var msg = $"[STARTUP FATAL ERROR] {DateTime.UtcNow:O} {ex}";
            Console.Error.WriteLine(msg);
            try { File.WriteAllText("crash.log", msg); } catch { }
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { UseDBusMenu = false })
            .LogToTrace();
}
