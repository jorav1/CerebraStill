using Avalonia.Controls;
using CerebraStill.ViewModels;

namespace CerebraStill.Views;

public partial class PromptsWindow : Window
{
    public PromptsWindow(PromptsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += Close; // save and cancel both end the dialog
    }
}