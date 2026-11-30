using Forrest.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Forrest.App.Dialogs;

public sealed partial class BatchDownloadDialog : ContentDialog
{
    private readonly nint _ownerHwnd;

    public BatchDownloadDialog(BatchDownloadViewModel viewModel, nint ownerHwnd)
    {
        ViewModel = viewModel;
        _ownerHwnd = ownerHwnd;
        InitializeComponent();

        IsPrimaryButtonEnabled = ViewModel.CanEnqueue;
        IsSecondaryButtonEnabled = ViewModel.CanEnqueue;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BatchDownloadViewModel.CanEnqueue))
            {
                IsPrimaryButtonEnabled = ViewModel.CanEnqueue;
                IsSecondaryButtonEnabled = ViewModel.CanEnqueue;
            }
        };
    }

    public BatchDownloadViewModel ViewModel { get; }

    private async void OnBrowseFolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _ownerHwnd);

        StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ViewModel.SaveDirectory = folder.Path;
        }
    }
}
