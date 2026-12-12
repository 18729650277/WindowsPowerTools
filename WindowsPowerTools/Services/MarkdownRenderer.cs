using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Markdig;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 把 Markdown 渲染成原生 WinUI 控件（不使用 WebView）：
    /// 文本交给 RichTextBlock，代码块 / 引用 / 列表 / 表格用常用控件拼装，
    /// 行内与独立公式交给 CSharpMath 渲染成位图。
    /// </summary>
    internal static class MarkdownRenderer
    {
        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .UseMathematics()
            .Build();

        private static readonly SolidColorBrush CodeBackgroundDark = new(Color.FromArgb(28, 255, 255, 255));
        private static readonly SolidColorBrush CodeBackgroundLight = new(Color.FromArgb(18, 0, 0, 0));
        private static readonly SolidColorBrush TableHeaderBackgroundDark = new(Color.FromArgb(40, 255, 255, 255));
        private static readonly SolidColorBrush TableHeaderBackgroundLight = new(Color.FromArgb(26, 0, 0, 0));
        private static readonly SolidColorBrush DividerBrush = new(Color.FromArgb(60, 128, 128, 128));
        private static readonly SolidColorBrush QuoteBrush = new(Color.FromArgb(120, 128, 128, 128));
        private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

        /// <summary>代码块最多显示的行数，超出部分折叠在内部滚动区域里。</summary>
        private const int CodeVisibleLines = 5;

        private const double CodeFontSize = 12.5;
        private const double CodeLineHeight = 17;

        // 参考链接行：[1] 标题 - https://example.com/page
        private static readonly Regex ReferenceLine = new(
            @"^\s*(?:[-*+]\s*)?\[(\d+)\]\s*(.+?)\s*(?:[-–—|:：]\s*)?(https?://[^\s<>]+)\s*$",
            RegexOptions.Compiled);

        // 正文里的引用角标：[1] [2] …
        private static readonly Regex CitationMarker = new(@"\[(\d{1,3})\]", RegexOptions.Compiled);

        /// <param name="renderMath">为 false 时公式先显示 LaTeX 原文（流式输出期间用，结束后再排版）。</param>
        public static void Render(string? markdown, Panel target, bool dark, bool renderMath = true)
        {
            target.Children.Clear();

            string normalized = NormalizeMathDelimiters(markdown ?? string.Empty);
            MarkdownDocument document = Markdown.Parse(normalized, Pipeline);
            AddBlocks(document, target, dark, renderMath);
        }

        private static void AddBlocks(ContainerBlock container, Panel target, bool dark, bool renderMath)
        {
            foreach (Markdig.Syntax.Block block in container)
            {
                switch (block)
                {
                    case HeadingBlock heading:
                        target.Children.Add(CreateHeading(heading, dark, renderMath));
                        break;

                    case ParagraphBlock paragraph:
                        // 形如「[1] 标题 - https://…」的参考链接按来源列表排版，其余按普通段落
                        if (!TryAddReferenceList(paragraph, target))
                        {
                            target.Children.Add(CreateParagraph(paragraph, dark, renderMath));
                        }
                        break;

                    case ListBlock list:
                        AddList(list, target, dark, renderMath);
                        break;

                    case QuoteBlock quote:
                        AddQuote(quote, target, dark, renderMath);
                        break;

                    case MathBlock math:
                        target.Children.Add(CreateMathBlock(math, dark, renderMath));
                        break;

                    case FencedCodeBlock fenced:
                        target.Children.Add(CreateCodeBlock(fenced.Lines.ToString(), fenced.Info, dark));
                        break;

                    case CodeBlock code:
                        target.Children.Add(CreateCodeBlock(code.Lines.ToString(), null, dark));
                        break;

                    case ThematicBreakBlock:
                        target.Children.Add(new Border
                        {
                            Height = 1,
                            Margin = new Thickness(0, 6, 0, 10),
                            Background = DividerBrush,
                        });
                        break;

                    case Table table:
                        AddTable(table, target, dark, renderMath);
                        break;

                    case HtmlBlock:
                        // 不渲染原始 HTML，避免出现难看的标签文本
                        break;

                    case ContainerBlock nested:
                        AddBlocks(nested, target, dark, renderMath);
                        break;
                }
            }
        }

        private static TextBlock CreateHeading(HeadingBlock heading, bool dark, bool renderMath)
        {
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 4),
                FontSize = heading.Level switch
                {
                    1 => 22,
                    2 => 19,
                    3 => 17,
                    _ => 15,
                },
            };

            AppendInlines(heading.Inline?.FirstChild, text.Inlines, dark, renderMath);
            return text;
        }

        private static RichTextBlock CreateParagraph(ParagraphBlock paragraph, bool dark, bool renderMath)
        {
            var text = new RichTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Margin = new Thickness(0, 0, 0, 6),
            };

            var content = new Paragraph();
            AppendInlines(paragraph.Inline?.FirstChild, content.Inlines, dark, renderMath);
            text.Blocks.Add(content);
            return text;
        }

        /// <summary>
        /// 整段都是「[N] 标题 - 网址」时，渲染成来源列表：序号徽标 + 可点击标题 + 域名。
        /// 只要有一行不符合格式就返回 false，交回普通段落渲染。
        /// </summary>
        private static bool TryAddReferenceList(ParagraphBlock paragraph, Panel target)
        {
            var builder = new StringBuilder();
            AppendPlainText(paragraph.Inline?.FirstChild, builder, "\n");

            string[] lines = builder.ToString()
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray();

            if (lines.Length == 0 || lines.Length > 30)
            {
                return false;
            }

            // 常见写法是「参考链接」小标题 + 若干条来源（同一段落内的软换行），
            // 首行不是来源时把它当作列表标题单独渲染。
            int start = 0;
            if (lines.Length >= 2
                && !ReferenceLine.IsMatch(lines[0])
                && lines[0].Length <= 20
                && !lines[0].Contains("://", StringComparison.Ordinal))
            {
                start = 1;
            }

            var matches = new List<Match>();
            for (int i = start; i < lines.Length; i++)
            {
                Match match = ReferenceLine.Match(lines[i]);
                if (!match.Success)
                {
                    return false;
                }

                matches.Add(match);
            }

            if (start == 1)
            {
                target.Children.Add(new TextBlock
                {
                    Text = lines[0],
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 4),
                    IsTextSelectionEnabled = true,
                });
            }

            var list = new StackPanel
            {
                Spacing = 3,
                Margin = new Thickness(0, 2, 0, 8),
            };

            foreach (Match match in matches)
            {
                list.Children.Add(CreateReferenceRow(match));
            }

            target.Children.Add(list);
            return true;
        }

        private static UIElement CreateReferenceRow(Match match)
        {
            string title = match.Groups[2].Value.Trim().Trim('-', '–', '—', '|', '：', ':', ' ');
            string url = match.Groups[3].Value.Trim().TrimEnd('。', '，', ',', '.', '；', ';', '）', ')');

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Background = DividerBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = match.Groups[1].Value,
                    FontSize = 11,
                },
            };
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);

            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var hyperlink = new Hyperlink();
            bool hasUri = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri);
            if (hasUri)
            {
                hyperlink.NavigateUri = uri;
            }

            hyperlink.Inlines.Add(new Run { Text = title.Length > 0 ? title : url });
            text.Inlines.Add(hyperlink);

            if (hasUri)
            {
                ToolTipService.SetToolTip(hyperlink, url);
                text.Inlines.Add(new Run
                {
                    Text = "  " + uri!.Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase),
                    FontSize = 11.5,
                    Foreground = QuoteBrush,
                });
            }

            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            return row;
        }

        private static void AddList(ListBlock list, Panel target, bool dark, bool renderMath)
        {
            int index = 1;

            foreach (Markdig.Syntax.Block block in list)
            {
                if (block is not ListItemBlock item)
                {
                    continue;
                }

                var row = new Grid { Margin = new Thickness(4, 0, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var bullet = new TextBlock
                {
                    Text = list.IsOrdered ? $"{index}." : "•",
                    VerticalAlignment = VerticalAlignment.Top,
                };
                Grid.SetColumn(bullet, 0);
                row.Children.Add(bullet);

                var content = new StackPanel { Spacing = 2 };
                AddBlocks(item, content, dark, renderMath);
                Grid.SetColumn(content, 1);
                row.Children.Add(content);

                target.Children.Add(row);
                index++;
            }
        }

        private static void AddQuote(QuoteBlock quote, Panel target, bool dark, bool renderMath)
        {
            var inner = new StackPanel { Spacing = 2 };
            AddBlocks(quote, inner, dark, renderMath);

            target.Children.Add(new Border
            {
                BorderThickness = new Thickness(3, 0, 0, 0),
                BorderBrush = QuoteBrush,
                Padding = new Thickness(10, 2, 0, 2),
                Margin = new Thickness(0, 2, 0, 8),
                Child = inner,
            });
        }

        /// <summary>
        /// 代码块：顶部一行「语言 + 复制」，正文最多显示 5 行，超出部分折叠在内部滚动区，
        /// 内容更新（流式输出）后自动滚动到最底部，保证总能看到最新几行。
        /// </summary>
        private static UIElement CreateCodeBlock(string code, string? language, bool dark)
        {
            string content = code.TrimEnd('\r', '\n');

            var codeText = new TextBlock
            {
                Text = content,
                FontFamily = new FontFamily("Consolas"),
                FontSize = CodeFontSize,
                LineHeight = CodeLineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true,
            };

            var scroll = new ScrollViewer
            {
                Content = codeText,
                MaxHeight = CodeLineHeight * CodeVisibleLines,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Enabled,
            };

            void ScrollToBottom()
            {
                scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            }

            scroll.Loaded += (_, _) => scroll.DispatcherQueue.TryEnqueue(ScrollToBottom);
            codeText.SizeChanged += (_, _) => scroll.DispatcherQueue.TryEnqueue(ScrollToBottom);

            var copyIcon = new FontIcon { Glyph = "\uE8C8", FontSize = 12 };
            var copyButton = new Button
            {
                Content = copyIcon,
                Width = 26,
                Height = 22,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Background = TransparentBrush,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(copyButton, Localization.T("AiCodeCopy"));

            copyButton.Click += async (_, _) =>
            {
                try
                {
                    var package = new DataPackage();
                    package.SetText(content);
                    Clipboard.SetContent(package);

                    copyIcon.Glyph = "\uE73E";
                    ToolTipService.SetToolTip(copyButton, Localization.T("AiCodeCopied"));
                    await Task.Delay(1500);
                    copyIcon.Glyph = "\uE8C8";
                    ToolTipService.SetToolTip(copyButton, Localization.T("AiCodeCopy"));
                }
                catch (Exception ex)
                {
                    AppLog.Error("复制代码失败", ex);
                }
            };

            var header = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string label = language?.Trim() ?? string.Empty;
            if (label.Length > 0)
            {
                var languageText = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    Foreground = QuoteBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(languageText, 0);
                header.Children.Add(languageText);
            }

            Grid.SetColumn(copyButton, 1);
            header.Children.Add(copyButton);

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(header, 0);
            Grid.SetRow(scroll, 1);
            layout.Children.Add(header);
            layout.Children.Add(scroll);

            var block = new Border
            {
                Background = dark ? CodeBackgroundDark : CodeBackgroundLight,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 8),
                Margin = new Thickness(0, 2, 0, 8),
                Child = layout,
            };
            return block;
        }

        private static UIElement CreateMathBlock(MathBlock math, bool dark, bool renderMath)
        {
            string latex = math.Lines.ToString().Trim();

            if (!renderMath)
            {
                return new TextBlock
                {
                    Text = latex,
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6),
                };
            }

            var image = new Image
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 6),
            };

            _ = LatexRenderer.ApplyAsync(image, latex, 16, dark);

            // 长公式（矩阵、多行推导）可能比气泡宽，允许横向滚动查看完整内容
            return new ScrollViewer
            {
                Content = image,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollMode = ScrollMode.Disabled,
            };
        }

        /// <summary>
        /// 渲染 Markdown 表格：带边框和表头底色，列宽随内容自适应、过宽时可横向滚动；
        /// 单元格内支持粗体、行内代码、链接与公式。
        /// </summary>
        private static void AddTable(Table table, Panel target, bool dark, bool renderMath)
        {
            var rows = table.OfType<TableRow>().ToList();
            if (rows.Count == 0)
            {
                return;
            }

            int columnCount = table.ColumnDefinitions.Count;
            foreach (TableRow row in rows)
            {
                columnCount = Math.Max(columnCount, row.OfType<TableCell>().Count());
            }

            if (columnCount == 0)
            {
                return;
            }

            var grid = new Grid();
            for (int column = 0; column < columnCount; column++)
            {
                // 等分列宽并随容器拉伸；单元格内容自动换行，窄窗口下也不会撑破气泡
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });
            }

            for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                TableRow row = rows[rowIndex];
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                int columnIndex = 0;
                foreach (TableCell cell in row.OfType<TableCell>())
                {
                    if (columnIndex >= columnCount)
                    {
                        break;
                    }

                    Border border = CreateTableCell(
                        cell,
                        row.IsHeader,
                        columnIndex,
                        rowIndex,
                        rows.Count,
                        columnCount,
                        GetColumnAlignment(table, columnIndex),
                        dark,
                        renderMath);

                    Grid.SetRow(border, rowIndex);
                    Grid.SetColumn(border, columnIndex);
                    grid.Children.Add(border);
                    columnIndex++;
                }
            }

            target.Children.Add(new Border
            {
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Background = dark ? CodeBackgroundDark : CodeBackgroundLight,
                Margin = new Thickness(0, 4, 0, 8),
                Child = grid,
            });
        }

        private static TableColumnAlign? GetColumnAlignment(Table table, int index)
        {
            return index >= 0 && index < table.ColumnDefinitions.Count
                ? table.ColumnDefinitions[index].Alignment
                : null;
        }

        private static Border CreateTableCell(
            TableCell cell,
            bool isHeader,
            int columnIndex,
            int rowIndex,
            int rowCount,
            int columnCount,
            TableColumnAlign? alignment,
            bool dark,
            bool renderMath)
        {
            var text = new RichTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 13,
                FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                TextAlignment = alignment switch
                {
                    TableColumnAlign.Center => TextAlignment.Center,
                    TableColumnAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                },
            };

            var content = new Paragraph { Margin = new Thickness(0) };
            foreach (Markdig.Syntax.Block block in cell)
            {
                if (block is ParagraphBlock paragraph)
                {
                    AppendInlines(paragraph.Inline?.FirstChild, content.Inlines, dark, renderMath);
                }
            }

            text.Blocks.Add(content);

            return new Border
            {
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(
                    0,
                    0,
                    columnIndex == columnCount - 1 ? 0 : 1,
                    rowIndex == rowCount - 1 ? 0 : 1),
                Background = isHeader
                    ? (dark ? TableHeaderBackgroundDark : TableHeaderBackgroundLight)
                    : TransparentBrush,
                Padding = new Thickness(9, 6, 9, 6),
                Child = text,
            };
        }

        private static void AppendPlainText(Markdig.Syntax.Inlines.Inline? inline, StringBuilder builder, string lineBreak = " ")
        {
            while (inline is not null)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        builder.Append(literal.Content.ToString());
                        break;
                    case CodeInline code:
                        builder.Append(code.Content.ToString());
                        break;
                    case MathInline math:
                        builder.Append(math.Content);
                        break;
                    case LineBreakInline:
                        builder.Append(lineBreak);
                        break;
                    case LinkDelimiterInline delimiter:
                        builder.Append('[');
                        AppendPlainText(delimiter.FirstChild, builder, lineBreak);
                        break;
                    case ContainerInline container:
                        AppendPlainText(container.FirstChild, builder, lineBreak);
                        break;
                }

                inline = inline.NextSibling;
            }
        }

        private static void AppendInlines(Markdig.Syntax.Inlines.Inline? inline, InlineCollection inlines, bool dark, bool renderMath)
        {
            // Markdig 会把「[1]」拆成好几个文本片段（"[" 和 "1]"），甚至保留未成链接的
            // LinkDelimiterInline；先按顺序拼回连续文本，再统一识别引用角标。
            var pending = new System.Text.StringBuilder();

            void FlushPending()
            {
                if (pending.Length == 0)
                {
                    return;
                }

                AppendLiteral(pending.ToString(), inlines);
                pending.Clear();
            }

            while (inline is not null)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        pending.Append(literal.Content.ToString());
                        break;

                    case LinkDelimiterInline delimiter:
                        // 没有对应链接定义的「[」：Markdig 保留为定界符节点，内容在其子节点里
                        pending.Append('[');
                        AppendPlainText(delimiter.FirstChild, pending);
                        break;

                    case EmphasisInline emphasis:
                        FlushPending();
                        Span span = emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                        AppendInlines(emphasis.FirstChild, span.Inlines, dark, renderMath);
                        inlines.Add(span);
                        break;

                    case CodeInline code:
                        FlushPending();
                        inlines.Add(new Run
                        {
                            Text = code.Content.ToString(),
                            FontFamily = new FontFamily("Consolas"),
                        });
                        break;

                    case LinkInline link:
                        FlushPending();
                        var hyperlink = new Hyperlink();
                        // 普通 Markdown 链接（如 [1](https://…)）也要能点击打开浏览器
                        if (!string.IsNullOrWhiteSpace(link.Url)
                            && Uri.TryCreate(link.Url, UriKind.Absolute, out Uri? linkUri)
                            && (linkUri.Scheme == Uri.UriSchemeHttp || linkUri.Scheme == Uri.UriSchemeHttps))
                        {
                            hyperlink.NavigateUri = linkUri;
                        }

                        AppendInlines(link.FirstChild, hyperlink.Inlines, dark, renderMath);
                        inlines.Add(hyperlink);
                        break;

                    case MathInline math:
                        FlushPending();
                        if (renderMath)
                        {
                            var image = new Image
                            {
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(2, 0, 2, 0),
                            };

                            _ = LatexRenderer.ApplyAsync(
                                image,
                                math.Content.ToString().Trim(),
                                12,
                                dark,
                                alignBaseline: true);
                            inlines.Add(new InlineUIContainer
                            {
                                Child = image,
                            });
                        }
                        else
                        {
                            inlines.Add(new Run { Text = "$" + math.Content + "$" });
                        }

                        break;

                    case LineBreakInline:
                        FlushPending();
                        inlines.Add(new LineBreak());
                        break;

                    case HtmlInline:
                        break;

                    case ContainerInline container:
                        FlushPending();
                        AppendInlines(container.FirstChild, inlines, dark, renderMath);
                        break;
                }

                inline = inline.NextSibling;
            }

            FlushPending();
        }

        /// <summary>
        /// 输出普通文本；遇到正文里的引用角标「[1]」时改用小圆角徽标渲染，
        /// 与文末来源列表的序号样式保持一致。
        /// </summary>
        private static void AppendLiteral(string content, InlineCollection inlines)
        {
            int start = 0;

            foreach (Match match in CitationMarker.Matches(content))
            {
                if (match.Index > start)
                {
                    inlines.Add(new Run { Text = content[start..match.Index] });
                }

                inlines.Add(CreateCitationBadge(match.Groups[1].Value));
                start = match.Index + match.Length;
            }

            if (start < content.Length)
            {
                inlines.Add(new Run { Text = content[start..] });
            }
        }

        /// <summary>正文引用角标：浅灰底的小圆角序号（只保留数字，不再显示方括号）。</summary>
        private static InlineUIContainer CreateCitationBadge(string number)
        {
            var badge = new Border
            {
                Background = DividerBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 0, 4, 1),
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock
                {
                    Text = number,
                    FontSize = 10.5,
                },
            };

            return new InlineUIContainer { Child = badge };
        }

        /// <summary>
        /// 统一公式定界符：模型常写 \[...\]、\(...\) 或把 $$...$$ 放在同一行，
        /// 而 Markdig 只识别 $...$ 行内公式与独占一行的 $$ 块，这里先转换成它能解析的写法。
        /// 代码块（``` / ~~~）内的内容原样保留。
        /// </summary>
        private static string NormalizeMathDelimiters(string markdown)
        {
            if (markdown.Length == 0)
            {
                return markdown;
            }

            var builder = new StringBuilder(markdown.Length + 32);
            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            bool inFence = false;
            bool inDisplayMath = false;

            foreach (string line in lines)
            {
                if (!inDisplayMath)
                {
                    string trimmed = line.TrimStart();
                    if (trimmed.StartsWith("```", StringComparison.Ordinal)
                        || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                    {
                        inFence = !inFence;
                        builder.Append(line).Append('\n');
                        continue;
                    }
                }

                if (inFence)
                {
                    builder.Append(line).Append('\n');
                    continue;
                }

                AppendNormalizedLine(builder, line, ref inDisplayMath);
                builder.Append('\n');
            }

            return builder.ToString();
        }

        private static void AppendNormalizedLine(StringBuilder builder, string line, ref bool inDisplayMath)
        {
            // 跨行 \[ ... \] 的续行：遇到结束符换成 $$，并退出块公式状态
            if (inDisplayMath)
            {
                int close = line.IndexOf("\\]", StringComparison.Ordinal);
                if (close < 0)
                {
                    builder.Append(line);
                    return;
                }

                inDisplayMath = false;
                builder.Append(line, 0, close).Append("$$").Append(line, close + 2, line.Length - close - 2);
                return;
            }

            int index = 0;
            while (index < line.Length)
            {
                char current = line[index];

                // 行内代码保持原样，避免把示例里的定界符也转换掉
                if (current == '`')
                {
                    int end = line.IndexOf('`', index + 1);
                    if (end < 0)
                    {
                        builder.Append(line, index, line.Length - index);
                        return;
                    }

                    builder.Append(line, index, end - index + 1);
                    index = end + 1;
                    continue;
                }

                if (current == '\\' && index + 1 < line.Length)
                {
                    char next = line[index + 1];

                    // \[ ... \] → 独占一行的 $$ 块
                    if (next == '[')
                    {
                        int close = line.IndexOf("\\]", index + 2, StringComparison.Ordinal);
                        if (close >= 0)
                        {
                            builder.Append("\n$$\n")
                                   .Append(line, index + 2, close - index - 2)
                                   .Append("\n$$\n");
                            index = close + 2;
                            continue;
                        }

                        inDisplayMath = true;
                        builder.Append("\n$$\n").Append(line, index + 2, line.Length - index - 2);
                        return;
                    }

                    // \( ... \) → 行内 $...$
                    if (next == '(')
                    {
                        int close = line.IndexOf("\\)", index + 2, StringComparison.Ordinal);
                        if (close >= 0)
                        {
                            builder.Append('$')
                                   .Append(line, index + 2, close - index - 2)
                                   .Append('$');
                            index = close + 2;
                            continue;
                        }
                    }
                }

                // 同一行的 $$...$$ → 独占一行的块，否则会被当成行内公式渲染得很小
                if (current == '$' && index + 1 < line.Length && line[index + 1] == '$')
                {
                    int close = line.IndexOf("$$", index + 2, StringComparison.Ordinal);
                    if (close >= 0)
                    {
                        string formula = line.Substring(index + 2, close - index - 2).Trim();
                        if (formula.Length > 0)
                        {
                            builder.Append("\n$$\n").Append(formula).Append("\n$$\n");
                            index = close + 2;
                            continue;
                        }
                    }
                }

                builder.Append(current);
                index++;
            }
        }
    }
}
