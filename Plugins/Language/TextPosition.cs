namespace Management.Api.Plugins.Language;

// A position in plugin text. Offset counts characters from the start of the text that was parsed;
// line and column are 1-based and already translated to the position in the plugin file when the
// caller passed the text's origin.
public readonly record struct TextPosition(int Offset, int Line, int Column)
{
    public static readonly TextPosition Start = new(0, 1, 1);

    public override string ToString() => $"line {Line}, column {Column}";
}

// A mistake in plugin text found while reading or checking it: syntax errors, unknown names, type errors
public sealed class LanguageException(string message, TextPosition position) : Exception(message)
{
    public TextPosition Position { get; } = position;
}

// A problem found while evaluating at runtime (e.g. a regex timeout)
public sealed class EvaluationException(string message, TextPosition position) : Exception(message)
{
    public TextPosition Position { get; } = position;
}

public sealed record Diagnostic(string Message, TextPosition Position);
