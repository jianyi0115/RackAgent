using System.Windows;
using System.Windows.Controls;
using RackAgent.ViewModels;

namespace RackAgent.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void ProviderApiKey_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box && box.Tag is ProviderItemViewModel provider)
        {
            provider.ApiKey = box.Password;
        }
    }
}
