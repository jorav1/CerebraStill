using Avalonia.Controls;
using CerebraStill.ViewModels;

namespace CerebraStill.Views;

public partial class OutputWindow : Window
{
    public OutputWindow(OutputWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += Close; // the Close button ends the window (SettingsWindow pattern)
    }
}