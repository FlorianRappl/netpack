namespace NetPack.Syntax.Optimizer;

using System;
using System.Collections.Generic;
using NetPack.Syntax.Ast;

/// <summary>
/// Removes dead top-level code from a single module, driven by the set of
/// exports the rest of the program actually uses (<see cref="UsedExports"/>).
///
/// It is deliberately conservative: side-effecting top-level statements are
/// always kept, and a declaration is only removed when it is provably pure (a
/// function, a class that does nothing when it is defined, or a <c>const/let/var</c> whose
/// initializer is side-effect-free) and neither a used export nor referenced —
/// directly or transitively — by any code that is kept.
///
/// When told (via <c>isImportPure</c>) that an import targets a side-effect-free
/// module, an unused import of that module is removed too; the removed imports
/// are returned so the caller can recompute module reachability and drop whole
/// unreferenced modules.
/// </summary>
public static class TreeShaker
{
    /// <summary>
    /// Shakes <paramref name="file"/> in place and returns the import and
    /// re-export statements that were removed (edges to side-effect-free modules
    /// whose every binding / re-exported name is unused). The caller recomputes
    /// module reachability over the surviving edges to drop whole dead modules.
    /// <paramref name="isTargetPure"/> reports whether the module an
    /// <c>import</c> or <c>export … from</c> statement targets is side-effect-free.
    /// <paramref name="jsxNames"/> are the names that JSX refers to without mentioning
    /// them, e.g. <c>React</c>.
    /// </summary>
    public static List<Node> Shake(SourceFile file, UsedExports used, Func<Node, bool>? isTargetPure = null, IReadOnlyList<string>? jsxNames = null)
    {
        var removed = new List<Node>();
        var statements = file.Body;
        var infos = new List<StatementInfo>(statements.Count);
        var topNames = new HashSet<string>(StringComparer.Ordinal);
        // Several statements can declare the same name, as in `var a = 1; var a = 2;`.
        var declarers = new Dictionary<string, List<StatementInfo>>(StringComparer.Ordinal);

        foreach (var statement in statements)
        {
            if (IsUnusedPureCall(statement))
            {
                continue;
            }

            var info = Classify(statement, isTargetPure);
            infos.Add(info);
            foreach (var name in info.Declares)
            {
                if (topNames.Add(name)) declarers[name] = [];
                declarers[name].Add(info);
            }
        }

        foreach (var info in infos)
        {
            info.Uses = ReferenceCollector.Collect(info.Statement, topNames, jsxNames);
        }

        var live = new HashSet<string>(StringComparer.Ordinal);
        var worklist = new Queue<string>();

        void MarkLive(string name)
        {
            if (topNames.Contains(name) && live.Add(name)) worklist.Enqueue(name);
        }

        foreach (var info in infos)
        {
            if (info.ForceKeep)
            {
                foreach (var use in info.Uses) MarkLive(use);
            }
            foreach (var pair in info.Exports)
            {
                if (used.Contains(pair.Key)) MarkLive(pair.Value);
            }

            // A used `export default <expr>` keeps whatever top-level bindings the
            // expression refers to — e.g. `export default AuditTable;` must keep the
            // separately-declared `AuditTable`. Without this the export survives but
            // its target is pruned, leaving a dangling reference.
            if (info.Kind == StatementKind.ExportDefault && used.Contains("default"))
            {
                foreach (var use in info.Uses) MarkLive(use);
            }
        }

        while (worklist.Count > 0)
        {
            var name = worklist.Dequeue();
            foreach (var declarer in declarers[name])
            {
                foreach (var use in declarer.Uses) MarkLive(use);
            }
        }

        var kept = new List<Statement>(statements.Count);
        foreach (var info in infos)
        {
            switch (info.Kind)
            {
                case StatementKind.Import:
                    KeepOrPruneImport(info, live, kept, removed);
                    break;
                case StatementKind.ExportSpecifiers:
                    if (PruneExportSpecifiers(info, used)) kept.Add(info.Statement);
                    break;
                case StatementKind.ReExport:
                    // A re-export of a side-effect-free module (ForceKeep is false):
                    // drop the names the program doesn't use, and if none survive,
                    // remove the statement and report the edge so the target module
                    // is pruned. A side-effectful target keeps the whole statement.
                    if (info.ForceKeep)
                    {
                        kept.Add(info.Statement);
                    }
                    else if (PruneExportSpecifiers(info, used))
                    {
                        kept.Add(info.Statement);
                    }
                    else
                    {
                        removed.Add(info.Statement);
                    }
                    break;
                case StatementKind.ExportDefault:
                    // `export default function f() {}` may be used by the module itself.
                    if (info.ForceKeep || used.Contains("default") || AnyLive(info.Declares, live)) kept.Add(info.Statement);
                    break;
                default:
                    if (info.ForceKeep || info.Declares.Count == 0 || AnyLive(info.Declares, live))
                    {
                        kept.Add(info.Statement);
                    }
                    break;
            }
        }

        file.Body = kept;
        return removed;
    }

    private static void KeepOrPruneImport(StatementInfo info, HashSet<string> live, List<Statement> kept, List<Node> removed)
    {
        var import = (ImportDeclaration)info.Statement;

        // Import of a side-effectful module: keep it so the module still runs.
        if (info.ForceKeep)
        {
            kept.Add(import);
            return;
        }

        // Side-effect-free bare import (`import './x'`) that does nothing → drop.
        if (import.Specifiers.Count == 0)
        {
            removed.Add(import);
            return;
        }

        var remaining = new List<ImportSpecifierBase>();
        foreach (var specifier in import.Specifiers)
        {
            if (live.Contains(specifier.Local.Name)) remaining.Add(specifier);
        }

        if (remaining.Count == 0)
        {
            removed.Add(import);
            return;
        }

        if (remaining.Count != import.Specifiers.Count)
        {
            import.Specifiers = remaining;
        }
        kept.Add(import);
    }

    private static bool AnyLive(List<string> names, HashSet<string> live)
    {
        foreach (var name in names)
        {
            if (live.Contains(name)) return true;
        }
        return false;
    }

    private static bool PruneExportSpecifiers(StatementInfo info, UsedExports used)
    {
        var export = (ExportNamedDeclaration)info.Statement;
        var remaining = new List<ExportSpecifier>();
        foreach (var specifier in export.Specifiers)
        {
            if (used.Contains(ExportedName(specifier))) remaining.Add(specifier);
        }
        export.Specifiers = remaining;
        return remaining.Count > 0;
    }

    // -- module-level purity (for the whole-program pass) -------------------

    /// <summary>True when running this module (its top-level statements, ignoring
    /// what its imports transitively do) would have no observable side effect.</summary>
    internal static bool HasTopLevelSideEffects(SourceFile file)
    {
        foreach (var statement in file.Body)
        {
            if (!IsPureStatement(statement)) return true;
        }
        return false;
    }

    // Nothing else, as a statement like `"use strict"` has a meaning.
    private static bool IsUnusedPureCall(Statement statement)
        => statement is ExpressionStatement { Expression: CallExpression { IsPure: true } or NewExpression { IsPure: true } } expression
            && IsPure(expression.Expression);

    private static bool IsPureStatement(Statement statement) => statement switch
    {
        ImportDeclaration or ExportAllDeclaration or TypeOnlyDeclaration
            or EmptyStatement or FunctionDeclaration => true,
        ClassDeclaration cls => IsPureClass(cls),
        VariableStatement variable => IsPureVariableStatement(variable),
        ExportNamedDeclaration { Declaration: { } declaration } => IsPureStatement(declaration),
        ExportNamedDeclaration => true,
        ExportDefaultDeclaration { Declaration: Expression expr } => IsPure(expr),
        ExportDefaultDeclaration { Declaration: ClassDeclaration cls } => IsPureClass(cls),
        ExportDefaultDeclaration => true,
        ExpressionStatement => IsUnusedPureCall(statement),
        _ => false,
    };

    // -- classification ----------------------------------------------------

    private enum StatementKind
    {
        Import,
        Declaration,
        ExportDeclaration,
        ExportSpecifiers,
        ReExport,
        ExportDefault,
        ForceKeep,
    }

    private sealed class StatementInfo
    {
        public required Statement Statement;
        public StatementKind Kind;
        public bool ForceKeep;
        public readonly List<string> Declares = new();
        public IReadOnlyCollection<string> Uses = [];

        // The names of the exports along with those of the variables, for the few with any.
        private List<KeyValuePair<string, string>>? _exports;

        public IReadOnlyList<KeyValuePair<string, string>> Exports => _exports ?? (IReadOnlyList<KeyValuePair<string, string>>)[];

        public void AddExport(string name, string local) => (_exports ??= []).Add(new(name, local));
    }

    private static StatementInfo Classify(Statement statement, Func<Node, bool>? isTargetPure)
    {
        var info = new StatementInfo { Statement = statement };

        switch (statement)
        {
            case ImportDeclaration import:
                info.Kind = StatementKind.Import;
                foreach (var specifier in import.Specifiers) info.Declares.Add(specifier.Local.Name);
                // Impure (side-effectful target) imports must always be kept.
                info.ForceKeep = !(isTargetPure?.Invoke(import) ?? false);
                break;

            case FunctionDeclaration func:
                info.Kind = StatementKind.Declaration;
                if (func.Id is not null) info.Declares.Add(func.Id.Name);
                break;

            case ClassDeclaration cls:
                info.Kind = StatementKind.Declaration;
                if (cls.Id is not null) info.Declares.Add(cls.Id.Name);
                if (!IsPureClass(cls)) info.ForceKeep = true;
                break;

            case VariableStatement variable:
                info.Kind = StatementKind.Declaration;
                foreach (var declarator in variable.Declarations) BindingNames.Collect(declarator.Id, info.Declares);
                if (!IsPureVariableStatement(variable)) info.ForceKeep = true;
                break;

            case ExportNamedDeclaration { Declaration: { } declaration }:
                info.Kind = StatementKind.ExportDeclaration;
                var innerInfo = Classify(declaration, isTargetPure);
                info.Declares.AddRange(innerInfo.Declares);
                info.ForceKeep = innerInfo.ForceKeep;
                foreach (var name in innerInfo.Declares) info.AddExport(name, name);
                break;

            // A re-export `export { x as y } from 'src'`: prunable per exported name
            // when the source is side-effect-free (so a barrel file that re-exports a
            // whole package doesn't drag every module in). A side-effectful source is
            // force-kept so it still runs.
            case ExportNamedDeclaration { Source: not null } reExport:
                info.Kind = StatementKind.ReExport;
                info.ForceKeep = !(isTargetPure?.Invoke(reExport) ?? false);
                break;

            case ExportNamedDeclaration named:
                info.Kind = StatementKind.ExportSpecifiers;
                foreach (var specifier in named.Specifiers)
                {
                    info.AddExport(ExportedName(specifier), LocalName(specifier));
                }
                break;

            case ExportDefaultDeclaration def:
                info.Kind = StatementKind.ExportDefault;
                if (def.Declaration is FunctionDeclaration { Id: { } fid })
                {
                    info.Declares.Add(fid.Name);
                    info.AddExport("default", fid.Name);
                }
                else if (def.Declaration is ClassDeclaration { Id: { } cid })
                {
                    info.Declares.Add(cid.Name);
                    info.AddExport("default", cid.Name);
                }

                if (def.Declaration is ClassDeclaration cd)
                {
                    info.ForceKeep = !IsPureClass(cd);
                }
                else if (def.Declaration is Expression expr && !IsPure(expr))
                {
                    info.ForceKeep = true;
                }
                break;

            case ExportAllDeclaration:
            case TypeOnlyDeclaration:
                info.Kind = StatementKind.ForceKeep;
                info.ForceKeep = true;
                break;

            case EmptyStatement:
                info.Kind = StatementKind.Declaration;
                break;

            default:
                info.Kind = StatementKind.ForceKeep;
                info.ForceKeep = true;
                break;
        }

        return info;
    }

    private static string ExportedName(ExportSpecifier specifier) => specifier.Exported switch
    {
        Identifier id => id.Name,
        StringLiteral s => s.Value,
        _ => string.Empty,
    };

    private static string LocalName(ExportSpecifier specifier) => specifier.Local switch
    {
        Identifier id => id.Name,
        StringLiteral s => s.Value,
        _ => string.Empty,
    };

    private static bool IsPureVariableStatement(VariableStatement variable)
    {
        foreach (var declarator in variable.Declarations)
        {
            // Taking a value apart runs getters or iterators, and fails for `undefined`.
            if (declarator.Init is not null && (declarator.Id is not Identifier || !IsPure(declarator.Init))) return false;
        }
        return true;
    }

    private static bool IsPureClass(ClassDeclaration cls)
        => cls.Decorators.Count == 0 && IsPureClass(cls.SuperClass, cls.Body);

    /// <summary>Tells whether nothing happens when a class is defined. Static fields and
    /// blocks run at that time, and so does what computes the names of members.</summary>
    private static bool IsPureClass(Expression? superClass, ClassBody body)
    {
        if (superClass is not null && !IsPure(superClass)) return false;

        foreach (var member in body.Members)
        {
            var isPure = member switch
            {
                MethodDefinition method => method.Decorators.Count == 0 && (!method.Computed || IsPureKey(method.Key)),
                PropertyDefinition field => field.Decorators.Count == 0
                    && (!field.Computed || IsPureKey(field.Key))
                    && (!field.Static || field.Value is null || IsPure(field.Value)),
                StaticBlock block => block.Body.Count == 0,
                _ => true,
            };

            if (!isPure) return false;
        }

        return true;
    }

    private static bool IsPureKey(Node key) => key is not Expression expression || IsPure(expression);

    /// <summary>
    /// A conservative purity check: only expressions that clearly cannot run
    /// user code or trigger getters are treated as pure.
    /// </summary>
    internal static bool IsPure(Expression expression)
        => StackGuard.IsLow ? IsPureOnNewStack(expression) : IsPureExpression(expression);

    private static bool IsPureOnNewStack(Expression expression) => StackGuard.Continue(() => IsPureExpression(expression));

    private static bool IsPureExpression(Expression expression) => expression switch
    {
        Identifier or NumericLiteral or BigIntLiteral or StringLiteral or BooleanLiteral
            or NullLiteral or RegExpLiteral or ThisExpression or SuperExpression
            or FunctionExpression or ArrowFunctionExpression => true,
        ClassExpression cls => IsPureClass(cls.SuperClass, cls.Body),
        ParenthesizedExpression paren => IsPure(paren.Expression),
        UnaryExpression { Operator: TokenKind.DeleteKeyword } => false,
        UnaryExpression unary => IsPure(unary.Argument),
        BinaryExpression binary => IsPure(binary.Left) && IsPure(binary.Right),
        LogicalExpression logical => IsPure(logical.Left) && IsPure(logical.Right),
        ConditionalExpression cond => IsPure(cond.Test) && IsPure(cond.Consequent) && IsPure(cond.Alternate),
        SequenceExpression seq => AllPure(seq.Expressions),
        ArrayExpression array => AllPureNullable(array.Elements),
        ObjectExpression obj => IsPureObject(obj),
        TemplateLiteral template => AllPure(template.Expressions),
        CallExpression { IsPure: true } call => AllPure(call.Arguments),
        NewExpression { IsPure: true } creation => AllPure(creation.Arguments),
        // Becomes a call that creates an element, without rendering anything.
        JsxElement element => AllPureJsx(element.OpeningElement.Attributes) && AllPureJsx(element.Children),
        JsxFragment fragment => AllPureJsx(fragment.Children),
        _ => false,
    };

    private static bool AllPureJsx(IList<Node> nodes)
    {
        foreach (var node in nodes)
        {
            var isPure = node switch
            {
                JsxText => true,
                JsxAttribute { Value: null or JsxText } => true,
                JsxAttribute { Value: JsxExpressionContainer value } => IsPureContainer(value),
                JsxAttribute { Value: Expression value } => IsPure(value),
                JsxExpressionContainer value => IsPureContainer(value),
                Expression value => IsPure(value),
                _ => false, // `{...props}` may run a getter
            };

            if (!isPure)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPureContainer(JsxExpressionContainer container) => container.Expression is null || IsPure(container.Expression);

    private static bool AllPure(IList<Expression> expressions)
    {
        foreach (var expression in expressions)
        {
            if (!IsPure(expression)) return false;
        }
        return true;
    }

    private static bool AllPureNullable(IList<Expression?> expressions)
    {
        foreach (var expression in expressions)
        {
            if (expression is not null && !IsPure(expression)) return false;
        }
        return true;
    }

    private static bool IsPureObject(ObjectExpression obj)
    {
        foreach (var member in obj.Properties)
        {
            switch (member)
            {
                case SpreadElement:
                    return false;
                case Property property:
                    if (property.Computed && property.Key is Expression key && !IsPure(key)) return false;
                    if (property.Value is Expression value && !IsPure(value)) return false;
                    break;
            }
        }
        return true;
    }
}
