using System.Windows;

namespace RackAgent.Views;

public partial class AgentDebugWindow : Window
{
    public AgentDebugWindow()
    {
        InitializeComponent();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
