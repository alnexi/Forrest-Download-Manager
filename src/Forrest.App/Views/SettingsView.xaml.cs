using Forrest.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Forrest.App.Views;

public sealed partial class SettingsView : UserControl
{
    private nint _ownerHwnd;

    public SettingsView(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    public void SetOwnerWindowHandle(nint hwnd) => _ownerHwnd = hwnd;

    private async void OnBrowseDefaultRootClicked(object sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync();
        if (folder is not null) ViewModel.DefaultDownloadRoot = folder;
    }

    private async void OnBrowseCategoryFolderClicked(object sender, RoutedEventArgs e)
    {
        string? folder = await PickFolderAsync();
        if (folder is not null) ViewModel.CategorySaveFolder = folder;
    }

    private async void OnBrowseAntivirusExeClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _ownerHwnd);

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is not null) ViewModel.AntivirusExecutablePath = file.Path;
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _ownerHwnd);

        StorageFolder? folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
