namespace NetPack.Graph;

using System;

/// <summary>What is left out of the output, although the code has it (<c>--drop</c>).</summary>
[Flags]
public enum DropKinds
{
    /// <summary>Nothing (default).</summary>
    None = 0,

    /// <summary>All calls of the methods of <c>console</c>, including their arguments.</summary>
    Console = 1,

    /// <summary>All <c>debugger</c> statements.</summary>
    Debugger = 2,
}
