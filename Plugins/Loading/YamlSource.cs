using Management.Api.Plugins.Language;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Management.Api.Plugins.Loading;

// One YAML file being read: keeps the text for positions and collects errors
internal sealed class YamlSource(string file, string text)
{
    private readonly string[] _lines = text.Split('\n');

    public string File { get; } = file;
    public List<PluginError> Errors { get; } = [];

    public YamlMappingNode? LoadRoot()
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0)
            {
                Error(TextPosition.Start, "the file is empty");
                return null;
            }
            if (stream.Documents[0].RootNode is not YamlMappingNode root)
            {
                Error(stream.Documents[0].RootNode, "the file must contain YAML keys (name: value)");
                return null;
            }
            return root;
        }
        catch (YamlException e)
        {
            var position = new TextPosition((int)e.Start.Index, (int)e.Start.Line, (int)e.Start.Column);
            Error(position, YamlMessage(e, position));
            return null;
        }
        catch (ArgumentException e) when (e.Message.Contains("same key", StringComparison.Ordinal))
        {
            Error(TextPosition.Start, $"a key appears twice: {e.Message}");
            return null;
        }
    }

    // YamlDotNet's messages are terse; add a hint for the usual cause (a value starting with a YAML symbol)
    private string YamlMessage(YamlException e, TextPosition position)
    {
        var message = e.Message.Replace($"({e.Start}) - ({e.End}): ", "", StringComparison.Ordinal);
        var line = position.Line - 1 < _lines.Length ? _lines[position.Line - 1] : "";
        var hint = line.TrimEnd('\r').Split(": ", 2) is [_, var value] && value.TrimStart() is { Length: > 0 } v
                   && "!*&[{|>%@`".Contains(v[0])
            ? " (a value starting with !, *, &, [, {, | or > means something special in YAML; put the value in double quotes, or use | for multi-line definitions)"
            : message.Contains("invalid mapping", StringComparison.OrdinalIgnoreCase)
              || message.Contains("Mapping values are not allowed", StringComparison.OrdinalIgnoreCase)
                ? " (a value containing ': ', a colon followed by a space, has to be written with | or in quotes; " +
                  "data fields are written as name = value, without a colon)"
                : "";
        return $"YAML: {message}{hint}";
    }

    public TextPosition Position(YamlNode node) => new((int)node.Start.Index, (int)node.Start.Line, (int)node.Start.Column);

    public void Error(YamlNode node, string message) => Error(Position(node), message);

    public void Error(TextPosition position, string message) =>
        Errors.Add(new PluginError(File, position.Line, position.Column, message));

    public void Error(LanguageException e) => Error(e.Position, e.Message);

    public void Report(IEnumerable<Diagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
            Error(diagnostic.Position, diagnostic.Message);
    }

    // Where a scalar's text starts in the file, and the column its continuation lines start at.
    // For `|` and `>` blocks the text starts on the line after the indicator, at the block's indentation.
    public (TextPosition Origin, int ContinuationColumn) Origin(YamlScalarNode node)
    {
        var start = Position(node);
        switch (node.Style)
        {
            case ScalarStyle.Literal or ScalarStyle.Folded:
                for (var index = start.Line; index < _lines.Length; index++)
                {
                    var line = _lines[index].TrimEnd('\r');
                    if (line.Trim().Length == 0)
                        continue;
                    var indent = line.Length - line.TrimStart(' ').Length;
                    return (new TextPosition(start.Offset, index + 1, indent + 1), indent + 1);
                }
                return (start, start.Column);
            case ScalarStyle.DoubleQuoted or ScalarStyle.SingleQuoted:
                return (start with { Offset = start.Offset + 1, Column = start.Column + 1 }, start.Column + 1);
            default:
                return (start, start.Column);
        }
    }

    // The value as text; reports lists, mappings and YAML tags (a value starting with !)
    public YamlScalarNode? Scalar(YamlNode node, string what)
    {
        if (node is not YamlScalarNode scalar)
        {
            Error(node, $"{what} must be a single value, not a {(node is YamlSequenceNode ? "list" : "set of keys")}");
            return null;
        }
        if (!scalar.Tag.IsEmpty && scalar.Tag.Value != "!")
        {
            Error(node, $"{what} starts with '{scalar.Tag.Value}', which YAML reads as a tag; put the whole value in double quotes " +
                        "(e.g. if: \"!within(1m, x)\")");
            return null;
        }
        return scalar;
    }

    public YamlMappingNode? Mapping(YamlNode node, string what)
    {
        if (node is YamlMappingNode mapping)
            return mapping;
        if (node is YamlScalarNode { Value: null or "" } && node.Tag.IsEmpty)
            return new YamlMappingNode();
        Error(node, $"{what} must be a set of keys (name: value)");
        return null;
    }

    public static string Key(YamlNode key) => key is YamlScalarNode scalar ? scalar.Value ?? "" : "";

    // The node's original text, for change detection
    public string Text(YamlNode node)
    {
        var start = (int)Math.Min(node.Start.Index, text.Length);
        var end = (int)Math.Min(node.End.Index, text.Length);
        return end > start ? text[start..end] : "";
    }
}
