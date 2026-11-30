using Forrest.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Forrest.App.Views;

public sealed partial class SiteGrabberView : UserControl
{
    public SiteGrabberView(SiteGrabberViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public SiteGrabberViewModel ViewModel { get; }
}
