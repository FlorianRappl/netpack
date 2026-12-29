namespace NetPack.Graph.Bundles;

using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// The parts of the module runtime that only some modules need. Each one is a function
/// that the modules reach through their <c>require</c>.
/// </summary>
[Flags]
internal enum RuntimeHelpers
{
    None = 0,

    /// <summary><c>require.d(exports, { a: () => a })</c>: defines exports as getters.</summary>
    Define = 1,

    /// <summary><c>require.s(exports, source, live)</c>: passes on all exports of another
    /// module (<c>export * from "…"</c>).</summary>
    Star = 2,

    /// <summary><c>require.i(exports)</c>: the default import of a CommonJS module.</summary>
    Default = 4,

    /// <summary><c>require.n(exports)</c>: the namespace import of a CommonJS module.</summary>
    Namespace = 8,

    /// <summary><c>require.e(exports)</c>: tells CommonJS code that it deals with an ES
    /// module, by means of the usual <c>__esModule</c>.</summary>
    Mark = 16,

    /// <summary><c>require.x(namespace)</c>: the CommonJS view on an external.</summary>
    External = 32,

    /// <summary><c>await require.a(id, module)</c>: loads a module that waits for
    /// something (<c>await</c> outside of a function) before it is ready.</summary>
    Async = 64,

    /// <summary>There are calls of <c>require</c> that lead nowhere, which is an error
    /// that modules handle.</summary>
    Missing = 128,
}

/// <summary>Runtime envelope for bundle serialization.</summary>
public static class JsRuntime
{
    /// <summary>Registry object symbol (module id → factory).</summary>
    public const string Registry = "__m";

    /// <summary>Require function symbol.</summary>
    public const string Require = "__r";

    /// <summary>
    /// How the require runtime should fall back for a <c>require(id)</c> whose id is not
    /// a bundled module, e.g. a genuinely dynamic require left in place.
    /// <see cref="Ambient"/> uses the CommonJS ambient <c>require</c>;
    /// <see cref="CreateRequire"/> synthesizes one from <c>node:module</c> for ESM
    /// output; <see cref="None"/> adds no fallback (the web, where there is no runtime
    /// require).
    /// </summary>
    public enum NativeRequire
    {
        None,
        Ambient,
        CreateRequire,
    }

    /// <summary>Emits the runtime without any of the <see cref="RuntimeHelpers"/>.</summary>
    public static string Build(bool isShared, IReadOnlyList<string> sharedNames, bool reloading, NativeRequire nativeRequire = NativeRequire.None)
        => Build(isShared, sharedNames, reloading, nativeRequire, RuntimeHelpers.None);

    /// <summary>
    /// Emits the JavaScript runtime prelude for a JS bundle as plain source text.
    /// It is deliberately written as ordinary JavaScript (rather than assembled from
    /// AST nodes) and then parsed back by the bundler, so the printer formats it and
    /// the mangler shortens its locals like any other code.
    ///
    /// The registry (<c>__m</c>) is declared separately by the bundle; this prelude
    /// wires up the lazy <c>require</c> runtime (<c>__r</c>). A module is remembered
    /// <i>before</i> its factory runs, which is the key to correct circular-dependency
    /// behaviour. It is remembered at its factory, as this is what the bundles of a page
    /// have in common: an entry and a chunk it loads later on import the same shared
    /// chunk, and thereby get the same instance of the modules in it.
    ///
    /// HMR: when <paramref name="reloading"/> is set the runtime records the module
    /// dependency graph (which module required which), exposes a <c>module.hot</c>
    /// API, and installs <c>globalThis.__netpack.apply(updates)</c>. Applying an
    /// update swaps the changed module factories, bubbles from each changed module up
    /// through its importers to the nearest <c>hot.accept</c> boundary, disposes and
    /// re-executes that boundary (falling back to a full reload when no boundary
    /// accepts the change). There is one such runtime per page, to which all bundles
    /// contribute their modules.
    /// </summary>
    internal static string Build(bool isShared, IReadOnlyList<string> sharedNames, bool reloading, NativeRequire nativeRequire, RuntimeHelpers helpers)
    {
        var sb = new StringBuilder();

        // ESM output has no ambient `require`; synthesize one so a dynamic require
        // that fell through the bundle can reach the real module system. The
        // `createRequire` binding itself is imported by the bundle (hoisted with the
        // other imports); here we only bind it.
        if (nativeRequire == NativeRequire.CreateRequire)
        {
            sb.Append("var __nr = createRequire(import.meta.url);\n");
        }

        if (sharedNames.Count > 0)
        {
            sb.Append("Object.assign(").Append(Registry).Append(", ").Append(string.Join(", ", sharedNames)).Append(");\n");
        }

        // Shared bundles only provide the registry; the consuming entry owns the
        // require runtime.
        if (isShared)
        {
            return sb.ToString();
        }

        return reloading ? BuildHot(sb, nativeRequire) : BuildPlain(sb, nativeRequire, helpers);
    }

    /// <summary>
    /// Makes several bundles that contain the same modules use the same instance of them,
    /// by letting all but the first bundle on the page take over its factories.
    /// <paramref name="key"/> has to be the same for the same code only.
    /// </summary>
    internal static string ShareInstances(string key, IEnumerable<int> ids)
        => $$"""
            (function (all) {
              [{{string.Join(", ", ids)}}].forEach(function (id) { {{Registry}}[id] = all[id] = all[id] || {{Registry}}[id]; });
            })(globalThis.__netpack_{{key}} = globalThis.__netpack_{{key}} || {});
            """;

    /// <summary>What <c>__r</c> does first: a require whose id is not a bundled module
    /// is delegated to the runtime's real require. If there is none, it fails in the way
    /// that is expected by code which can do without the module.</summary>
    private static void AppendFallback(StringBuilder sb, NativeRequire nativeRequire, bool canMiss)
    {
        var target = nativeRequire switch
        {
            NativeRequire.Ambient => "require",
            NativeRequire.CreateRequire => "__nr",
            _ => null,
        };

        if (target is not null)
        {
            sb.Append("  if (!(id in ").Append(Registry).Append(")) return ").Append(target).Append("(id);\n");
        }
        else if (canMiss)
        {
            sb.Append("  if (!(id in ").Append(Registry).Append(")) throw Object.assign(new Error(\"Cannot find module '\" + id + \"'\"), { code: \"MODULE_NOT_FOUND\" });\n");
        }
    }

    private static void AppendNative(StringBuilder sb, NativeRequire nativeRequire)
    {
        if (nativeRequire != NativeRequire.None)
        {
            var source = nativeRequire == NativeRequire.Ambient ? "require" : "__nr";
            sb.Append(Require).Append(".resolve = ").Append(source).Append(".resolve;\n");
            sb.Append(Require).Append(".cache = ").Append(source).Append(".cache;\n");
        }
    }

    private static string BuildPlain(StringBuilder sb, NativeRequire nativeRequire, RuntimeHelpers helpers)
    {
        var isAsync = helpers.HasFlag(RuntimeHelpers.Async);

        sb.Append("function ").Append(Require).Append("(id) {\n");
        AppendFallback(sb, nativeRequire, helpers.HasFlag(RuntimeHelpers.Missing));
        sb.Append("  var factory = ").Append(Registry).Append("[id], mod = factory.m;\n");
        sb.Append("  if (!mod) {\n");
        sb.Append("    mod = factory.m = { exports: {} };\n");
        // A module that failed is run again the next time, as in Node.
        sb.Append("    try { ").Append(isAsync ? "mod.done = " : "").Append("factory(mod, mod.exports, ").Append(Require).Append("); }\n");
        sb.Append("    catch (err) { factory.m = null; throw err; }\n");
        sb.Append("  }\n");
        sb.Append("  return mod.exports;\n");
        sb.Append("}\n");
        AppendNative(sb, nativeRequire);
        AppendHelpers(sb, helpers, Require, $"{Registry}[id].m");
        return sb.ToString();
    }

    private static void AppendHelpers(StringBuilder sb, RuntimeHelpers helpers, string target, string instance)
    {
        void Add(RuntimeHelpers helper, string name, string code)
        {
            if (helpers.HasFlag(helper))
            {
                sb.Append(target).Append('.').Append(name).Append(" = ").Append(code).Append(";\n");
            }
        }

        Add(RuntimeHelpers.Define, "d",
            """
            function (exports, getters) {
              for (var name in getters) Object.defineProperty(exports, name, { enumerable: true, get: getters[name] });
            }
            """);

        Add(RuntimeHelpers.Mark, "e",
            """
            function (exports) {
              Object.defineProperty(exports, "__esModule", { value: true });
            }
            """);

        // What a module exports itself takes precedence, and `default` is never passed on.
        Add(RuntimeHelpers.Star, "s",
            """
            function (exports, source, live) {
              for (let name in source) {
                if (name != "default" && !Object.prototype.hasOwnProperty.call(exports, name)) {
                  if (live) Object.defineProperty(exports, name, { enumerable: true, get: function () { return source[name]; } });
                  else exports[name] = source[name];
                }
              }
            }
            """);

        if ((helpers & (RuntimeHelpers.Default | RuntimeHelpers.Namespace)) != 0)
        {
            // Either a compiled ES module or (for an external) a real one.
            sb.Append("function __es(exports) { return exports && (exports.__esModule || exports[Symbol.toStringTag] == \"Module\"); }\n");
        }

        Add(RuntimeHelpers.Default, "i",
            """
            function (exports) {
              return __es(exports) && "default" in exports ? exports.default : exports;
            }
            """);

        // `import * as fn from "fn"; fn();` has always been possible for a CommonJS module,
        // so rather extend what it exports than wrap it.
        Add(RuntimeHelpers.Namespace, "n",
            """
            function (exports) {
              if (__es(exports)) return exports;
              if (!exports || typeof exports != "object" && typeof exports != "function") return { default: exports };
              if (Object.isExtensible(exports) && !("default" in exports)) Object.defineProperty(exports, "default", { value: exports, configurable: true, writable: true });
              return exports.default === exports ? exports : Object.assign({}, exports, { default: exports });
            }
            """);

        // `import * as ns from "react"` wraps what `require("react")` yields, which is what
        // CommonJS code expects. An external that is an ES module stays as it is.
        Add(RuntimeHelpers.External, "x",
            """
            function (ns) {
              var value = ns.default;
              return value && (typeof value == "object" || typeof value == "function") && Object.keys(ns).every(function (name) {
                return name == "default" || name == "module.exports" || name in value;
              }) ? value : ns;
            }
            """);

        // `for` tells which module a module currently waits for. Following it reveals
        // whether two modules would wait for each other, i.e. forever.
        Add(RuntimeHelpers.Async, "a",
            $$"""
            function (id, parent) {
              {{Require}}(id);
              var mod = {{instance}};
              for (var other = mod; other; other = other.for) if (other === parent) return mod.exports;
              if (parent) parent.for = mod;
              return Promise.resolve(mod.done).then(function () { return mod.exports; });
            }
            """);
    }

    private static string BuildHot(StringBuilder sb, NativeRequire nativeRequire)
    {
        // Every bundle carries the runtime, but only the first one on the page starts it.
        sb.Append("var __n = globalThis.__netpack || (globalThis.__netpack = (function (").Append(Registry).Append(") {\n");
        sb.Append("var __c = {};\n");
        sb.Append("var __h = {};\n");

        // Hot record: per-module data, dispose handlers, importers (parents) and
        // whether the module accepts its own updates.
        sb.Append("function __rec() { return { data: {}, disposers: [], parents: [], accepted: false, cb: null }; }\n");

        sb.Append("function __hot(id) {\n");
        sb.Append("  var rec = __h[id] || (__h[id] = __rec());\n");
        sb.Append("  return {\n");
        sb.Append("    data: rec.data,\n");
        sb.Append("    accept: function (dep, cb) { rec.accepted = true; var fn = typeof dep == \"function\" ? dep : cb; if (typeof fn == \"function\") rec.cb = fn; },\n");
        sb.Append("    dispose: function (cb) { rec.disposers.push(cb); },\n");
        sb.Append("    decline: function () { rec.declined = true; },\n");
        // Whoever accepted an update may find out that it is not able to handle it. Handing
        // it to the importers is not enough: those that are components keep what they know.
        sb.Append("    invalidate: function () { location.reload(); }\n");
        sb.Append("  };\n");
        sb.Append("}\n");

        sb.Append("function ").Append(Require).Append("(id) {\n");
        AppendFallback(sb, nativeRequire, canMiss: true);
        sb.Append("  var mod = __c[id];\n");
        sb.Append("  if (mod) return mod.exports;\n");
        sb.Append("  mod = __c[id] = { exports: {} };\n");
        sb.Append("  mod.hot = __hot(id);\n");
        sb.Append("  function link(dep) {\n");
        sb.Append("    var rec = __h[dep] || (__h[dep] = __rec());\n");
        sb.Append("    if (rec.parents.indexOf(id) < 0) rec.parents.push(id);\n");
        sb.Append("    return dep;\n");
        sb.Append("  }\n");
        sb.Append("  var req = Object.assign(function (dep) { return ").Append(Require).Append("(link(dep)); }, ").Append(Require).Append(", {\n");
        sb.Append("    a: function (dep, parent) { return ").Append(Require).Append(".a(link(dep), parent); }\n");
        sb.Append("  });\n");
        sb.Append("  try { mod.done = ").Append(Registry).Append("[id](mod, mod.exports, req); }\n");
        sb.Append("  catch (err) { delete __c[id]; throw err; }\n");
        sb.Append("  return mod.exports;\n");
        sb.Append("}\n");

        AppendNative(sb, nativeRequire);

        // An update may start to use any of the helpers.
        AppendHelpers(sb, ~RuntimeHelpers.None, Require, "__c[id]");

        sb.Append("function __apply(updates) {\n");
        sb.Append("  var dirty = [];\n");
        sb.Append("  updates.forEach(function (u) { ").Append(Registry).Append("[u.id] = u.factory; dirty.push(u.id); });\n");
        sb.Append("  var outdated = {};\n");
        sb.Append("  var boundaries = [];\n");
        // Only bubble modules that are actually loaded; freshly added modules are
        // just registered and will run when an importer re-requires them.
        sb.Append("  var queue = dirty.filter(function (id) { return __h[id] && __c[id]; });\n");
        sb.Append("  while (queue.length) {\n");
        sb.Append("    var id = queue.shift();\n");
        sb.Append("    if (outdated[id]) continue;\n");
        sb.Append("    outdated[id] = true;\n");
        sb.Append("    var rec = __h[id];\n");
        sb.Append("    if (rec && rec.declined) { location.reload(); return; }\n");
        sb.Append("    if (rec && rec.accepted) { boundaries.push({ id: id, cb: rec.cb }); continue; }\n");
        sb.Append("    var parents = rec ? rec.parents : [];\n");
        sb.Append("    if (!parents.length) { location.reload(); return; }\n");
        sb.Append("    for (var i = 0; i < parents.length; i++) queue.push(parents[i]);\n");
        sb.Append("  }\n");
        sb.Append("  Object.keys(outdated).forEach(function (id) {\n");
        sb.Append("    var rec = __h[id];\n");
        sb.Append("    if (rec) { rec.disposers.forEach(function (fn) { try { fn(rec.data); } catch (err) {} }); rec.disposers = []; rec.accepted = false; rec.cb = null; }\n");
        sb.Append("    delete __c[id];\n");
        sb.Append("  });\n");
        sb.Append("  boundaries.forEach(function (m) {\n");
        sb.Append("    try {\n");
        // As in Vite, the callback is the one of the previous version and gets the new one.
        sb.Append("      var exports = ").Append(Require).Append("(m.id);\n");
        sb.Append("      if (typeof m.cb == \"function\") m.cb(exports);\n");
        sb.Append("    } catch (err) { location.reload(); }\n");
        sb.Append("  });\n");
        sb.Append("}\n");

        // A module that is there already may have been updated in the meantime, or have
        // state, so a bundle that is loaded later on must not replace it.
        sb.Append("function __add(modules) {\n");
        sb.Append("  for (var id in modules) if (!(id in ").Append(Registry).Append(")) ").Append(Registry).Append("[id] = modules[id];\n");
        sb.Append("}\n");
        sb.Append("return { require: ").Append(Require).Append(", modules: ").Append(Registry).Append(", apply: __apply, add: __add };\n");
        sb.Append("})({}));\n");
        sb.Append("var ").Append(Require).Append(" = __n.require;\n");
        sb.Append("__n.add(").Append(Registry).Append(");\n");
        return sb.ToString();
    }
}
