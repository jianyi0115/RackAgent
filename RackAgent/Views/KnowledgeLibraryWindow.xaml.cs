using System.IO;
using System.Windows;
using Microsoft.Win32;
using RackAgent.ViewModels;

namespace RackAgent.Views;

public partial class KnowledgeLibraryWindow : Window
{
    public KnowledgeLibraryWindow()
    {
        InitializeComponent();
    }

    private void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入的文档",
            Filter = "支持的文档 (*.docx;*.pdf)|*.docx;*.pdf",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true && DataContext is KnowledgeLibraryViewModel viewModel)
        {
            viewModel.ImportFilePath = dialog.FileName;
            if (string.IsNullOrWhiteSpace(viewModel.Title))
            {
                viewModel.Title = Path.GetFileNameWithoutExtension(dialog.FileName);
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
