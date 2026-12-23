namespace NetPack.Syntax.Ast;

/// <summary>
/// Recognizes the object with the factories of all modules in a bundle
/// (<c>{ 0: (module, exports, require) =&gt; { … }, … }</c>). The factories do not see each
/// other's variables, which allows to process them independently.
/// </summary>
internal static class ModuleRegistry
{
    /// <summary>True if every member is a module factory. Only those carry the source
    /// they originate from (see <see cref="BlockStatement.Source"/>).</summary>
    public static bool Is(ObjectExpression node)
    {
        // Nearly always decided by the first member.
        foreach (var member in node.Properties)
        {
            if (GetFactorySource(member) is null)
            {
                return false;
            }
        }

        return node.Properties.Count > 1;
    }

    /// <summary>The size of the module a member of the registry stands for.</summary>
    public static int GetWeight(Node member) => GetFactorySource(member)?.Source.Length ?? 0;

    private static SourceFile? GetFactorySource(Node member) => member is Property
    {
        Computed: false,
        Key: NumericLiteral,
        Value: ArrowFunctionExpression { Body: BlockStatement { Source: { } source } },
    } ? source : null;
}
