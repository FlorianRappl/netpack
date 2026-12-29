namespace NetPack.Graph;

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Recognizes what belongs to Angular. Its components are ordinary TypeScript files, which are
/// compiled in the browser (JIT). What remains to be done here is to add what is only known at
/// build time, i.e. the types of the parameters, the templates, and the styles, and to make sure
/// that the compiler is there.
/// </summary>
internal static class AngularScripts
{
    /// <summary>The package that every application and library is based on.</summary>
    public const string Runtime = "@angular/core";

    /// <summary>The type to import a stylesheet with, if a component wants to have its text.</summary>
    public const string StyleType = "netpack:styles";

    /// <summary>The name of the module that loads the compiler, which cannot be that of a package.</summary>
    public const string CompilerName = "netpack:angular";

    public const string CompilerCode = """import "@angular/compiler";""";

    private static readonly Regex Import = new(@"\bfrom\s*['""]@angular/core['""]");

    private static readonly Regex Decorator = new(@"@\s*[A-Za-z_$][\w$.]*\s*\(");

    /// <summary>Tells whether a file may have components, services, etc.</summary>
    public static bool HasDecorators(string fileName, string content)
        => Path.GetExtension(fileName) is ".ts" or ".mts" or ".cts"
            && content.Contains(Runtime, StringComparison.Ordinal)
            && Import.IsMatch(content)
            && Decorator.IsMatch(content);

    /// <summary>
    /// Tells whether this is the module of Angular that asks for the compiler. The libraries on
    /// npm are only compiled in part, so that it already happens while they are loaded. If this
    /// module imports the compiler, it is there before anybody can ask for it.
    /// </summary>
    public static bool HasCompilerAccess(string fileName, string content)
        => fileName.Contains("@angular", StringComparison.Ordinal)
            && content.Contains("function getCompilerFacade(", StringComparison.Ordinal);

    /// <summary>Adds the constants for the production mode, unless there are some already.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> AddDefines(IReadOnlyList<KeyValuePair<string, string>> defines)
        => [.. defines, .. new[] { "ngDevMode", "ngI18nClosureMode" }.Where(m => !defines.Any(n => n.Key == m)).Select(m => KeyValuePair.Create(m, "false"))];
}
