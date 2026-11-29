using Forrest.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Forrest.App.Dialogs;

public sealed partial class RefreshAddressDialog : ContentDialog
{
    public RefreshAddressDialog(RefreshAddressViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        IsPrimaryButtonEnabled = ViewModel.CanRefresh;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RefreshAddressViewModel.CanRefresh))
            {
                IsPrimaryButtonEnabled = ViewModel.CanRefresh;
            }
        };
    }

    public RefreshAddressViewModel ViewModel { get; }
}
