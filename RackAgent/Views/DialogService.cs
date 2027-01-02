#nullable enable

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

    public Task ShowKnowledgeLibraryAsync()
    {
        var viewModel = services.GetRequiredService<KnowledgeLibraryViewModel>();
        viewModel.Load();

        var window = new KnowledgeLibraryWindow
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow,
        };
        ApplyOwner(window);
        window.ShowDialog();
        return Task.CompletedTask;
    }

    public Task ShowAgentDebugAsync(string? traceId = null)
    {
        ShowAgentDebugCore(traceId);
        return Task.CompletedTask;
    }

    private void ShowAgentDebugCore(string? traceId)
    {
        var viewModel = services.GetRequiredService<AgentDebugViewModel>();
        viewModel.Load(traceId);

        // 非模态打开：不阻塞主会话页面，也不阻塞仍处于打开状态的设置窗口（保留未保存设置）。
        var activeWindow = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        var owner = activeWindow ?? Application.Current?.MainWindow;
        var window = new AgentDebugWindow
        {
            DataContext = viewModel,
            Owner = owner,
        };
        ApplyOwner(window);
        window.Show();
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

    public Task<string?> PromptAsync(string title, string message, string? initialValue = null)
    {
        return RunOnUiThread<string?>(() =>
        {
            var window = new TextPromptWindow(title, message, initialValue);
            return window.ShowDialog() == true ? window.Value : null;
        }, null);
    }

    public Task<bool> ConfirmAsync(string title, string message)
    {
        return RunOnUiThread(() =>
        {
            var window = new ConfirmWindow(title, message);
            return window.ShowDialog() == true;
        }, false);
    }

    /// <summary>
    /// 在 UI 线程上同步执行模态窗口逻辑；没有 <see cref="Application"/>（如单元测试）时返回兜底值。
    /// </summary>
    private static Task<T> RunOnUiThread<T>(Func<T> action, T fallback)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return Task.FromResult(fallback);
        }

        if (dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    private static void ApplyOwner(Window window)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true } && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private static StackPanel CreateRootPanel(string message)
    {
        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
        });

        return panel;
    }

    private static StackPanel CreateButtonRow(string okText, Action onOk)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };

        var ok = CreateDialogButton(okText, isPrimary: true);
        ok.IsDefault = true;
        ok.Click += (_, _) => onOk();

        var cancel = CreateDialogButton("取消", isPrimary: false);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(8, 0, 0, 0);

        row.Children.Add(ok);
        row.Children.Add(cancel);
        return row;
    }

    private static Button CreateDialogButton(string text, bool isPrimary)
    {
        return new Button
        {
            Content = text,
            MinWidth = 84,
            Padding = new Thickness(16, 7, 16, 7),
            Background = new SolidColorBrush(isPrimary ? Color.FromRgb(0x25, 0x63, 0xEB) : Color.FromRgb(0xE9, 0xEE, 0xF7)),
            Foreground = isPrimary ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
    }

    /// <summary>「重命名」用的单行输入窗口。</summary>
    private sealed class TextPromptWindow : Window
    {
        private readonly TextBox _input;

        public TextPromptWindow(string title, string message, string? initialValue)
        {
            Title = title;
            Width = 420;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            ApplyOwner(this);

            _input = new TextBox
            {
                Text = initialValue ?? string.Empty,
                Margin = new Thickness(0, 10, 0, 0),
                Padding = new Thickness(8, 6, 8, 6),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                BorderThickness = new Thickness(1),
                VerticalContentAlignment = VerticalAlignment.Center,
            };

            var panel = CreateRootPanel(message);
            panel.Children.Add(_input);
            panel.Children.Add(CreateButtonRow("确定", () =>
            {
                Value = _input.Text;
                DialogResult = true;
            }));

            Content = panel;
            Loaded += (_, _) =>
            {
                _input.Focus();
                _input.SelectAll();
            };
        }

        /// <summary>用户点击「确定」时输入的内容。</summary>
        public string? Value { get; private set; }
    }

    /// <summary>「删除」等操作用的确认窗口。</summary>
    private sealed class ConfirmWindow : Window
    {
        public ConfirmWindow(string title, string message)
        {
            Title = title;
            Width = 420;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            ApplyOwner(this);

            var panel = CreateRootPanel(message);
            panel.Children.Add(CreateButtonRow("确定", () => DialogResult = true));
            Content = panel;
        }
    }
}
