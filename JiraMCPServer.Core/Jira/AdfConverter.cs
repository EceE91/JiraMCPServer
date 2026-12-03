using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JiraMCPServer.Core.Jira;

/// <summary>
/// Converts Atlassian Document Format (ADF), the nested JSON that Jira Cloud uses for descriptions and
/// comments, into plain text that is suitable for embeddings and for showing to a language model.
/// </summary>
/// <remarks>
/// ADF is a tree: a "doc" node contains block nodes (paragraph, heading, list, table, code block, ...), and
/// those contain inline nodes (text, mention, emoji, link card, ...). We walk the tree recursively, keep the
/// text, and keep just enough structure (line breaks, list markers, table cells) for the result to stay
/// readable. Formatting like bold or colours is dropped, and images and attachments are skipped.
/// See https://developer.atlassian.com/cloud/jira/platform/apis/document/structure/
/// </remarks>
public static class AdfConverter
{
    public static string? ToPlainText(JsonElement adf)
    {
        // Older APIs and some fields return plain strings instead of ADF.
        if (adf.ValueKind == JsonValueKind.String)
            return Normalize(adf.GetString());
        if (adf.ValueKind != JsonValueKind.Object)
            return null;

        var builder = new StringBuilder();
        AppendNode(builder, adf, listPrefix: null);
        return Normalize(builder.ToString());
    }

    /// <summary>
    /// The opposite direction, used when writing to Jira: turns plain text into a minimal ADF document.
    /// Blocks separated by a blank line become paragraphs, single line breaks become hard breaks, and a block
    /// whose lines all start with "- " becomes a bullet list.
    /// </summary>
    public static JsonObject FromPlainText(string text)
    {
        var blocks = text.ReplaceLineEndings("\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var content = new JsonArray();
        foreach (var block in blocks)
        {
            var lines = block.Split('\n');
            if (lines.All(l => l.StartsWith("- ")))
            {
                var items = lines.Select(l =>
                    (JsonNode)new JsonObject { ["type"] = "listItem", ["content"] = new JsonArray(Paragraph([l[2..]])) }
                );
                content.Add(new JsonObject { ["type"] = "bulletList", ["content"] = new JsonArray(items.ToArray()) });
            }
            else
            {
                content.Add(Paragraph(lines));
            }
        }

        return new JsonObject
        {
            ["type"] = "doc",
            ["version"] = 1,
            ["content"] = content,
        };

        static JsonObject Paragraph(IReadOnlyList<string> lines)
        {
            var inline = new JsonArray();
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                    inline.Add(new JsonObject { ["type"] = "hardBreak" });
                // ADF rejects empty text nodes, so skip blank lines inside a block.
                if (lines[i].Length > 0)
                    inline.Add(new JsonObject { ["type"] = "text", ["text"] = lines[i] });
            }
            return new JsonObject { ["type"] = "paragraph", ["content"] = inline };
        }
    }

    private static void AppendNode(StringBuilder builder, JsonElement node, string? listPrefix)
    {
        var type = node.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;

        switch (type)
        {
            case "text":
                builder.Append(GetString(node, "text"));
                break;

            case "hardBreak":
                builder.Append('\n');
                break;

            // Inline nodes whose readable text lives in their attributes.
            case "mention":
                builder.Append(GetAttr(node, "text") ?? "@user");
                break;
            case "emoji":
                builder.Append(GetAttr(node, "text") ?? GetAttr(node, "shortName"));
                break;
            case "status":
                builder.Append('[').Append(GetAttr(node, "text")).Append(']');
                break;
            case "inlineCard":
            case "blockCard":
            case "embedCard":
                builder.Append(GetAttr(node, "url"));
                break;
            case "date":
                if (long.TryParse(GetAttr(node, "timestamp"), out var ms))
                {
                    builder.Append(DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd"));
                }
                break;

            // Block nodes: render their children, then end the block with a blank line.
            case "paragraph":
            case "heading":
            case "blockquote":
            case "panel":
            case "expand":
            case "nestedExpand":
                if (type is "expand" or "nestedExpand" && GetAttr(node, "title") is { Length: > 0 } title)
                {
                    builder.Append(title).Append('\n');
                }
                AppendChildren(builder, node, listPrefix);
                builder.Append("\n\n");
                break;

            case "codeBlock":
                builder.Append("```\n");
                AppendChildren(builder, node, listPrefix);
                builder.Append("\n```\n\n");
                break;

            case "rule":
                builder.Append("---\n\n");
                break;

            // Lists: prefix each item with "- " or "1. ", and indent nested lists.
            case "bulletList":
            case "orderedList":
                AppendList(builder, node, ordered: type == "orderedList", listPrefix);
                break;

            // Tables: one row per line, cells separated by " | ".
            case "table":
                foreach (var row in Children(node))
                {
                    var cells = Children(row)
                        .Select(cell =>
                        {
                            var cellText = new StringBuilder();
                            AppendChildren(cellText, cell, listPrefix);
                            return cellText.ToString().Trim().ReplaceLineEndings(" ");
                        });
                    builder.Append(string.Join(" | ", cells)).Append('\n');
                }
                builder.Append('\n');
                break;

            // Images, attachments and other media have no text worth embedding.
            case "mediaSingle":
            case "mediaGroup":
            case "mediaInline":
            case "media":
                break;

            // "doc" and any node type we don't know yet: just render whatever is inside.
            default:
                AppendChildren(builder, node, listPrefix);
                break;
        }
    }

    private static void AppendList(StringBuilder builder, JsonElement list, bool ordered, string? parentPrefix)
    {
        var indent = parentPrefix is null ? "" : new string(' ', parentPrefix.Length);
        var number = 1;

        foreach (var item in Children(list))
        {
            var marker = ordered ? $"{number++}. " : "- ";
            builder.Append(indent).Append(marker);

            // A list item holds paragraphs and possibly nested lists. Render it on its own, then trim the
            // blank lines that paragraphs add so each item stays on a compact line.
            var itemText = new StringBuilder();
            AppendChildren(itemText, item, indent + marker);
            builder.Append(itemText.ToString().Trim('\n').Replace("\n\n", "\n")).Append('\n');
        }

        // End the list with a blank line, unless it is nested inside another list item.
        if (parentPrefix is null)
            builder.Append('\n');
    }

    private static void AppendChildren(StringBuilder builder, JsonElement node, string? listPrefix)
    {
        foreach (var child in Children(node))
        {
            // Inside a list item, a nested list must start on a new line.
            if (listPrefix is not null && IsList(child) && builder.Length > 0 && builder[^1] != '\n')
            {
                builder.Append('\n');
            }
            AppendNode(builder, child, listPrefix);
        }
    }

    private static IEnumerable<JsonElement> Children(JsonElement node) =>
        node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray()
            : [];

    private static bool IsList(JsonElement node) => GetString(node, "type") is "bulletList" or "orderedList";

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? GetAttr(JsonElement node, string attribute) =>
        node.TryGetProperty("attrs", out var attrs)
        && attrs.ValueKind == JsonValueKind.Object
        && attrs.TryGetProperty(attribute, out var value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : value.GetRawText()
            : null;

    /// <summary>Trims the text and collapses runs of three or more line breaks into a single blank line.</summary>
    private static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd());
        var result = new StringBuilder();
        var blankLines = 0;
        foreach (var line in lines)
        {
            blankLines = line.Length == 0 ? blankLines + 1 : 0;
            if (blankLines <= 1)
                result.Append(line).Append('\n');
        }
        return result.ToString().Trim();
    }
}
