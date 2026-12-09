using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using DocBlock = System.Windows.Documents.Block;

namespace Secret.App;

internal static class NativeDocuments
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UseTaskLists().Build();

    internal static MarkdownDocument? ParsePreview(string markdown)
    {
        const int nodeLimit = 800;
        if (markdown.Length > 48 * 1024) return null;
        var parsed = Markdown.Parse(markdown, Pipeline);
        return parsed.Descendants().Take(nodeLimit + 1).Count() > nodeLimit ? null : parsed;
    }

    internal static FlowDocument Display(MarkdownDocument markdown)
    {
        var document = new FlowDocument { FontSize = 15, PagePadding = new Thickness(14),
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI") };
        foreach (var block in markdown) document.Blocks.Add(WithBlock(block));
        return document;
    }

    private static DocBlock WithBlock(Markdig.Syntax.Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = WithText(heading.Inline);
                title.FontSize = Math.Max(16, 31 - heading.Level * 3);
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, 13, 0, 5);
                return title;
            case ParagraphBlock paragraph:
                return WithText(paragraph.Inline);
            case ListBlock items:
                var list = new System.Windows.Documents.List
                {
                    MarkerStyle = items.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc
                };
                foreach (var entry in items.OfType<ListItemBlock>())
                {
                    var item = new ListItem();
                    foreach (var sub in entry) item.Blocks.Add(WithBlock(sub));
                    list.ListItems.Add(item);
                }
                return list;
            case CodeBlock code:
                return new Paragraph(new Run(code.Lines.ToString())) { FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 13, Background = new SolidColorBrush(Color.FromRgb(233, 240, 248)), Padding = new Thickness(10) };
            case QuoteBlock quote:
                var section = new Section { Padding = new Thickness(12, 0, 0, 0), BorderThickness = new Thickness(2, 0, 0, 0),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(109, 149, 182)) };
                foreach (var child in quote) section.Blocks.Add(WithBlock(child));
                return section;
            case ThematicBreakBlock:
                return new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Brushes.LightGray };
            case LeafBlock leaf:
                return WithText(leaf.Inline);
            case ContainerBlock container:
                var group = new Section();
                foreach (var child in container) group.Blocks.Add(WithBlock(child));
                return group;
            default:
                return new Paragraph();
        }
    }

    private static Paragraph WithText(ContainerInline? inline)
    {
        var paragraph = new Paragraph();
        Add(paragraph.Inlines, inline);
        return paragraph;
    }

    private static void Add(InlineCollection target, ContainerInline? source)
    {
        for (var node = source?.FirstChild; node is not null; node = node.NextSibling)
        {
            switch (node)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    target.Add(new Run(code.Content) { FontFamily = new FontFamily("Cascadia Mono, Consolas"), Background = Brushes.AliceBlue });
                    break;
                case LineBreakInline line:
                    target.Add(line.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case TaskList task:
                    target.Add(new Run(task.Checked ? "☑ " : "☐ "));
                    break;
                case EmphasisInline emphasis:
                    Span style = emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    Add(style.Inlines, emphasis);
                    target.Add(style);
                    break;
                case ContainerInline container:
                    // Render link labels and image alt text as ordinary text.
                    Add(target, container);
                    break;
                default:
                    target.Add(new Run(node.ToString() ?? ""));
                    break;
            }
        }
    }
}
