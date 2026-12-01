using Forrest.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Forrest.App.Dialogs;

public sealed partial class AddDownloadDialog : ContentDialog
{
    private readonly nint _ownerHwnd;

    public AddDownloadDialog(AddDownloadViewModel viewModel, nint ownerHwnd)
    {
        ViewModel = viewModel;
        _ownerHwnd = ownerHwnd;
        InitializeComponent();

        IsPrimaryButtonEnabled = ViewModel.CanEnqueue;
        IsSecondaryButtonEnabled = ViewModel.CanEnqueue;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AddDownloadViewModel.CanEnqueue))
            {
                IsPrimaryButtonEnabled = ViewModel.CanEnqueue;
                IsSecondaryButtonEnabled = ViewModel.CanEnqueue;
            }
        };

        Closed += (_, _) => ViewModel.CancelProbe();
    }

    public AddDownloadViewModel ViewModel { get; }

    public bool SwitchToStreamRequested { get; private set; }

    private void OnSwitchToStreamClicked(object sender, RoutedEventArgs e)
    {
        SwitchToStreamRequested = true;
        Hide();
    }

    private async void OnBrowseFolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _ownerHwnd);

        StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ViewModel.SetCustomSaveDirectory(folder.Path);
        }
    }
}
