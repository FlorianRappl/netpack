namespace NetPack.Graph;

using System.Text.RegularExpressions;
using NetPack.Syntax;
using NetPack.Syntax.Printer;

/// <summary>
/// The parts of a Svelte component that are not left to the compiler of Svelte. This is
/// TypeScript in the first place: Svelte 4 does not know it at all, and Svelte 5 only what can
/// be dropped, i.e. no enums. Usually it takes a preprocessor (and its configuration), but
/// here there is a parser that turns it into JavaScript anyway.
/// </summary>
internal static class SvelteScripts
{
    // The same as in Svelte: a comment may contain a script that is none. The attributes have
    // to be recognized since their values can contain `>`, as in `generics="T extends A<B>"`.
    private static readonly Regex Script = new(@"<!--[\s\S]*?-->|(<script(?:\s+[^=>'""/\s]+=(?:""[^""]*""|'[^']*'|[^>\s]+)|\s+[^=>'""/\s]+)*\s*>)([\s\S]*?)(</script\s*>)");

    private static readonly Regex TypeScriptAttribute = new(@"\s(?:lang|type)\s*=\s*[""']?(?:ts|typescript|text/typescript)(?=[""'\s>])");

    private static readonly ParserOptions Options = new() { Tolerant = true, TypeScript = true };

    /// <summary>
    /// Removes the types from the scripts of a component. The attribute <c>lang="ts"</c> stays,
    /// as it also applies to the expressions in the markup. A script that cannot be read is left
    /// as it is, because Svelte tells better what is wrong with it.
    /// </summary>
    public static string EraseTypes(string component)
        => Script.Replace(component, match => match.Groups[1].Success && TypeScriptAttribute.IsMatch(match.Groups[1].Value)
            ? $"{match.Groups[1].Value}\n{EraseScript(match.Groups[2].Value)}{match.Groups[3].Value}"
            : match.Value);

    /// <summary>Removes the types from a script.</summary>
    public static string EraseScript(string script)
    {
        var module = Parser.ParseModule(script, "script.ts", Options);
        return module.Diagnostics.Count > 0 ? script : JsPrinter.Print(module);
    }

    /// <summary>Tells whether a script may use the runes of Svelte 5, which are only known to
    /// the compiler: <c>counter.svelte.js</c> or <c>counter.svelte.ts</c>.</summary>
    public static bool HasRunes(string fileName)
        => Path.GetExtension(fileName) is ".js" or ".ts" && Path.GetFileName(fileName).Contains(".svelte.", StringComparison.Ordinal);
}
