using Avalonia.Controls;
using CerebraStill.ViewModels;

namespace CerebraStill.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow(LlmSettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += Close; // save and cancel both end the dialog
    }
}