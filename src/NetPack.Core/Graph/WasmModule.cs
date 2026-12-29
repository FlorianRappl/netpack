namespace NetPack.Graph;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// What a WebAssembly module needs and what it offers, and the JavaScript to load it. By
/// default an import of a <c>.wasm</c> file is nothing but its location. There are two ways
/// to get more: <c>import init from "./a.wasm?init"</c> is a function that takes the imports
/// and returns an instance, and <c>import { add } from "./a.wasm"</c> has an instance whose
/// imports are other modules, just as in the proposal for ES modules.
/// </summary>
internal sealed class WasmModule
{
    /// <summary>The name to import the helper by, which cannot be that of a package.</summary>
    public const string HelperName = "netpack:wasm";

    /// <summary>The loader for a function that creates an instance.</summary>
    public const string InitLoader = "wasm-init";

    /// <summary>The loader for the exports of an instance.</summary>
    public const string InstanceLoader = "wasm-instance";

    private WasmModule(IReadOnlyList<(string Module, string Name)> imports, IReadOnlyList<string> exports)
    {
        Imports = imports;
        Exports = exports;
    }

    public IReadOnlyList<(string Module, string Name)> Imports { get; }

    public IReadOnlyList<string> Exports { get; }

    /// <summary>Reads the names from the binary format. Null if it is something else.</summary>
    public static WasmModule? Parse(byte[] bytes)
    {
        // The version is followed by the layer, which is 1 for a component.
        if (!bytes.AsSpan().StartsWith("\0asm\u0001\0\0\0"u8))
        {
            return null;
        }

        var imports = new List<(string, string)>();
        var exports = new List<string>();
        using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
        reader.BaseStream.Position = 8;

        try
        {
            while (reader.BaseStream.Position < bytes.Length)
            {
                var id = reader.ReadByte();
                var end = GetSize(reader) + reader.BaseStream.Position;

                if (end > bytes.Length)
                {
                    return null;
                }

                if (id == 2)
                {
                    for (var count = GetSize(reader); count > 0; count--)
                    {
                        imports.Add((GetName(reader), GetName(reader)));
                        SkipType(reader);
                    }
                }
                else if (id == 7)
                {
                    for (var count = GetSize(reader); count > 0; count--)
                    {
                        exports.Add(GetName(reader));
                        reader.ReadByte();
                        GetSize(reader);
                    }
                }

                reader.BaseStream.Position = end;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException)
        {
            return null;
        }

        return new WasmModule(imports, exports);
    }

    private static long GetSize(BinaryReader reader) => reader.Read7BitEncodedInt64();

    private static string GetName(BinaryReader reader)
    {
        var length = GetSize(reader);

        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
        {
            throw new EndOfStreamException();
        }

        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }

    private static void SkipType(BinaryReader reader)
    {
        switch (reader.ReadByte())
        {
            case 0: // function
                GetSize(reader);
                break;
            case 1: // table
                SkipValueType(reader);
                SkipLimits(reader);
                break;
            case 2: // memory
                SkipLimits(reader);
                break;
            case 3: // global
                SkipValueType(reader);
                reader.ReadByte();
                break;
            case 4: // tag
                reader.ReadByte();
                GetSize(reader);
                break;
            default:
                throw new FormatException();
        }
    }

    private static void SkipValueType(BinaryReader reader)
    {
        // A reference to a certain type, i.e. `(ref null 5)`, is followed by this type.
        if (reader.ReadByte() is 0x63 or 0x64)
        {
            GetSize(reader);
        }
    }

    private static void SkipLimits(BinaryReader reader)
    {
        var flags = reader.ReadByte();
        GetSize(reader);

        if ((flags & 1) != 0)
        {
            GetSize(reader);
        }

        // The size of a page.
        if ((flags & 8) != 0)
        {
            GetSize(reader);
        }
    }

    /// <summary>The helper that creates an instance from the location of a module.</summary>
    /// <param name="hasFiles">Whether the location may be that of a local file, which is not
    /// supported by the <c>fetch</c> of Node.</param>
    public static string GetHelper(bool hasFiles) => $$"""
        export const instantiate = async (url, imports = {}) => {
          {{(hasFiles ? """
          if (url.startsWith("file:")) {
            const { readFile } = await import("node:fs/promises");
            return (await WebAssembly.instantiate(await readFile(new URL(url)), imports)).instance;
          }
          """ : "")}}
          const response = await fetch(url);
          if (!response.ok) {
            throw new Error(`Could not load ${url} (${response.status}).`);
          }
          // Not every server knows the type, without which the faster way is refused.
          const isStream = WebAssembly.instantiateStreaming && /^application\/wasm/i.test(response.headers.get("content-type"));
          const result = isStream
            ? await WebAssembly.instantiateStreaming(response, imports)
            : await WebAssembly.instantiate(await response.arrayBuffer(), imports);
          return result.instance;
        };
        """;

    /// <summary>The module for <see cref="InitLoader"/>.</summary>
    /// <param name="url">The specifier for the location, as text in JavaScript.</param>
    public static string GetInitCode(string url) => $"""
        import url from {url};
        import {"{"} instantiate {"}"} from "{HelperName}";
        export default (imports) => instantiate(url, imports);
        """;

    /// <summary>The module for <see cref="InstanceLoader"/>.</summary>
    /// <param name="url">The specifier for the location, as text in JavaScript.</param>
    /// <param name="quote">Turns a name into text in JavaScript.</param>
    public string GetInstanceCode(string url, Func<string, string> quote)
    {
        var code = new StringBuilder();
        var values = new StringBuilder();
        var count = 0;
        code.Append($"import url from {url};\nimport {{ instantiate }} from \"{HelperName}\";\n");

        foreach (var module in Imports.Distinct().GroupBy(m => m.Module, m => m.Name))
        {
            // By name, so that a missing one is noticed, and what is not used can be removed.
            var names = module.Select(name => (Name: quote(name), Local: $"i{Next()}")).ToList();
            code.Append($"import {{ {string.Join(", ", names.Select(m => $"{m.Name} as {m.Local}"))} }} from {quote(module.Key)};\n");
            values.Append($"{quote(module.Key)}: {{ {string.Join(", ", names.Select(m => $"{m.Name}: {m.Local}"))} }}, ");
        }

        // Not `exports`, or it would look like a CommonJS module.
        code.Append($"const instance = await instantiate(url, {{ {values}}});\n");

        // The location stays the default export, also if there are others.
        foreach (var name in Exports.Where(m => m != "default").Distinct())
        {
            var local = $"e{Next()}";
            code.Append($"const {local} = instance.exports[{quote(name)}];\nexport {{ {local} as {quote(name)} }};\n");
        }

        return code.Append("export default url;\n").ToString();

        string Next() => count++.ToString(CultureInfo.InvariantCulture);
    }
}
