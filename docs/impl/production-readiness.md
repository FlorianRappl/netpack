# Production readiness: corpus harness & CJS-consumption audit

Internal notes tracking the work toward trusting netpack with serious projects.
Two things live here: the real-world bundling **corpus** (how to run it, what it
proves) and a **CommonJS-consumption audit** sizing the largest known ecosystem
gap. Not part of the published docs site (the loader skips `docs/impl/`).

## Corpus harness

Hand-written fixture tests exercise constructs we thought of; they can't catch the
parser/printer/minifier choking on code that actually ships on npm. The lucide
tree-shaking report (a barrel of ~1,800 `export … from` lines dragging every icon
into the bundle) is the archetype: every individual piece had a passing unit test,
but no test bundled a real package.

The folder `corpus` has one script per package, which uses it and prints the result:

| Package | Why it's in the set |
| --- | --- |
| `react`, `react-dom` | large CommonJS with `__esModule` interop; JSX consumers |
| `lucide-react` | ESM barrel of ~1,800 re-exports (tree-shaking at scale) |
| `lodash` | big CommonJS module graph (parser + CJS stress) |
| `lodash-es` | ESM counterpart (named-export tree-shaking) |
| `date-fns` | many small ESM modules |
| `zod` | modern TypeScript-authored ESM |
| `classnames` | tiny ubiquitous CommonJS module |
| `d3` | barrels of barrels, circular imports, changes the DOM |
| `three` | a very large ES module, subpath imports, many classes |
| `rxjs` | subpath exports with several conditions |
| `immer` | relies on proxies and on names that must not be mangled |
| `iconv-lite` | needs `buffer` and `string_decoder` in the browser, and the global `Buffer` (`--provide`) |

And there are complete applications:

| Application | What it has |
| --- | --- |
| `corpus/apps/react` | React 18, `react-router-dom` with a lazy page, MUI with Emotion, `tsconfig.json` paths, the automatic JSX runtime |
| `corpus/apps/vue` | Vue 3 components with `<script setup lang="ts">` and scoped styles, `vue-router` with a lazy page, `pinia`, `element-plus` with its stylesheet |
| `corpus/apps/solid` | Solid with TypeScript, a store, a directive, a portal, and a lazy component |
| `corpus/apps/solid-server` | Solid components that are rendered on Node, with `--hydratable` |
| `corpus/apps/svelte` | Svelte 5 with TypeScript, runes (also in a `.svelte.ts` module), a preprocessor, snippets, transitions, and stores |
| `corpus/apps/svelte-server` | Svelte 5 components that are rendered on Node |
| `corpus/apps/vue-macros` | the macros of `<script setup lang="ts">` with types and models, `<style module>`, custom directives, and a template that is compiled in the browser |
| `corpus/apps/decorators` | `class-validator` and `class-transformer`, i.e. `experimentalDecorators` with `emitDecoratorMetadata` |
| `corpus/pnpm` | React 19 and `antd`, installed by pnpm: links to a store, where a package sees nothing but its own dependencies |
| `corpus/svelte4` | Svelte 4 with TypeScript and a preprocessor. It has packages of its own, as the others use Svelte 5 |
| `corpus/angular` | Angular 21 with external templates, Sass, dependency injection, signals, forms, and lazy routes (a component and an `NgModule`). It has packages of its own because of TypeScript |

`CorpusTests` bundles all of them for the web with and without minification, checks that the
output **re-parses with zero diagnostics**, and **executes** it: `corpus/run.mjs` provides the
DOM of jsdom and loads the scripts of the page. Applications have a `check.mjs`, which clicks
and types and looks at the result. What is printed has to match the `.txt` file.

```bash
./corpus.sh                                    # install the packages, if needed
dotnet test src/NetPack.Tests/NetPack.Tests.csproj --filter Category=Corpus
```

The packages are not committed, but the lock files are, so a failure is not caused by a new
version of a package. When they are not installed the tests are reported as **skipped**. In
CI there is a job of its own (`npm corpus`) that caches the packages and sets
`NETPACK_CORPUS_REQUIRED`, with which a missing package, a missing Node, or no test at all is
a failure.

**Scope / what it does not do.** jsdom is not a browser: there is no layout, no WebGL, and it
does not load module scripts by itself. The applications are bundled for production only, i.e.
the dev server with hot reloading is not covered.

**Known gap** that the applications work around, about the native compiler for Vue:

- As a template is parsed as HTML, the `/` of a self-closing component has no meaning:
  `<my-input /><p>…</p>` puts the paragraph into the slot of the component, without a message.

## Execution tests

`ExecutionTests` closes part of that gap without any corpus: it bundles small
fixtures in-process via `Bundler.WriteToDirectoryAsync` (targeting Node) and runs
the emitted entry under `node`, asserting on stdout. This proves the output
*executes*, not just parses — ESM-import linking, CommonJS `require`/default
interop, circular dependencies (the pre-cached-exports runtime), and ESM-format
output are all checked at runtime. The tests skip when `node` isn't on PATH, so the
suite still runs without it.

`BrowserExecutionTests` is the browser counterpart: it bundles a web target as UMD,
loads it as a classic `<script>` inside jsdom, and asserts the entry manipulated the
document (and that an imported helper linked and ran). jsdom is heavy, so it is one of the
packages of the corpus, and the test belongs to the same category.

## CommonJS-consumption audit

How netpack consumes CJS dependencies today, and where it will bite.

**What works (and is correct).** Each module is wrapped in a
`(module, exports, require)` factory and registered by id; the `__r` runtime
(`Bundles/JsRuntime.cs`) caches a module's `exports` object *before* running its
factory (correct circular-dependency behaviour) and applies default interop:

```js
if (e && (typeof e == "object" || typeof e == "function") && e.default === void 0) e.default = e;
```

So the common shapes all resolve correctly:

- `module.exports = …` and `exports.foo = …` (including `Object.defineProperty`).
- `import D from 'cjs'` → the whole `module.exports` (via the `.default` fallback).
- `import { foo } from 'cjs'`, `import * as ns from 'cjs'`.
- Transpiled-ESM packages (`__esModule: true` with a real `.default`) — interop
  leaves their `.default` intact.
- Mixed ESM/CJS graphs (per-module wrapping) and `require()` with a string literal
  (discovered in `JsVisitor.VisitCallExpression`, lowered to `__r(id)`).
- CJS modules are never tree-shaken (`require` marks the whole target used in
  `ExportUsage`), which is the safe choice.

**Gaps, roughly in order of how often they bite:**

1. **Dynamic / computed `require(expr)`.** Only a single string-literal argument is
   discovered (`JsVisitor`). `require('./' + name)`, template-literal requires and
   conditional requires are not bundled; at runtime the target id isn't in the
   registry, so `__r(...)` returns undefined and the module throws. This is the
   most common real-world CJS failure and there's currently no build-time
   diagnostic — it fails silently at runtime.
2. **No Node built-in polyfills for the browser.** `process`, `Buffer`, `util`,
   `stream`, etc. aren't shimmed on the web platform (`Platforms/`), so any CJS
   package assuming Node globals breaks in the browser. `process.env.NODE_ENV`
   happens to fold via `--define`, but the rest don't.
3. **`browser` field — object form is ignored.** `Dependency.GetEntry` honours the
   *string* form (`"browser": "./browser.js"` main replacement) but not the object
   map (`"browser": { "./node.js": "./browser.js", "fs": false }`) that many CJS
   libraries use to swap Node implementations out for browser ones and to stub
   modules to `false`.
4. **`require.resolve`, `require.cache`, `module.require`, `typeof require`
   guards** are not recognised.
5. **`__dirname` / `__filename`** are undefined in browser bundles; packages that
   reference them break.

Suggested sequence: (1) emit a build-time warning for an unresolved dynamic
`require`/`import` so failures stop being silent; (2) implement the `browser`
object-map substitution (localized to `Dependency`); (3) add an opt-in set of
browser polyfills for the common Node built-ins. Each is independently shippable
and testable, and the corpus is where their regressions get caught.
