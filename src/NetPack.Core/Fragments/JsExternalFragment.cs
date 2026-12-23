namespace NetPack.Fragments;

using NetPack.Syntax;
using NetPack.Syntax.Ast;
using GraphNode = NetPack.Graph.Node;

/// <summary>
/// Stands for a dependency that is not part of the build, but provided by the
/// environment. The rest of the build can thereby refer to it like to any other module.
/// It has no code of its own; that depends on the format of the bundle it is used in.
/// </summary>
public class JsExternalFragment : JsFragment
{
    private JsExternalFragment(GraphNode root, SourceFile ast)
        : base(root, ast, new Dictionary<Node, GraphNode>(), [])
    {
    }

    public static JsFragment CreateFrom(GraphNode node)
        => new JsExternalFragment(node, new SourceFile(node.FileName, new List<Statement>(), Array.Empty<Diagnostic>()));
}
