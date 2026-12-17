using System.Text;

namespace HMOL.Core.Content;

/// <summary>Markdown 行内片段：纯文本 / 粗体 / 斜体 / 行内代码 / 链接。</summary>
public enum MarkdownInlineKind
{
    Text = 0,
    Bold = 1,
    Italic = 2,
    Code = 3,
    Link = 4
}

/// <summary>一段行内内容。<see cref="Url"/> 只在 <see cref="MarkdownInlineKind.Link"/> 时有值。</summary>
public sealed record MarkdownInline(MarkdownInlineKind Kind, string Text, string Url = "");

/// <summary>一个块级元素。</summary>
public abstract record MarkdownBlock;

/// <summary><c># 标题</c>，<see cref="Level"/> 为 1-6。</summary>
public sealed record MarkdownHeading(int Level, IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

/// <summary>普通段落。</summary>
public sealed record MarkdownParagraph(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

/// <summary>列表：<see cref="Ordered"/> 为 true 表示 <c>1. </c> 这种有序列表，每项是若干行内片段。</summary>
public sealed record MarkdownListBlock(bool Ordered, IReadOnlyList<IReadOnlyList<MarkdownInline>> Items) : MarkdownBlock;

/// <summary><c>&gt; 引用</c>。</summary>
public sealed record MarkdownQuote(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

/// <summary>``` 围起来的代码块（原样保留换行）。</summary>
public sealed record MarkdownCodeBlock(string Text) : MarkdownBlock;

/// <summary>独占一行的图片 <c>![alt](url)</c>。</summary>
public sealed record MarkdownImageBlock(string Url, string Alt) : MarkdownBlock;

/// <summary><c>---</c> 分隔线。</summary>
public sealed record MarkdownDivider : MarkdownBlock;

/// <summary>
/// 精简 Markdown 解析器：只认新闻 / 广告里真正会用到的子集 ——
/// 标题、段落、有序 / 无序列表、引用、代码块、分隔线、独占一行的图片，
/// 行内支持粗体、斜体、行内代码、链接与裸网址。
///
/// <para>
/// 刻意不追求完整规范（没有表格、任务列表、嵌套块、HTML、转义），也不引入第三方库：
/// 面板内容由维护者自己写，够用即可；遇到不认识的行按普通段落处理，绝不抛异常。
/// </para>
/// </summary>
public static class MarkdownLite
{
    /// <summary>把 Markdown 文本解析成块列表。输入为空时返回空列表。</summary>
    public static IReadOnlyList<MarkdownBlock> Parse(string? text)
    {
        var blocks = new List<MarkdownBlock>();

        if (string.IsNullOrWhiteSpace(text)) return blocks;

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;

            var joined = JoinSoftLines(paragraph);
            paragraph.Clear();

            if (joined.Length == 0) return;

            blocks.Add(new MarkdownParagraph(ParseInlines(joined)));
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var raw = lines[index];
            var line = raw.TrimEnd();
            var trimmed = line.Trim();

            // 空行：段落到此为止
            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            // 代码块：一直吃到下一个 ``` 或文本结束
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();

                var code = new StringBuilder();
                index++;

                while (index < lines.Length && !lines[index].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    if (code.Length > 0) code.Append('\n');
                    code.Append(lines[index]);
                    index++;
                }

                blocks.Add(new MarkdownCodeBlock(code.ToString()));
                continue;
            }

            // 分隔线：整行只有 3 个以上的 - / * / _
            if (IsDivider(trimmed))
            {
                FlushParagraph();
                blocks.Add(new MarkdownDivider());
                continue;
            }

            // 标题：# 到 ######，后面可以没有空格（中文写作常见）
            var level = HeadingLevel(trimmed);

            if (level > 0)
            {
                FlushParagraph();
                blocks.Add(new MarkdownHeading(level, ParseInlines(trimmed[level..].TrimStart(' ', '\t', '#'))));
                continue;
            }

            // 引用：连续的 > 行合成一段
            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();

                var quoted = new List<string> { trimmed[1..].TrimStart() };

                while (index + 1 < lines.Length && lines[index + 1].TrimStart().StartsWith('>'))
                {
                    index++;
                    quoted.Add(lines[index].TrimStart()[1..].TrimStart());
                }

                blocks.Add(new MarkdownQuote(ParseInlines(JoinSoftLines(quoted))));
                continue;
            }

            // 图片：整行只有一个 ![alt](url)
            if (trimmed.StartsWith("![", StringComparison.Ordinal) && trimmed.EndsWith(')'))
            {
                if (TryReadImage(trimmed, out var url, out var alt))
                {
                    FlushParagraph();
                    blocks.Add(new MarkdownImageBlock(url, alt));
                    continue;
                }
            }

            // 列表：- / * / + 或 1. 1) ，允许缩进（缩进只用于视觉层次，不建嵌套结构）
            if (TryReadListItem(trimmed, out var ordered, out var itemText))
            {
                FlushParagraph();

                var items = new List<IReadOnlyList<MarkdownInline>> { ParseInlines(itemText) };

                while (index + 1 < lines.Length)
                {
                    var next = lines[index + 1].Trim();

                    // 下一条还在列表里就继续收集；空行或别的东西则结束
                    if (next.Length == 0 || !TryReadListItem(next, out var nextOrdered, out var nextText)) break;
                    if (nextOrdered != ordered) break;

                    index++;
                    items.Add(ParseInlines(nextText));
                }

                blocks.Add(new MarkdownListBlock(ordered, items));
                continue;
            }

            paragraph.Add(trimmed);
        }

        FlushParagraph();

        return blocks;
    }

    /// <summary>
    /// 折叠成「头条条」时用的一行摘要：优先取第一个标题，没有标题就取第一段（再退到引用或第一项列表）。
    /// 标题通常就是这篇新闻的题眼，比正文第一句更适合放在一行的位置。
    /// </summary>
    public static string FirstHeadline(string? text)
    {
        var blocks = Parse(text);

        foreach (var block in blocks)
        {
            switch (block)
            {
                case MarkdownHeading heading:
                    return PlainText(heading.Inlines);

                case MarkdownParagraph paragraph:
                    return PlainText(paragraph.Inlines);

                case MarkdownQuote quote:
                    return PlainText(quote.Inlines);

                case MarkdownListBlock list when list.Items.Count > 0:
                    return PlainText(list.Items[0]);
            }
        }

        return string.Empty;
    }

    /// <summary>把行内片段拼成纯文本（丢掉粗体 / 链接等样式）。</summary>
    public static string PlainText(IReadOnlyList<MarkdownInline> inlines)
    {
        if (inlines.Count == 0) return string.Empty;

        var builder = new StringBuilder();

        foreach (var inline in inlines) builder.Append(inline.Text);

        return builder.ToString().Trim();
    }

    /// <summary>
    /// 解析一段行内文本。按出现顺序识别 <c>`代码`</c>、<c>**粗体**</c>、<c>*斜体*</c> / <c>_斜体_</c>、
    /// <c>[文字](地址)</c> 与裸网址；认不出来的一律按普通文字处理。
    /// </summary>
    public static IReadOnlyList<MarkdownInline> ParseInlines(string text)
    {
        var result = new List<MarkdownInline>();

        if (string.IsNullOrEmpty(text)) return result;

        var buffer = new StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            result.Add(new MarkdownInline(MarkdownInlineKind.Text, buffer.ToString()));
            buffer.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var current = text[i];

            // 行内代码
            if (current == '`')
            {
                var end = text.IndexOf('`', i + 1);

                if (end > i)
                {
                    Flush();
                    result.Add(new MarkdownInline(MarkdownInlineKind.Code, text[(i + 1)..end].Trim()));
                    i = end;
                    continue;
                }
            }

            // 粗体
            if (current == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);

                if (end > i + 2)
                {
                    Flush();
                    result.Add(new MarkdownInline(MarkdownInlineKind.Bold, text[(i + 2)..end]));
                    i = end + 1;
                    continue;
                }
            }

            // 斜体（单个 * 或 _）
            if (current is '*' or '_')
            {
                var end = text.IndexOf(current, i + 1);

                if (end > i + 1)
                {
                    Flush();
                    result.Add(new MarkdownInline(MarkdownInlineKind.Italic, text[(i + 1)..end]));
                    i = end;
                    continue;
                }
            }

            // 链接
            if (current == '[')
            {
                var close = text.IndexOf(']', i + 1);

                if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var paren = text.IndexOf(')', close + 2);

                    if (paren > close)
                    {
                        var label = text[(i + 1)..close];
                        var url = text[(close + 2)..paren].Trim();

                        if (url.Length > 0)
                        {
                            Flush();
                            result.Add(new MarkdownInline(MarkdownInlineKind.Link,
                                label.Length > 0 ? label : url, url));
                            i = paren;
                            continue;
                        }
                    }
                }
            }

            // 裸网址：截到空白或常见的中英文标点为止
            if (current is 'h' or 'H' && IsBareUrlStart(text, i))
            {
                var end = i;

                while (end < text.Length && !char.IsWhiteSpace(text[end]) && !IsUrlStop(text[end])) end++;

                var url = text[i..end].TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '。', '，', '；', '：', '！', '？', '）', '】');

                if (url.Length > 8)
                {
                    Flush();
                    result.Add(new MarkdownInline(MarkdownInlineKind.Link, url, url));
                    i = end - 1;
                    continue;
                }
            }

            buffer.Append(current);
        }

        Flush();

        return result;
    }

    /// <summary>整行是否只有 3 个以上的 <c>-</c> / <c>*</c> / <c>_</c>。</summary>
    private static bool IsDivider(string line)
    {
        if (line.Length < 3) return false;

        var marker = line[0];

        if (marker is not ('-' or '*' or '_')) return false;

        foreach (var c in line)
        {
            if (c != marker) return false;
        }

        return true;
    }

    /// <summary>标题层级：<c>#</c> 的数量（1-6），不是标题返回 0。</summary>
    private static int HeadingLevel(string line)
    {
        var count = 0;

        while (count < line.Length && line[count] == '#') count++;

        if (count is < 1 or > 6) return 0;

        // 「#hashtag」这种没有空格的也算标题，中文写作里很常见
        return count;
    }

    /// <summary>读列表项；不是列表返回 false。</summary>
    private static bool TryReadListItem(string line, out bool ordered, out string text)
    {
        ordered = false;
        text = string.Empty;

        if (line.Length < 2) return false;

        if (line[0] is '-' or '*' or '+')
        {
            if (line.Length < 2 || !char.IsWhiteSpace(line[1])) return false;

            text = line[2..].Trim();
            return text.Length > 0;
        }

        // 有序列表：数字 + . 或 ) + 空白
        var digits = 0;

        while (digits < line.Length && char.IsDigit(line[digits])) digits++;

        if (digits == 0 || digits >= line.Length) return false;
        if (line[digits] is not ('.' or ')')) return false;
        if (digits + 1 >= line.Length || !char.IsWhiteSpace(line[digits + 1])) return false;

        ordered = true;
        text = line[(digits + 2)..].Trim();
        return text.Length > 0;
    }

    /// <summary>读独占一行的图片语法。</summary>
    private static bool TryReadImage(string line, out string url, out string alt)
    {
        url = string.Empty;
        alt = string.Empty;

        var close = line.IndexOf(']');

        if (close < 2 || close + 1 >= line.Length || line[close + 1] != '(') return false;

        var paren = line.IndexOf(')', close + 2);

        if (paren < 0) return false;

        url = line[(close + 2)..paren].Trim();

        // 支持 ![alt](url "title")：标题丢掉
        var space = url.IndexOf(' ');

        if (space > 0) url = url[..space];

        alt = line[2..close].Trim();

        return url.Length > 0;
    }

    /// <summary>是否是裸网址的开头（http:// 或 https://，不区分大小写）。</summary>
    private static bool IsBareUrlStart(string text, int index)
    {
        var rest = text.AsSpan(index);

        return rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>网址在正文里遇到这些字符就该断开（中文句读与括号）。</summary>
    private static bool IsUrlStop(char c)
        => c is '，' or '。' or '；' or '：' or '！' or '？' or '、' or '（' or '）' or '【' or '】' or '《' or '》' or '“' or '”';

    /// <summary>
    /// 把段落里的多行接成一行：中文之间不加空格，英文 / 数字之间才补一个空格。
    /// 不加这一步的话，中文写作习惯里「一行一句」的段落会被塞进一堆多余空格。
    /// </summary>
    private static string JoinSoftLines(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return string.Empty;
        if (lines.Count == 1) return lines[0].Trim();

        var builder = new StringBuilder();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;

            if (builder.Length > 0)
            {
                var last = builder[^1];
                var first = line[0];

                // 两侧都是 ASCII 字母数字 / 标点时才补空格
                if (last < 128 && first < 128 && !char.IsWhiteSpace(last)) builder.Append(' ');
            }

            builder.Append(line);
        }

        return builder.ToString();
    }
}
