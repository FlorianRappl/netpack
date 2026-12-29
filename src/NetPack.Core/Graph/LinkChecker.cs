namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetPack.Fragments;
using NetPack.Graph.Bundles;
using NetPack.Graph.Visitors;
using NetPack.Syntax;
using NetPack.Syntax.Ast;
using AstNode = NetPack.Syntax.Ast.Node;

/// <summary>
/// Finds what cannot work although every module was found: names that are imported but
/// not exported (which would be <c>undefined</c>), and calls of <c>require</c> that remain in
/// code for the browser.
///
/// It only reports what is certain. The exports of a CommonJS module are not known, and
/// neither are those of a module with syntax errors. In TypeScript a name may also
/// stand for a type, which is not there anymore.
/// </summary>
internal sealed class LinkChecker
{
    private readonly BundlerContext _context;
    private readonly Dictionary<Node, Exports?> _exports = [];
    private readonly List<BuildMessage> _messages = [];

    private LinkChecker(BundlerContext context) => _context = context;

    private sealed class Exports
    {
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        public List<Node> Stars { get; } = [];

        /// <summary>False if there may be others.</summary>
        public bool IsComplete { get; set; } = true;
    }

    private enum Language
    {
        JavaScript,
        TypeScript,
        /// <summary>One that is translated, e.g. Vue. The positions are not those of the file.</summary>
        Other,
    }

    /// <summary>Checks all modules, in the order of their names to be reproducible.</summary>
    public static IReadOnlyList<BuildMessage> Check(BundlerContext context)
    {
        var checker = new LinkChecker(context);

        foreach (var fragment in context.JsFragments.Values)
        {
            if (fragment is not JsExternalFragment)
            {
                checker.CheckModule(fragment);
            }
        }

        checker._messages.Sort(static (a, b) => (string.CompareOrdinal(a.FileName, b.FileName), a.Line.CompareTo(b.Line), a.Column.CompareTo(b.Column)) switch
        {
            (0, 0, var column) => column,
            (0, var line, _) => line,
            (var file, _, _) => file,
        });
        return checker._messages;
    }

    private void CheckModule(JsFragment fragment)
    {
        foreach (var statement in fragment.Ast.Body)
        {
            switch (statement)
            {
                case ImportDeclaration { TypeOnly: false, Specifiers.Count: > 0 } import when fragment.Replacements.TryGetValue(import, out var source):
                    foreach (var specifier in import.Specifiers)
                    {
                        if (specifier is ImportDefaultSpecifier)
                        {
                            CheckName(fragment, source, import.Source, "default", specifier, specifier.Local.Name);
                        }
                        else if (specifier is ImportSpecifier { TypeOnly: false } named)
                        {
                            CheckName(fragment, source, import.Source, ModuleLinks.NameOf(named.Imported), specifier, specifier.Local.Name);
                        }
                    }
                    break;
                case ExportNamedDeclaration { TypeOnly: false, Source: { } text } export when fragment.Replacements.TryGetValue(export, out var source):
                    foreach (var specifier in export.Specifiers)
                    {
                        if (!specifier.TypeOnly)
                        {
                            CheckName(fragment, source, text, ModuleLinks.NameOf(specifier.Local), specifier, null);
                        }
                    }
                    break;
            }
        }

        if (!_context.Platform.SupportsNativeRequire)
        {
            foreach (var call in fragment.ComputedRequires)
            {
                Add(fragment, call, DiagnosticSeverity.Warning, "The argument of this \"require\" is only known at runtime, but there is no \"require\" in a browser. Use a constant, or \"import()\" with a part of the path.");
            }
        }
    }

    /// <param name="local">The variable for the import, or null if it is passed on directly.</param>
    private void CheckName(JsFragment fragment, Node source, StringLiteral specifier, string name, AstNode position, string? local)
    {
        var hasScripts = false;

        if (Provides(source, name, ref hasScripts, null))
        {
            return;
        }

        var language = GetLanguage(fragment.Root.FileName);

        // A type of a package that is written in JavaScript, whose types are elsewhere. Only
        // those imports remain that are used, but passing it on also counts as a use.
        if (language == Language.TypeScript && hasScripts && (local is null || IsPassedOn(fragment.Ast, local)))
        {
            return;
        }

        // Nobody can do something about the mistakes of others, which may not even matter.
        var isCertain = language != Language.Other
            && !fragment.Root.FileName.Contains("node_modules", StringComparison.Ordinal)
            && !(language == Language.TypeScript && _context.KeepUnusedImports);

        Add(fragment, position, isCertain ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
            name == "default" ? $"\"{specifier.Value}\" has no default export." : $"\"{specifier.Value}\" has no export named \"{name}\".");
    }

    private static bool IsPassedOn(SourceFile ast, string local)
        => ast.Body.Any(m => m is ExportNamedDeclaration { Source: null } list && list.Specifiers.Any(n => ModuleLinks.NameOf(n.Local) == local));

    /// <summary>Tells whether a module has an export, as far as this is known.</summary>
    /// <param name="hasScripts">Set if JavaScript had to be looked at, which does not tell
    /// anything about types.</param>
    private bool Provides(Node node, string name, ref bool hasScripts, HashSet<Node>? seen)
    {
        if (StackGuard.IsLow)
        {
            (var result, hasScripts) = StackGuard.Continue(static m => (m.self.Provides(m.node, m.name, ref m.hasScripts, m.seen), m.hasScripts), (self: this, node, name, hasScripts, seen));
            return result;
        }

        if (GetExports(node) is not { } exports || exports.Names.Contains(name))
        {
            return true;
        }

        hasScripts |= GetLanguage(node.FileName) != Language.TypeScript;

        // `export *` passes on everything but the default export.
        if (name != "default")
        {
            foreach (var star in exports.Stars)
            {
                if ((seen ??= [node]).Add(star) && Provides(star, name, ref hasScripts, seen))
                {
                    return true;
                }
            }
        }

        return !exports.IsComplete;
    }

    private Exports? GetExports(Node node)
    {
        if (!_exports.TryGetValue(node, out var exports))
        {
            exports = _context.JsFragments.TryGetValue(node, out var fragment) ? Collect(fragment) : null;
            _exports.Add(node, exports);
        }

        return exports;
    }

    private static Exports? Collect(JsFragment fragment)
    {
        if (fragment is JsExternalFragment || fragment.IsJson || fragment.UsesExportsObject || fragment.Ast.Diagnostics.Count > 0 || !fragment.Ast.Body.Any(JsVisitor.IsModuleSyntax))
        {
            return null;
        }

        var exports = new Exports();
        var names = new List<string>();

        foreach (var statement in fragment.Ast.Body)
        {
            switch (statement)
            {
                case ExportNamedDeclaration { Declaration: { } declaration }:
                    ModuleLinks.DeclaredNames(declaration, names);
                    exports.Names.UnionWith(names);
                    break;
                case ExportNamedDeclaration list:
                    // Those that are types count as well.
                    exports.Names.UnionWith(list.Specifiers.Select(m => ModuleLinks.NameOf(m.Exported)));
                    break;
                case ExportDefaultDeclaration:
                    exports.Names.Add("default");
                    break;
                case ExportAllDeclaration { Exported: { } name }:
                    exports.Names.Add(name.Name);
                    break;
                case ExportAllDeclaration all when fragment.Replacements.TryGetValue(all, out var source):
                    exports.Stars.Add(source);
                    break;
                case ExportAllDeclaration:
                    exports.IsComplete = false;
                    break;
                // Nothing tells whether it was exported, or what it was if there is no name.
                case TypeOnlyDeclaration { Name: { } type }:
                    exports.Names.Add(type);
                    break;
                case TypeOnlyDeclaration:
                    exports.IsComplete = false;
                    break;
            }
        }

        return exports;
    }

    private void Add(JsFragment fragment, AstNode node, DiagnosticSeverity severity, string text)
    {
        var file = fragment.Root.FileName;
        var (line, column) = GetLanguage(file) == Language.Other || fragment.Ast.Source is not { } source ? (0, 0) : GetPosition(source, node.Start);
        _messages.Add(new BuildMessage(severity, text, file, line, column));
    }

    private static (int Line, int Column) GetPosition(string source, int position)
    {
        var before = source.AsSpan(0, Math.Min(position, source.Length));
        return (before.Count('\n') + 1, before.Length - before.LastIndexOf('\n'));
    }

    private static Language GetLanguage(string file) => Path.GetExtension(file) switch
    {
        ".js" or ".mjs" or ".cjs" or ".jsx" => Language.JavaScript,
        ".ts" or ".mts" or ".cts" or ".tsx" => Language.TypeScript,
        _ => Language.Other,
    };
}
