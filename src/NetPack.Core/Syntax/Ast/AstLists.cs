namespace NetPack.Syntax.Ast;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

internal static class AstLists
{
    /// <summary>
    /// Provides the items of a list for a loop that only reads them. Going through the
    /// interface allocates an enumerator, i.e. several for each statement and pass. The list
    /// must not be changed in the meantime.
    /// </summary>
    public static ReadOnlySpan<T> Each<T>(this IList<T> list) => list switch
    {
        List<T> items => CollectionsMarshal.AsSpan(items),
        T[] items => items,
        _ => list.ToArray(),
    };
}
