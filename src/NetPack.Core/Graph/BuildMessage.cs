namespace NetPack.Graph;

using NetPack.Syntax;

/// <summary>
/// Something that went wrong (or looks suspicious) while a project was processed.
/// Messages are collected independent of what is printed, as they decide whether a build
/// has succeeded.
/// </summary>
public sealed record BuildMessage(DiagnosticSeverity Severity, string Text, string? FileName = null, int Line = 0, int Column = 0)
{
    /// <summary>The message along with the position, if there is one.</summary>
    public override string ToString()
    {
        var position = Line > 0 ? $":{Line}:{Column}" : "";
        return FileName is null ? Text : $"{FileName}{position}: {Text}";
    }
}
