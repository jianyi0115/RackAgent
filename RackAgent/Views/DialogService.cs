using System.Windows;
using RackAgent.Services;
using RackAgent.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace RackAgent.Views;

public sealed class DialogService(IServiceProvider services) : IDialogService
{
    public Task<bool> ShowSettingsAsync()
    {
        var viewModel = services.GetRequiredService<SettingsViewModel>();
        viewModel.Load();

        var window = new SettingsWindow
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };

        viewModel.RequestClose += ok =>
        {
            if (window.IsLoaded)
            {
                window.DialogResult = ok;
            }
            else
            {
                window.Close();
            }
        };

        var result = window.ShowDialog() == true;
        return Task.FromResult(result);
    }

    public async Task<bool> ConfirmToolCallAsync(string toolName, string argumentsSummary)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return false;
        }

        var message = $"即将调用工具：{toolName}\n\n参数：\n{argumentsSummary}\n\n是否允许本次调用？";

        return await dispatcher.InvokeAsync(() =>
        {
            var owner = Application.Current?.MainWindow;
            var result = owner is not null
                ? MessageBox.Show(owner, message, "工具调用确认", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(message, "工具调用确认", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        });
    }

    public void ShowError(string title, string message)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is not null)
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
