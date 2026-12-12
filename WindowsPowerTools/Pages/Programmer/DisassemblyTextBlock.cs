using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>地址有效性校验：行数据实现该接口后，反汇编中的地址才会变成可点击超链接。</summary>
    public interface IAddressValidator
    {
        bool IsValidAddress(ulong address);
    }

    /// <summary>
    /// 反汇编文本：自动识别 32 / 64 位十六进制数，只有落在当前进程内存中的有效地址
    /// 才显示为超链接；链接文字颜色与普通文本一致（不加下划线）。
    /// </summary>
    public sealed class DisassemblyTextBlock : ContentControl
    {
        private static readonly Regex AddressPattern = new(
            @"(?<![0-9A-Za-z_])(?:0[xX])?(?<hex>[0-9A-Fa-f]{5,16})(?![0-9A-Za-z_])",
            RegexOptions.Compiled);

        private readonly RichTextBlock _text = new()
        {
            IsTextSelectionEnabled = false,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register(
                nameof(Text),
                typeof(string),
                typeof(DisassemblyTextBlock),
                new PropertyMetadata(string.Empty, OnTextChanged));

        public DisassemblyTextBlock()
        {
            HorizontalContentAlignment = HorizontalAlignment.Left;
            VerticalContentAlignment = VerticalAlignment.Center;
            Content = _text;

            DataContextChanged += (_, _) => Rebuild();
        }

        /// <summary>地址被点击时触发，携带目标地址。</summary>
        public event EventHandler<AddressInvokedEventArgs>? AddressInvoked;

        /// <summary>要显示的反汇编文本。</summary>
        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((DisassemblyTextBlock)d).Rebuild();
        }

        private void Rebuild()
        {
            _text.Blocks.Clear();
            _text.FontFamily = FontFamily;
            _text.FontSize = FontSize;
            _text.Foreground = Foreground;

            string text = Text ?? string.Empty;
            if (text.Length == 0)
            {
                return;
            }

            var paragraph = new Paragraph();
            IAddressValidator? validator = DataContext as IAddressValidator;
            int position = 0;

            foreach (Match match in AddressPattern.Matches(text))
            {
                string hex = match.Groups["hex"].Value;
                if (!ulong.TryParse(
                        hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong address)
                    || validator is null
                    || !validator.IsValidAddress(address))
                {
                    continue;
                }

                if (match.Index > position)
                {
                    paragraph.Inlines.Add(new Run { Text = text[position..match.Index] });
                }

                ulong target = address;
                var link = new Hyperlink
                {
                    UnderlineStyle = UnderlineStyle.None,
                    Foreground = Foreground,
                };

                link.Inlines.Add(new Run { Text = match.Value });
                link.Click += (_, _) => AddressInvoked?.Invoke(
                    this, new AddressInvokedEventArgs(target));
                paragraph.Inlines.Add(link);

                position = match.Index + match.Length;
            }

            if (position < text.Length)
            {
                paragraph.Inlines.Add(new Run { Text = text[position..] });
            }

            _text.Blocks.Add(paragraph);
        }
    }

    /// <summary>反汇编中的地址被点击时携带的目标地址。</summary>
    public sealed class AddressInvokedEventArgs : EventArgs
    {
        public AddressInvokedEventArgs(ulong address) => Address = address;

        public ulong Address { get; }
    }
}
