using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FolderSyncEr.Client.App.ViewModels;

namespace FolderSyncEr.Client.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;

        var pickFolderBtn = this.FindControl<Button>("PickFolderButton");
        if (pickFolderBtn != null)
        {
            pickFolderBtn.Click += OnPickFolderClicked;
        }
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.Snapshots.PickSaveZipPathAsync = async defaultFileName =>
                {
                    if (!StorageProvider.CanSave) return null;
                    var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = "Save Snapshot ZIP",
                        SuggestedFileName = defaultFileName,
                        DefaultExtension = "zip",
                        FileTypeChoices = new[]
                        {
                            new FilePickerFileType("ZIP Archive") { Patterns = new[] { "*.zip" } }
                        }
                    });
                    return file?.TryGetLocalPath();
                };

                if (!vm.IsStartupInitialized)
                {
                    await vm.InitializeAsync();
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[INIT ERROR] Failed to initialize MainWindowViewModel: {ex}");
        }
    }

    private async void OnPickFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm &&
            vm.SelectedAccount != null &&
            StorageProvider.CanPickFolder)
        {
            await vm.SelectedAccount.Folder.SelectFolderFromProviderAsync(StorageProvider);
        }
    }
}

