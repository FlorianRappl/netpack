namespace NetPack.Graph.Visitors;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Replaces <c>import.meta.glob("./pages/*.js")</c> by an object with the matching files,
/// where the result is the same as the one of Vite. By default the values are functions that
/// load a file on demand, with <c>eager: true</c> they are what the files export.
///
/// What comes out of this are ordinary imports. So it has to run before the dependencies of a
/// module are collected, and again for each build, as the files may be others by then.
/// </summary>
internal sealed class ImportGlob : AstRewriter
{
    /// <summary>Finds the files for the given patterns. For each of them there is the key in
    /// the object, and the specifier to import it. Null if one of the patterns is not
    /// valid.</summary>
    /// <param name="patterns">What to look for.</param>
    /// <param name="isExhaustive">Whether to include hidden files, and <c>node_modules</c>.</param>
    public delegate IReadOnlyList<(string Key, string Specifier)>? Search(IReadOnlyList<string> patterns, bool isExhaustive);

    // The parameters that have a meaning for an import, see `Traverse.ParseVariantQuery` and
    // `Traverse.GetQueryLoader`, as well as `Traverse.GetWasmLoader`.
    private static readonly HashSet<string> Parameters = new(StringComparer.Ordinal) { "raw", "url", "inline", "width", "height", "format", "init" };

    private readonly SourceFile _ast;
    private readonly Search _search;
    private readonly Action<AstNode, string> _report;
    private readonly List<Statement> _imports = [];
    private string? _prefix;

    private ImportGlob(SourceFile ast, Search search, Action<AstNode, string> report)
    {
        _ast = ast;
        _search = search;
        _report = report;
    }

    /// <summary>Replaces all calls in the module.</summary>
    /// <param name="ast">The module, which is changed.</param>
    /// <param name="search">Finds the files.</param>
    /// <param name="report">Reports a mistake at the given node.</param>
    public static void Expand(SourceFile ast, Search search, Action<AstNode, string> report)
    {
        // Not just "glob", which is a part of "global" and thus in most libraries.
        if (!ast.Source.Contains("import.meta", StringComparison.Ordinal) || !ast.Source.Contains("glob", StringComparison.Ordinal))
        {
            return;
        }

        var visitor = new ImportGlob(ast, search, report);
        visitor.Visit(ast);

        for (var i = 0; i < visitor._imports.Count; i++)
        {
            // Behind `"use strict"`, which is only valid at the top.
            ast.Body.Insert(ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count() + i, visitor._imports[i]);
        }
    }

    private sealed record Options(bool IsEager = false, string? Import = null, string Query = "", bool IsExhaustive = false);

    protected override AstNode VisitCallExpression(CallExpression node)
    {
        if (node.Callee is not MemberExpression { Computed: false, Property: Identifier { Name: "glob" }, Object: MetaProperty { Meta: "import", Property: "meta" } })
        {
            return base.VisitCallExpression(node);
        }

        var properties = new List<AstNode>();

        if (GetPatterns(node) is { } patterns && GetOptions(node.Arguments.ElementAtOrDefault(1)) is { } options)
        {
            if (_search(patterns, options.IsExhaustive) is { } files)
            {
                properties.AddRange(files.Select(m => new Property(Text(m.Key), GetValue(m.Specifier + options.Query, options), PropertyKind.Init, false, false, false)));
            }
            else
            {
                _report(node, $"Invalid pattern in 'import.meta.glob': {string.Join(", ", patterns.Select(m => $"'{m}'"))}. A pattern starts with './', '../', '/', or '**/', and consists of names with '*', '**', '?', '[abc]', and '{{a,b}}'.");
            }
        }

        return new ObjectExpression(properties) { Start = node.Start, End = node.End };
    }

    // -- arguments -------------------------------------------------------------

    private List<string>? GetPatterns(CallExpression node)
    {
        IEnumerable<AstNode?> values = Unwrap(node.Arguments.FirstOrDefault()) switch
        {
            ArrayExpression list => list.Elements,
            var single => [single],
        };
        var patterns = new List<string>();

        foreach (var value in values)
        {
            if (GetText(value) is not { } pattern)
            {
                _report(value ?? node, "The patterns of 'import.meta.glob' have to be literals, as the files are found while the project is built.");
                return null;
            }

            patterns.Add(pattern);
        }

        return patterns;
    }

    private Options? GetOptions(AstNode? node)
    {
        var options = new Options();

        if (node is null)
        {
            return options;
        }

        if (Unwrap(node) is not ObjectExpression values)
        {
            return Fail(node, "The options of 'import.meta.glob' have to be an object literal.");
        }

        foreach (var member in values.Properties)
        {
            if (member is not Property { Computed: false, Shorthand: false, Value: { } value } property || GetName(property.Key) is not { } name)
            {
                return Fail(member, "The options of 'import.meta.glob' have to be literals.");
            }

            switch (name)
            {
                case "eager" when Unwrap(value) is BooleanLiteral flag:
                    options = options with { IsEager = flag.Value };
                    break;
                case "exhaustive" when Unwrap(value) is BooleanLiteral flag:
                    options = options with { IsExhaustive = flag.Value };
                    break;
                case "import" when GetText(value) is { Length: > 0 } import:
                    options = options with { Import = import == "*" ? null : import };
                    break;
                case "query" when GetQuery(value) is { } query:
                    if (query.Select(m => m.Split('=', 2)[0]).FirstOrDefault(m => !Parameters.Contains(m)) is { } unknown)
                    {
                        return Fail(value, $"The query '{unknown}' in 'import.meta.glob' is not known. Available: {string.Join(", ", Parameters)}.");
                    }

                    options = options with { Query = query.Count > 0 ? $"?{string.Join('&', query)}" : "" };
                    break;
                case "eager" or "exhaustive" or "import" or "query":
                    return Fail(value, $"The option '{name}' of 'import.meta.glob' has to be a literal.");
                default:
                    return Fail(member, $"The option '{name}' of 'import.meta.glob' is not known. Available: eager, import, query, exhaustive.");
            }
        }

        return options;

        Options? Fail(AstNode at, string message)
        {
            _report(at, message);
            return null;
        }
    }

    // `"?raw"`, or `{ width: 200 }`
    private static List<string>? GetQuery(AstNode value)
    {
        if (GetText(value) is { } text)
        {
            return [.. text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)];
        }

        if (Unwrap(value) is not ObjectExpression values)
        {
            return null;
        }

        var result = new List<string>();

        foreach (var member in values.Properties)
        {
            var parameter = member is Property { Computed: false } property && GetName(property.Key) is { } name
                ? Unwrap(property.Value) switch
                {
                    NumericLiteral number => $"{name}={number.Raw}",
                    BooleanLiteral flag => flag.Value ? name : "",
                    { } other when GetText(other) is { } content => content.Length > 0 ? $"{name}={content}" : name,
                    _ => null,
                }
                : null;

            if (parameter is null)
            {
                return null;
            }

            if (parameter.Length > 0)
            {
                result.Add(parameter);
            }
        }

        return result;
    }

    private static string? GetName(AstNode key) => key switch
    {
        Identifier id => id.Name,
        StringLiteral text => text.Value,
        _ => null,
    };

    private static string? GetText(AstNode? value) => Unwrap(value) switch
    {
        StringLiteral text => text.Value,
        TemplateLiteral { Expressions.Count: 0, Quasis: [var text] } => text.Cooked,
        _ => null,
    };

    private static AstNode? Unwrap(AstNode? node)
    {
        while (node is ParenthesizedExpression group)
        {
            node = group.Expression;
        }

        return node;
    }

    // -- result ----------------------------------------------------------------

    private Expression GetValue(string specifier, Options options)
    {
        if (options.IsEager)
        {
            var local = CreateName();
            ImportSpecifierBase what = options.Import switch
            {
                null => new ImportNamespaceSpecifier(new Identifier(local)),
                "default" => new ImportDefaultSpecifier(new Identifier(local)),
                var name when CharUtil.IsIdentifierName(name) => new ImportSpecifier(new Identifier(name), new Identifier(local), false),
                var name => new ImportSpecifier(Text(name), new Identifier(local), false),
            };
            _imports.Add(new ImportDeclaration([what], Text(specifier), false));
            return new Identifier(local);
        }

        Expression load = new ImportExpression(Text(specifier));

        if (options.Import is { } import)
        {
            var isPlain = CharUtil.IsIdentifierName(import);
            var member = new MemberExpression(new Identifier("m"), isPlain ? new Identifier(import) : Text(import), !isPlain, false);
            load = new CallExpression(
                new MemberExpression(load, new Identifier("then"), false, false),
                [new ArrowFunctionExpression([new Parameter(new Identifier("m"), null, false)], member, false)],
                false);
        }

        return new ArrowFunctionExpression([], load, false);
    }

    private string CreateName()
    {
        if (_prefix is null)
        {
            _prefix = "__glob";

            while (_ast.Source.Contains(_prefix, StringComparison.Ordinal))
            {
                _prefix += "_";
            }
        }

        return _prefix + _imports.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static StringLiteral Text(string value) => new(value, value);
}
