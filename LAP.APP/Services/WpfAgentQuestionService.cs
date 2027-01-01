using System.Windows;
using System.Windows.Controls;
using LAP.Agent;

namespace LAP.APP.Services;

/// <summary>Диалог вопроса пользователю для инструмента Agent AskUser.</summary>
internal sealed class WpfAgentQuestionService : IAgentUserQuestionService
{
    private readonly Window _owner;

    public WpfAgentQuestionService(Window owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public async Task<string?> AskAsync(string question, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return await _owner.Dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var dialog = new Window
            {
                Title = "Вопрос от Agent",
                Owner = _owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                MinWidth = 480,
                MaxWidth = 720
            };

            var answerBox = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 72,
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(8)
            };

            var okButton = new Button
            {
                Content = "Ответить",
                MinWidth = 110,
                Margin = new Thickness(0, 0, 8, 0),
                IsDefault = true
            };
            var cancelButton = new Button
            {
                Content = "Отмена",
                MinWidth = 110,
                IsCancel = true
            };
            okButton.Click += (_, _) => dialog.DialogResult = true;
            cancelButton.Click += (_, _) => dialog.DialogResult = false;

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };
            buttons.Children.Add(okButton);
            buttons.Children.Add(cancelButton);

            var content = new StackPanel { Margin = new Thickness(20) };
            content.Children.Add(new TextBlock
            {
                Text = question,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 660
            });
            content.Children.Add(answerBox);
            content.Children.Add(buttons);
            dialog.Content = content;
            dialog.Loaded += (_, _) => answerBox.Focus();

            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                _owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (dialog.IsVisible)
                        dialog.Close();
                })));

            return dialog.ShowDialog() == true ? answerBox.Text.Trim() : null;
        }).Task.ConfigureAwait(false);
    }
}
