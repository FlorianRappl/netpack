namespace NetPack.Tests;

using System.Linq;
using System.Threading.Tasks;
using NetPack.Graph;
using NetPack.Syntax;
using Xunit;

/// <summary>
/// What the macros of <c>&lt;script setup&gt;</c> are compiled to, in particular those that
/// only have a type. Whether the components work is up to <c>corpus/apps/vue-macros</c>.
/// </summary>
public class VueMacroTests
{
    private static string Generate(string setup, string? classic = null)
    {
        var code = VueSfc.Generate(new VueDescriptor { ScriptSetup = setup, Script = classic, RelativePath = "A.vue", TemplateNames = new System.Collections.Generic.HashSet<string>() });
        Assert.Empty(Parser.ParseModule(code, "A.vue", ParserOptions.ForFile("A.vue")).Diagnostics);
        return code;
    }

    private static string LineOf(string code, string option)
        => code.Split('\n').Single(m => m.StartsWith($"  {option}: "))[$"  {option}: ".Length..].TrimEnd(',');

    private static string PropsOf(string declarations, string type)
        => LineOf(Generate($"{declarations}\ndefineProps<{type}>()"), "props");

    [Theory]
    [InlineData("string", "String")]
    [InlineData("number", "Number")]
    [InlineData("boolean", "Boolean")]
    [InlineData("bigint", "BigInt")]
    [InlineData("symbol", "Symbol")]
    [InlineData("unique symbol", "Symbol")]
    [InlineData("object", "Object")]
    [InlineData("'a' | \"b\"", "String")]
    [InlineData("`a-${string}`", "String")]
    [InlineData("1 | -2", "Number")]
    [InlineData("true", "Boolean")]
    [InlineData("string[]", "Array")]
    [InlineData("readonly string[]", "Array")]
    [InlineData("[a: string, b?: number]", "Array")]
    [InlineData("(string | number)[]", "Array")]
    [InlineData("Array<Map<string, Set<number>>>", "Array")]
    [InlineData("Map<string, number>", "Map")]
    [InlineData("ReadonlySet<string>", "Set")]
    [InlineData("Record<string, number>", "Object")]
    [InlineData("{ b: string }", "Object")]
    [InlineData("{ (): void }", "Function")]
    [InlineData("() => void", "Function")]
    [InlineData("<T>(value: T) => value is string", "Function")]
    [InlineData("new () => Date", "Function")]
    [InlineData("(() => void) | string", "[Function, String]")]
    [InlineData("string | number", "[String, Number]")]
    [InlineData("boolean | string", "[Boolean, String]")]
    [InlineData("string | null", "[String, null]")]
    [InlineData("NonNullable<string | null>", "String")]
    [InlineData("string & {}", "String")]
    [InlineData("Local", "Object")]
    [InlineData("Alias", "[String, Number]")]
    [InlineData("Recursive", "[Array, String]")]
    // Whatever is not known here is not checked, ...
    [InlineData("any", "null")]
    [InlineData("HTMLElement", "null")]
    [InlineData("Imported", "null")]
    [InlineData("Local['b']", "null")]
    [InlineData("keyof Local", "null")]
    [InlineData("typeof import('./a')", "null")]
    [InlineData("string extends 'a' ? 1 : 2", "null")]
    [InlineData("Imported | string", "null")]
    // ... unless it has an influence on the value.
    [InlineData("Imported | boolean", "Boolean, skipCheck: true")]
    public void The_type_of_a_prop_has_a_constructor(string type, string expected)
    {
        const string declarations = """
            import type { Imported } from "./types";
            interface Local { b: string }
            type Alias = string | number;
            type Recursive = Recursive[] | string;
            """;

        Assert.Equal($$"""{ "a": { type: {{expected}}, required: true } }""", PropsOf(declarations, $"{{ a: {type} }}"));
        // Something must not be left over that belongs to the next member.
        Assert.Equal($$"""{ "a": { type: {{expected}}, required: false }, "b": { type: Number, required: true } }""", PropsOf(declarations, $"{{\n  a?: {type}\n  b: number\n}}"));
    }

    [Theory]
    [InlineData("interface P { a: string }", "P", "a")]
    [InlineData("export interface P { readonly a: string, 'b-c'?: number; d(): void }", "P", "a b-c? d")]
    [InlineData("interface A { a: string } interface P extends A { b: string }", "P", "b a")]
    [InlineData("interface A { a: string } interface P extends /* @vue-ignore */ A { b: string }", "P", "b")]
    [InlineData("import { A } from './a'; interface P extends /* @vue-ignore */ A { b: string }", "P", "b")]
    [InlineData("interface P { a: string } interface P { b: string }", "P", "a b")]
    [InlineData("type A = { a: string }; type P = A & { b?: string }", "P", "a b?")]
    [InlineData("type P = { kind: 'a', a: string } | { kind: 'b', b: string }", "P", "kind a? b?")]
    [InlineData("interface A { a: string; b?: string }", "Partial<A>", "a? b?")]
    [InlineData("interface A { a: string; b?: string }", "Required<A>", "a b")]
    [InlineData("interface A { a: string; b: string; c: string }", "Pick<A, 'a' | 'c'>", "a c")]
    [InlineData("interface A { a: string; b: string } type K = 'a'", "Readonly<Omit<A, K>>", "b")]
    [InlineData("interface P<T extends object = {}> { items: T[]; [key: string]: unknown }", "P<{ a: Map<string, Set<string>> }>", "items")]
    [InlineData("", "{ get: string; readonly: boolean; type?: 'a' }", "get readonly type?")]
    [InlineData("", "{}", "")]
    public void The_members_of_a_type_are_the_props(string declarations, string type, string expected)
    {
        var props = PropsOf(declarations, type);
        var names = System.Text.RegularExpressions.Regex.Matches(props, @"""([^""]+)"": \{ type: .*?, required: (\w+) \}").Select(m => m.Groups[1].Value + (m.Groups[2].Value == "false" ? "?" : ""));
        Assert.Equal(expected, string.Join(' ', names));
    }

    [Fact]
    public void Types_of_the_other_script_are_known()
        => Assert.Contains("\"a\": { type: String, required: true }", Generate("defineProps<P>()", "export interface P { a: string }"));

    [Theory]
    [InlineData("{ (e: 'a', id: number): void; (e: 'b' | 'c'): void }", "\"a\", \"b\", \"c\"")]
    [InlineData("(e: 'a') => void", "\"a\"")]
    [InlineData("{ a: [id: number]; 'update:b': []; c(id: number): void }", "\"a\", \"update:b\", \"c\"")]
    [InlineData("Events", "\"x\", \"y\"")]
    [InlineData("(e: Names) => void", "\"n\", \"m\"")]
    public void The_events_are_found_in_the_type(string type, string expected)
        => Assert.Equal($"[{expected}]", LineOf(Generate($"interface Events {{ (e: 'x'): void; (e: 'y'): void }}\ntype Names = 'n' | 'm';\nconst emit = defineEmits<{type}>()"), "emits"));

    [Fact]
    public void A_model_is_a_prop_with_an_event()
    {
        var code = Generate("const a = defineModel<boolean>();\nconst b = defineModel('b', { type: Number, default: 1, get: (v) => v + offset });\nconst offset = 1;");

        Assert.Equal("""{ "modelValue": { type: Boolean }, "modelModifiers": {}, "b": { type: Number, default: 1 }, "bModifiers": {} }""", LineOf(code, "props"));
        Assert.Equal("""["update:modelValue", "update:b"]""", LineOf(code, "emits"));
        Assert.Contains("const a = _vue_useModel(__props, \"modelValue\");", code);
        // These may refer to something in `setup`.
        Assert.Contains("const b = _vue_useModel(__props, \"b\", { get: (v) => v + offset });", code);
        Assert.Contains("import { useModel as _vue_useModel } from \"vue\";", code);
    }

    [Fact]
    public void Models_are_merged_with_other_props_and_events()
    {
        var code = Generate("defineProps(['x']);\ndefineEmits<{ y: [] }>();\ndefineModel();");

        Assert.StartsWith("_vue_mergeModels(['x'], { \"modelValue\"", LineOf(code, "props"));
        Assert.Equal("_vue_mergeModels([\"y\"], [\"update:modelValue\"])", LineOf(code, "emits"));
    }

    [Fact]
    public void Slots_are_available()
        => Assert.Contains("const slots = __ctx.slots;", Generate("const slots = defineSlots<{ default(): any }>();"));

    [Fact]
    public void An_imported_type_is_not_a_binding()
    {
        // Without `type` it could be anything, but the template does not use it.
        Assert.Contains("return { a };", Generate("import { Item } from './types';\nconst a: Item = 1;"));
    }

    // -- mistakes ----------------------------------------------------------

    private static async Task<string> FindMessage(string component, string extra = "")
    {
        using var project = new TestProject(("main.js", "import './A.vue';"), ("A.vue", component), ("types.ts", "export interface P { a: string }"), ("setup.ts", extra));
        var result = await Bundler.BundleAsync(project.PathOf("main.js"), new BundleOptions { Externals = ["vue"] });
        var message = Assert.Single(result.Messages);
        Assert.Equal(message.Severity == DiagnosticSeverity.Warning, result.Success);
        return $"{System.IO.Path.GetFileName(message.FileName)}:{message.Line}:{message.Column}: {message.Text}";
    }

    [Theory]
    [InlineData("import { P } from './types';\ndefineProps<P>();", "A.vue:4:13: The members of the type have to be known, which is not possible for 'P' as it is imported from \"./types\". Declare it")]
    [InlineData("import type * as T from './types';\ndefineProps<T.P>();", "A.vue:4:13: The members of the type have to be known, which is not possible for 'T.P' as it is imported from")]
    [InlineData("import { P } from './types';\ninterface A extends P { b: string }\ndefineProps<A>();", "A.vue:4:21: The members of the type")]
    [InlineData("defineProps<Missing>();", "A.vue:3:13: The members of the type have to be known, which is not possible for 'Missing'.")]
    [InlineData("defineProps<{ [K in 'a']: string }>();", "A.vue:3:13: The members of the type have to be known, which is not possible for this kind of type.")]
    [InlineData("defineProps<{ a: string }>({ a: String });", "A.vue:3:1: defineProps accepts either a type or an argument, but not both.")]
    [InlineData("defineEmits<{ (e: string): void }>();", "A.vue:3:19: The names of the events have to be literals")]
    [InlineData("const name = 'a';\ndefineModel(name);", "A.vue:4:1: The name of a model has to be a string literal.")]
    [InlineData("defineModel();\ndefineModel();", "A.vue:4:1: There are several models with the name \"modelValue\".")]
    [InlineData("const p = [defineProps<{ a: string }>()];", "A.vue:3:12: defineProps can only be used as a statement")]
    [InlineData("defineProps(['a']);\ndefineProps(['b']);", "A.vue:4:1: There must not be another call of defineProps.")]
    [InlineData("const { a } = defineProps<{ a: string }>();", "A.vue:3:7: Props that are destructured keep their first value.")]
    public async Task What_is_not_supported_is_reported(string setup, string expected)
    {
        Assert.StartsWith(expected, await FindMessage($"<template><p></p></template>\n<script setup lang=\"ts\">\n{setup}\n</script>\n"));
        // The parser for HTML does not keep these.
        Assert.StartsWith(expected, await FindMessage($"<template><p></p></template>\r\n<script setup lang=\"ts\">\r\n{setup.Replace("\n", "\r\n")}\r\n</script>\r\n"));
    }

    [Fact]
    public async Task Mistakes_are_found_in_the_file_of_a_script()
        => Assert.StartsWith("setup.ts:3:13: ", await FindMessage("<script setup lang=\"ts\" src=\"./setup.ts\"></script>", "\nconst a = 1;\ndefineProps<Missing>();\n"));
}
