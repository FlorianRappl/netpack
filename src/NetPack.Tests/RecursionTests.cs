namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NetPack.Graph;
using Xunit;

/// <summary>
/// A recursion that follows the input needs a <see cref="NetPack.Syntax.StackGuard"/>, as running
/// out of stack ends the process. Whether that happens depends on the system, and on somebody
/// having the idea to nest just this. So this looks at the code instead of running it: each cycle
/// of calls has to contain a function that checks the stack.
/// </summary>
public class RecursionTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>What ends on its own. One function of each cycle is enough.</summary>
    private static readonly Dictionary<string, string> Limited = new()
    {
        // The parser of AngleSharp stops at 64 levels, and the one for JSON as well.
        ["AstroStyles.Apply"] = "nested rules",
        ["CssModules.RewriteRules"] = "nested rules",
        ["CssModules.ScopeRules"] = "nested rules",
        ["CssVisitor.MarkSizedImages"] = "nested rules",
        ["Dependency.ResolveTarget"] = "nested conditions of a package.json",

        ["Presets.Resolve.Load"] = "one file for each level",
        ["TsConfigOptions.Read"] = "one file for each level",
        ["TsConfigPaths.Reader.Read"] = "one file for each level",
        ["Presets.ResolveFile"] = "the index of a folder",
        ["Traverse.FindNodeModulesOwner"] = "the folders of a path",
        ["Traverse.FindPackageRoot"] = "the folders of a path",
        ["TreeShakePass.CreatePackageLookup.Find"] = "the folders of a path",

        ["TreeShaker.Classify"] = "a declaration within an export",
        ["TreeShaker.IsPureStatement"] = "a declaration within an export",
        ["VueTypeReader.ReadUnion"] = "`&` within `|`",
        ["StackPush.WithResize"] = "a generated Regex, which makes room for a value and tries it again",
        ["JsPrinter.PrintObject"] = "values are printed as an expression, which has the check",
        ["JsPrinter.PrintText"] = "an overload",
        ["CommonJsModuleFormat.ImportMeta"] = "one property of the object",

        // A module starts a new task for each import, and .NET itself looks after the stack
        // for what follows an await.
        ["Traverse.InnerProcess"] = "one task for each level",
        ["FileWatcher`1.Rebuild"] = "started by a timer",
        ["Metadata.NetPack.Server.IFileLocator.HasFile"] = "passed on to the actual one",
        ["Metadata.NetPack.Server.IFileLocator.HasDirectory"] = "passed on to the actual one",
        ["Metadata.NetPack.Server.IFileLocator.get_Directories"] = "passed on to the actual one",
    };

    [Fact]
    public void Each_recursion_checks_the_stack()
    {
        var found = FindCycles(GetCalls(typeof(Traverse).Assembly));
        var unknown = found.Where(m => !m.Any(Limited.ContainsKey)).Select(m => string.Join(" -> ", m)).ToList();

        Assert.True(unknown.Count == 0, $"Add a check of StackGuard.IsLow, or an entry above if the depth is limited:\n{string.Join("\n", unknown)}");
        Assert.Empty(Limited.Keys.Except(found.SelectMany(m => m)));
    }

    [Fact]
    public void Recursions_without_a_check_are_found()
    {
        var found = FindCycles(GetCalls(typeof(Samples), typeof(Derived))).Select(m => string.Join(" ", m)).ToList();

        Assert.Equal(
            ["Derived.Virtual", "Samples.Async", "Samples.Direct", "Samples.First Samples.Second", "Samples.Iterator", "Samples.Lambda"],
            found.Select(m => m.Replace("RecursionTests.", "")).Order(StringComparer.Ordinal));
    }

    /// <summary>The functions that each function may call. There are none for those that check the stack.</summary>
    private static Dictionary<MethodBase, HashSet<MethodBase>> GetCalls(Assembly assembly) => GetCalls(assembly.GetTypes());

    private static Dictionary<MethodBase, HashSet<MethodBase>> GetCalls(params Type[] roots)
    {
        var types = roots.Concat(roots.SelectMany(m => m.GetNestedTypes(All))).Distinct().ToList();
        var methods = types.SelectMany(m => m.GetMethods(All).Cast<MethodBase>().Concat(m.GetConstructors(All))).ToList();
        // A token is the same for all variants of something generic.
        var known = methods.ToDictionary(m => m.MetadataToken);
        var overrides = methods.OfType<MethodInfo>().Where(m => m.IsVirtual).ToLookup(m => m.GetBaseDefinition().MetadataToken);
        var implementations = GetImplementations(types);
        var guard = typeof(NetPack.Syntax.StackGuard).GetProperty(nameof(NetPack.Syntax.StackGuard.IsLow))!.GetMethod!;
        var calls = new Dictionary<MethodBase, HashSet<MethodBase>>();

        foreach (var method in methods)
        {
            var targets = new HashSet<MethodBase>();
            calls.Add(method, targets);

            // The body of an iterator or async function is somewhere else.
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine)
            {
                targets.UnionWith(machine.StateMachineType.GetMethods(All).Where(m => m.Name.EndsWith("MoveNext", StringComparison.Ordinal)));
            }

            foreach (var (code, target) in GetReferences(method))
            {
                if (target.Module == guard.Module && target.MetadataToken == guard.MetadataToken)
                {
                    targets.Clear();
                    break;
                }

                if (target.Module != method.Module)
                {
                    continue;
                }

                if (known.TryGetValue(target.MetadataToken, out var direct))
                {
                    targets.Add(direct);
                }

                if (code == OpCodes.Callvirt || code == OpCodes.Ldvirtftn)
                {
                    targets.UnionWith(overrides[target is MethodInfo info ? info.GetBaseDefinition().MetadataToken : 0]);
                    targets.UnionWith(implementations[target.MetadataToken]);
                }
            }
        }

        return calls;
    }

    private static ILookup<int, MethodBase> GetImplementations(IEnumerable<Type> types)
        => types.Where(m => !m.IsInterface && !m.IsGenericTypeDefinition)
            .SelectMany(m => m.GetInterfaces().Where(n => n.Module == m.Module).Select(m.GetInterfaceMap))
            .SelectMany(m => m.InterfaceMethods.Zip(m.TargetMethods))
            .ToLookup(m => m.First.MetadataToken, m => (MethodBase)m.Second);

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields().Select(m => (OpCode)m.GetValue(null)!).ToDictionary(m => m.Value);

    private static IEnumerable<(OpCode Code, MethodBase Target)> GetReferences(MethodBase method)
    {
        var code = method.GetMethodBody()?.GetILAsByteArray() ?? [];

        for (var i = 0; i < code.Length;)
        {
            var current = Codes[code[i] == 0xFE ? (short)(0xFE00 | code[++i]) : code[i]];
            i++;

            if (current.OperandType == OperandType.InlineMethod)
            {
                var types = method.DeclaringType is { IsGenericType: true } type ? type.GetGenericArguments() : null;
                var arguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
                yield return (current, method.Module.ResolveMethod(BitConverter.ToInt32(code, i), types, arguments)!);
            }

            i += current.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(code, i)),
                _ => 4,
            };
        }
    }

    /// <summary>The name as in the source, also for what the compiler moves somewhere else, e.g.
    /// to <c>&lt;Resolve&gt;g__Load|4_0</c>.</summary>
    private static string GetName(MethodBase method)
    {
        var names = new List<string>();
        var generated = Regex.Match(method.Name, @"^<+(\w+)>\w__(?:(\w+)\|)?");
        var type = method.DeclaringType;

        for (; type is not null && type.Name.StartsWith('<'); type = type.DeclaringType)
        {
            generated = generated.Success ? generated : Regex.Match(type.Name, @"^<+(\w+)>");
        }

        names.AddRange(generated.Success ? generated.Groups.Values.Skip(1).Where(m => m.Success).Select(m => m.Value) : [method.Name]);

        for (; type is not null; type = type.DeclaringType)
        {
            names.Insert(0, type.Name);
        }

        return string.Join('.', names);
    }

    /// <summary>Finds the functions that reach themselves (the algorithm of Tarjan).</summary>
    private static List<List<string>> FindCycles(Dictionary<MethodBase, HashSet<MethodBase>> calls)
    {
        var cycles = new List<List<string>>();
        var order = new Dictionary<MethodBase, int>();
        var lowest = new Dictionary<MethodBase, int>();
        var stack = new Stack<MethodBase>();
        var open = new HashSet<MethodBase>();

        void Visit(MethodBase method)
        {
            order[method] = lowest[method] = order.Count;
            stack.Push(method);
            open.Add(method);

            foreach (var target in calls[method])
            {
                if (!order.ContainsKey(target))
                {
                    Visit(target);
                    lowest[method] = Math.Min(lowest[method], lowest[target]);
                }
                else if (open.Contains(target))
                {
                    lowest[method] = Math.Min(lowest[method], order[target]);
                }
            }

            if (lowest[method] == order[method])
            {
                var cycle = new List<MethodBase>();

                do
                {
                    cycle.Add(stack.Pop());
                    open.Remove(cycle[^1]);
                }
                while (cycle[^1] != method);

                if (cycle.Count > 1 || calls[method].Contains(method))
                {
                    cycles.Add([.. cycle.Select(m => GetName(m)).Distinct().Order(StringComparer.Ordinal)]);
                }
            }
        }

        // The longest path through all of the calls is too much for the stack of some systems.
        var thread = new System.Threading.Thread(() =>
        {
            foreach (var method in calls.Keys.Where(m => !order.ContainsKey(m)))
            {
                Visit(method);
            }
        }, 64 * 1024 * 1024);
        thread.Start();
        thread.Join();
        return cycles;
    }

    private class Samples
    {
        public static int Direct(int n) => n == 0 ? 0 : Direct(n - 1) + 1;

        public static int First(int n) => n == 0 ? 0 : Second(n - 1) + 1;

        public static int Second(int n) => First(n) + 1;

        public static int Lambda(int[] n) => n.Sum(m => Lambda([m]));

        public static IEnumerable<int> Iterator(int n)
        {
            foreach (var item in Iterator(n - 1))
            {
                yield return item;
            }
        }

        public static async System.Threading.Tasks.Task Async(int n) => await Async(n - 1);

        public static int Checked(int n) => NetPack.Syntax.StackGuard.IsLow ? 0 : Checked(n - 1) + 1;

        public virtual int Virtual(int n) => 0;
    }

    private class Derived : Samples
    {
        public Samples Other { get; set; } = new();

        public override int Virtual(int n) => Other.Virtual(n) + 1;
    }
}
