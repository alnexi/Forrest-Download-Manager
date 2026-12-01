using Forrest.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Forrest.App.Dialogs;

public sealed partial class StreamDownloadDialog : ContentDialog
{
    private readonly nint _ownerHwnd;

    public StreamDownloadDialog(StreamDownloadViewModel viewModel, nint ownerHwnd)
    {
        ViewModel = viewModel;
        _ownerHwnd = ownerHwnd;
        InitializeComponent();

        IsPrimaryButtonEnabled = ViewModel.CanDownload;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StreamDownloadViewModel.CanDownload))
            {
                IsPrimaryButtonEnabled = ViewModel.CanDownload;
            }
        };

        Loaded += async (_, _) => await ViewModel.ProbeAsync();
        Closed += (_, _) => ViewModel.CancelProbe();
    }

    public StreamDownloadViewModel ViewModel { get; }

    private async void OnBrowseFolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.VideosLibrary
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _ownerHwnd);

        StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ViewModel.SaveDirectory = folder.Path;
        }
    }
}
