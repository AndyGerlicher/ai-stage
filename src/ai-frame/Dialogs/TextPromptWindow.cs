using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiFrame.Dialogs;

/// <summary>Small modal prompt for a required line of text, such as a question or an answer.</summary>
internal sealed class TextPromptWindow : Window
{
    private readonly TextBox _input = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 80,
        MaxHeight = 220,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Margin = new(0, 6, 0, 12),
    };

    private TextPromptWindow(string title, string prompt)
    {
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(245, 245, 245));
        var ok = new Button { Content = "OK", IsDefault = false, Padding = new(16, 5, 16, 5), Margin = new(4) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new(16, 5, 16, 5), Margin = new(4) };
        ok.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_input.Text)) DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new(16) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_input);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => _input.Focus();
    }

    /// <summary>Returns the trimmed text, or null when cancelled.</summary>
    public static string? Ask(Window? owner, string title, string prompt)
    {
        var window = new TextPromptWindow(title, prompt) { Owner = owner };
        return window.ShowDialog() == true ? window._input.Text.Trim() : null;
    }
}
