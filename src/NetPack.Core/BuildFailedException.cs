namespace NetPack;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Graph;
using NetPack.Syntax;

/// <summary>
/// Thrown instead of writing the output of a project that has errors. The details have
/// been collected in <see cref="Messages"/>.
/// </summary>
public sealed class BuildFailedException(IReadOnlyList<BuildMessage> messages) : Exception(Describe(messages))
{
    /// <summary>All errors and warnings of the build.</summary>
    public IReadOnlyList<BuildMessage> Messages => messages;

    private static string Describe(IReadOnlyList<BuildMessage> messages)
    {
        var count = messages.Count(m => m.Severity == DiagnosticSeverity.Error);
        return $"Build failed with {count} error{(count == 1 ? "" : "s")}.";
    }
}
