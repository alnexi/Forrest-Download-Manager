using Forrest.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Forrest.App.Views;

public sealed partial class SchedulerView : UserControl
{
    public SchedulerView(SchedulerViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public SchedulerViewModel ViewModel { get; }
}
