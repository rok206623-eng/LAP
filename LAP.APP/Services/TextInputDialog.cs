using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LAP.APP.Services;

/// <summary>Небольшой модальный диалог ввода строки (переименование разговора).</summary>
internal static class TextInputDialog
{
    public static string? Show(Window owner, string title, string prompt, string initialText)
    {
        var window = new Window
        {
            Owner = owner,
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x0D, 0x0D)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC))
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = prompt,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0x9B)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var textBox = new TextBox
        {
            Text = initialText,
            Height = 34,
            FontSize = 13,
            Padding = new Thickness(8, 5, 8, 5),
            Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x0F, 0x0F)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2E)),
            CaretBrush = Brushes.White
        };
        panel.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };

        var okButton = CreateButton("Сохранить");
        okButton.IsDefault = true;
        okButton.Margin = new Thickness(0, 0, 8, 0);
        okButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(textBox.Text))
                return;
            window.DialogResult = true;
        };
        buttons.Children.Add(okButton);

        var cancelButton = CreateButton("Отмена");
        cancelButton.IsCancel = true;
        cancelButton.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(cancelButton);
        panel.Children.Add(buttons);

        window.Content = panel;
        window.Loaded += (_, _) =>
        {
            textBox.Focus();
            textBox.SelectAll();
        };

        return window.ShowDialog() == true ? textBox.Text.Trim() : null;
    }

    private static Button CreateButton(string text) =>
        new()
        {
            Content = text,
            MinWidth = 90,
            MinHeight = 30,
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x24)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2E)),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
}
