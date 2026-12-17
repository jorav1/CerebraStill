using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CerebraStill.Models;
using CerebraStill.Services;
using CerebraStill.ViewModels;
using CerebraStill.Views;
using Microsoft.Extensions.DependencyInjection;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // One composition root for the whole app (issue: Build the MVP Avalonia UI): persistence services,
            // stage services, the pipeline orchestrator and the view model all resolve from this provider.
            var services = new ServiceCollection().AddCerebraStill();
            services.AddSingleton<MainWindowViewModel>();
            var provider = services.BuildServiceProvider();

            // Create/open the SQLite workspace and apply migrations before the first window appears.
            _ = InitializeDatabaseAsync(provider);
            // Apply persisted LLM server settings (endpoint + token) from the workspace settings file.
            _ = provider.GetRequiredService<ILlmSettingsStore>().LoadAsync(provider.GetRequiredService<LlmSettings>());
            // Apply user prompt overrides from the workspace file (missing/corrupt → built-in defaults).
            _ = provider.GetRequiredService<IPromptStore>().LoadAsync();

            var viewModel = provider.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow
            {
                DataContext = viewModel,
            };
            // File dialogs and the clipboard need a TopLevel; the view itself stays logic-free.
            viewModel.HostWindow = window;
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Fire-and-forget startup initialization: applies pending migrations through the shared DI provider.
    /// Failures are logged rather than crashing the app silently — the window still opens so the user can see what happened.
    /// </summary>
    private static async Task InitializeDatabaseAsync(IServiceProvider provider)
    {
        try
        {
            var database = provider.GetRequiredService<IDatabaseService>();
            await database.InitializeDatabaseAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Database initialization failed: {ex}");
        }
    }
}