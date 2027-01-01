using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace LAP.APP.Services;

/// <summary>
/// Лёгкое форматирование сообщений чата в стиле ChatGPT: блоки кода с кнопкой
/// копирования, заголовки, маркированные списки, жирный текст, инлайн-код и ссылки.
/// Без внешних зависимостей.
/// </summary>
internal sealed class ChatMarkdownRenderer
{
    private readonly FrameworkElement _resourceHost;

    // Кисти берём при каждой отрисовке: после смены темы ресурсы заменяются новыми экземплярами.
    private Brush _textBrush => (Brush)_resourceHost.FindResource("TextBrush");
    private Brush _mutedBrush => (Brush)_resourceHost.FindResource("MutedBrush");
    private Brush _surfaceBrush => (Brush)_resourceHost.FindResource("SurfaceRaisedBrush");
    private Brush _borderBrush => (Brush)_resourceHost.FindResource("BorderBrush");
    private Brush _inputBrush => (Brush)_resourceHost.FindResource("InputBrush");

    public ChatMarkdownRenderer(FrameworkElement resourceHost)
    {
        _resourceHost = resourceHost;
    }

    /// <summary>
    /// Добавляет сообщение в документ и возвращает последний абзац,
    /// к которому можно дописать строку статистики. Подпись роли
    /// показывается только для служебных сообщений.
    /// </summary>
    public Paragraph AppendMessage(FlowDocument document, string? caption, string content)
    {
        if (!string.IsNullOrEmpty(caption))
        {
            document.Blocks.Add(new Paragraph(new Run(caption))
            {
                Foreground = _mutedBrush,
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 4)
            });
        }

        Paragraph? lastParagraph = null;
        var textLines = new List<string>();

        void FlushText()
        {
            if (textLines.Count == 0)
                return;
            lastParagraph = AppendTextBlock(document, textLines);
            textLines.Clear();
        }

        string normalized = (content ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushText();
                string language = trimmed[3..].Trim();
                var code = new StringBuilder();
                i++;
                while (i < lines.Length &&
                       !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    if (code.Length > 0)
                        code.Append('\n');
                    code.Append(lines[i]);
                    i++;
                }

                document.Blocks.Add(CreateCodeBlock(language, code.ToString()));
                lastParagraph = null;
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushText();
                continue;
            }

            if (TryGetHeading(trimmed, out int level, out string headingText))
            {
                FlushText();
                double headingSize = level == 1 ? 16 : level == 2 ? 15 : 14;
                var heading = new Paragraph
                {
                    FontSize = headingSize,
                    Margin = new Thickness(0, 6, 0, 3)
                };
                EmojiImageProvider.Append(heading.Inlines, headingText, FontWeights.SemiBold, headingSize);
                document.Blocks.Add(heading);
                lastParagraph = heading;
                continue;
            }

            if (IsBulletLine(trimmed, out string bulletText))
            {
                FlushText();
                var bullet = new Paragraph
                {
                    Margin = new Thickness(14, 0, 0, 2)
                };
                bullet.Inlines.Add(new Run("•  ") { Foreground = _mutedBrush });
                AppendInlineRuns(bullet, bulletText, bold: false);
                document.Blocks.Add(bullet);
                lastParagraph = bullet;
                continue;
            }

            textLines.Add(line);
        }

        FlushText();

        if (lastParagraph is null)
        {
            lastParagraph = new Paragraph { Margin = new Thickness(0) };
            document.Blocks.Add(lastParagraph);
        }

        return lastParagraph;
    }

    private static bool TryGetHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        int index = 0;
        while (index < trimmed.Length && trimmed[index] == '#')
            index++;
        if (index is < 1 or > 6 || index >= trimmed.Length || trimmed[index] != ' ')
            return false;
        level = index;
        text = trimmed[(index + 1)..].Trim();
        return text.Length > 0;
    }

    private static bool IsBulletLine(string trimmed, out string text)
    {
        text = string.Empty;
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
            trimmed.StartsWith("* ", StringComparison.Ordinal) ||
            trimmed.StartsWith("• ", StringComparison.Ordinal))
        {
            text = trimmed[2..].Trim();
            return text.Length > 0;
        }

        return false;
    }

    private Paragraph AppendTextBlock(FlowDocument document, List<string> lines)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 4)
        };

        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
                paragraph.Inlines.Add(new LineBreak());
            AppendInlineRuns(paragraph, lines[i], bold: false);
        }

        document.Blocks.Add(paragraph);
        return paragraph;
    }

    /// <summary>Разбирает строку: `код`, **жирный**, [ссылка](url).</summary>
    private void AppendInlineRuns(Paragraph paragraph, string line, bool bold)
    {
        var plain = new StringBuilder();
        double emojiSize = paragraph.FontSize > 1 ? paragraph.FontSize : 14;

        void FlushPlain()
        {
            if (plain.Length == 0)
                return;
            EmojiImageProvider.Append(
                paragraph.Inlines,
                plain.ToString(),
                bold ? FontWeights.SemiBold : null,
                emojiSize + 2);
            plain.Clear();
        }

        int index = 0;
        while (index < line.Length)
        {
            char current = line[index];

            if (current == '`')
            {
                int end = line.IndexOf('`', index + 1);
                if (end > index + 1)
                {
                    FlushPlain();
                    paragraph.Inlines.Add(new Run(line[(index + 1)..end])
                    {
                        FontFamily = new FontFamily("Consolas"),
                        Background = _surfaceBrush,
                        FontSize = 12
                    });
                    index = end + 1;
                    continue;
                }
            }

            if (current == '*' && index + 1 < line.Length && line[index + 1] == '*')
            {
                int end = line.IndexOf("**", index + 2, StringComparison.Ordinal);
                if (end > index + 2)
                {
                    FlushPlain();
                    AppendInlineRuns(paragraph, line[(index + 2)..end], bold: true);
                    index = end + 2;
                    continue;
                }
            }

            if (current == '[')
            {
                int labelEnd = line.IndexOf(']', index + 1);
                if (labelEnd > index + 1 &&
                    labelEnd + 1 < line.Length &&
                    line[labelEnd + 1] == '(')
                {
                    int urlEnd = line.IndexOf(')', labelEnd + 2);
                    if (urlEnd > labelEnd + 2)
                    {
                        string url = line[(labelEnd + 2)..urlEnd].Trim();
                        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
                            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            FlushPlain();
                            var link = new Hyperlink(new Run(line[(index + 1)..labelEnd]))
                            {
                                NavigateUri = uri,
                                Foreground = _textBrush,
                                ToolTip = url
                            };
                            link.RequestNavigate += (_, e) =>
                            {
                                try
                                {
                                    Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
                                    {
                                        UseShellExecute = true
                                    });
                                }
                                catch
                                {
                                    // Ссылку не удалось открыть: сообщение не ломается.
                                }
                                e.Handled = true;
                            };
                            paragraph.Inlines.Add(link);
                            index = urlEnd + 1;
                            continue;
                        }
                    }
                }
            }

            plain.Append(current);
            index++;
        }

        FlushPlain();
    }

    private BlockUIContainer CreateCodeBlock(string language, string code)
    {
        var panel = new DockPanel { LastChildFill = true };

        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 4)
        };
        var languageText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "код" : language,
            Foreground = _mutedBrush,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(languageText, Dock.Left);
        header.Children.Add(languageText);

        var copyButton = new Button
        {
            Content = "Копировать",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 0,
            MinWidth = 0,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = _surfaceBrush,
            Foreground = _mutedBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            ToolTip = "Скопировать код"
        };
        copyButton.Click += async (_, _) =>
        {
            try
            {
                Clipboard.SetText(code);
            }
            catch
            {
                return;
            }

            copyButton.Content = "Скопировано";
            try
            {
                await Task.Delay(1200);
            }
            catch
            {
                return;
            }

            if (copyButton.IsLoaded)
                copyButton.Content = "Копировать";
        };
        DockPanel.SetDock(copyButton, Dock.Right);
        header.Children.Add(copyButton);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var codeBox = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = _textBrush,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Padding = new Thickness(0),
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        panel.Children.Add(codeBox);

        return new BlockUIContainer(new Border
        {
            Background = _inputBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 2, 0, 8),
            Child = panel
        })
        {
            Margin = new Thickness(0)
        };
    }

    /// <summary>
    /// Сообщение пользователя как округлая карточка (как в DeepSeek/ChatGPT):
    /// без подписи «[ТЫ]», с мягким фоном и кнопками внутри карточки.
    /// </summary>
    public BlockUIContainer CreateUserMessageCard(string content, FrameworkElement footer, double maxWidth)
    {
        var stack = new StackPanel();

        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = _textBrush,
            MaxWidth = maxWidth
        };
        EmojiImageProvider.AppendToTextBlock(text, content, null, 16);
        stack.Children.Add(text);

        footer.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(footer);

        var card = new Border
        {
            Background = _surfaceBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            MaxWidth = maxWidth + 26,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = stack
        };

        return new BlockUIContainer(card)
        {
            Margin = new Thickness(0, 2, 0, 10)
        };
    }
}
