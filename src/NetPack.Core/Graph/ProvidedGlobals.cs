namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.Linq;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Global variables that come from a module (<c>--provide</c>), e.g. <c>Buffer</c> in a
/// package that was made for Node. A module that uses one without declaring it gets the
/// import it would have otherwise, so nothing is added where it is not needed.
/// </summary>
internal sealed class ProvidedGlobals
{
    private readonly Provided[] _provided;

    /// <summary>Creates the globals from their names and where they come from: the name of a
    /// module, followed by a <c>#</c> and the export if it is not the module as a whole.</summary>
    public ProvidedGlobals(IReadOnlyDictionary<string, string>? provide)
    {
        _provided = [.. (provide ?? new Dictionary<string, string>()).Select(m => Parse(m.Key, m.Value))];
    }

    private sealed record Provided(string Name, string Source, string? Export);

    private static Provided Parse(string name, string value)
    {
        // Subpath imports start with a `#`.
        var index = value.LastIndexOf('#');
        var (source, export) = index > 0 ? (value[..index], value[(index + 1)..]) : (value, null);

        if (!Syntax.CharUtil.IsIdentifierName(name) || source.Length == 0 || (export is not null && !Syntax.CharUtil.IsIdentifierName(export)))
        {
            throw new InvalidOperationException($"Invalid --provide '{name}={value}'. Expected a variable and a module, e.g. Buffer=buffer#Buffer.");
        }

        return new Provided(name, source, export);
    }

    /// <summary>What the syntax tree of a file depends on besides its content.</summary>
    public string GetKey(string content)
        => _provided.Length == 0 ? "" : string.Concat(Find(content).Select(m => $"\0{m.Name}={m.Source}#{m.Export}"));

    public void Apply(SourceFile ast, string content)
    {
        if (_provided.Length == 0 || Find(content).ToList() is not { Count: > 0 } candidates)
        {
            return;
        }

        var used = new Finder(candidates.Select(m => m.Name)).GetUsed(ast);
        var isModule = ast.Body.Any(m => m is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration);
        // Behind `"use strict"`, which is only valid at the top.
        var index = ast.Body.TakeWhile(m => m is ExpressionStatement { Expression: StringLiteral }).Count();

        foreach (var provided in candidates.Where(m => used.Contains(m.Name)))
        {
            ast.Body.Insert(index++, isModule ? Import(provided) : Require(provided));
        }
    }

    private IEnumerable<Provided> Find(string content)
        => _provided.Where(m => content.Contains(m.Name, StringComparison.Ordinal));

    private static ImportDeclaration Import(Provided provided)
    {
        var local = new Identifier(provided.Name);
        ImportSpecifierBase specifier = provided.Export is null or "default"
            ? new ImportDefaultSpecifier(local)
            : new ImportSpecifier(new Identifier(provided.Export), local, false);
        return new ImportDeclaration([specifier], new StringLiteral(provided.Source, provided.Source), false);
    }

    private static VariableStatement Require(Provided provided)
    {
        Expression value = new CallExpression(new Identifier("require"), [new StringLiteral(provided.Source, provided.Source)], false);

        if (provided.Export is not null)
        {
            value = new MemberExpression(value, new Identifier(provided.Export), false, false);
        }

        return new VariableStatement(VariableKind.Var, [new VariableDeclarator(new Identifier(provided.Name), value)]);
    }

    /// <summary>Looks for the variables that nobody has declared.</summary>
    private sealed class Finder(IEnumerable<string> names) : VariableRewriter
    {
        private readonly HashSet<string> _names = new(names, StringComparer.Ordinal);
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);

        public IReadOnlySet<string> GetUsed(SourceFile ast)
        {
            var statements = ast.Body.Select(m => m switch
            {
                ExportNamedDeclaration { Declaration: Statement declaration } => declaration,
                ExportDefaultDeclaration { Declaration: Statement declaration } => declaration,
                _ => m,
            }).ToList();
            var declared = LexicalNames(statements) ?? [];
            declared.AddRange(ast.Body.OfType<ImportDeclaration>().SelectMany(m => m.Specifiers).Select(m => m.Local.Name));
            VarCollector.Collect(ast.Body, declared);
            Enter(declared);
            Visit((AstNode)ast);
            return _used;
        }

        protected override bool IsOfInterest(string name) => _names.Contains(name);

        protected override Expression? Replace(Identifier variable)
        {
            if (_names.Contains(variable.Name))
            {
                _used.Add(variable.Name);
            }

            return null;
        }
    }
}
