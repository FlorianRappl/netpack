# Other features

Assorted things netpack does today that don't warrant their own page yet.

## Output formats

By default netpack emits ES modules; `--format` (`esm`, `cjs`, `umd`, `systemjs`)
picks the envelope each JavaScript bundle is wrapped in. See
[Output formats](./output-formats.md) for the details, limitations, and why ESM
is the best choice.

## Tree shaking

netpack computes which exports of each module are actually used across the
whole graph (once per build, cached) and drops the rest — an `export` no
importer ever references doesn't make it into the output bundle.

A module nothing is used of is dropped as well if it has no side effects, i.e. if
netpack can tell so from its code or if the package says so via
[`sideEffects`](https://webpack.js.org/guides/tree-shaking/) in its `package.json`:
`false`, or the files (also patterns such as `"*.css"` or `"./src/**/*.js"`) that do
have some.

The result of a function call may be unused, but the call itself could do something and
is kept. Put `/*@__PURE__*/` (or `/*#__PURE__*/`) in front of it if that is not the case:

```js
export const theme = /*@__PURE__*/ createTheme({ dark: true });
export const store = /*@__PURE__*/ new Store();
```

The arguments still count, i.e. the call is only removed if they have no side effects
either. JSX elements are treated like that without any annotation.

## Dynamic `require()` / `import()`

A `require()` or `import()` whose argument is a **constant string** is bundled
like a static import — and that includes the accidentally-dynamic forms whose
value is still knowable at build time:

```js
require("./a")                 // plain string
require(`./a`)                 // template literal, no substitutions
require("./" + "a")            // concatenation of string literals
import("./chunks/" + name)     // NOT folded — `name` is dynamic
```

The first three resolve to a single module and are bundled (a dynamic `import()`
still becomes its own chunk). A genuinely dynamic argument — a variable, a call, a
template with substitutions — is **left untouched** as a real runtime
`require`/`import`.

On `--platform node` / `deno` a left-in dynamic `require(expr)` still works: the
bundle runtime falls back to the real module system for a specifier it didn't
bundle — the ambient `require` for CommonJS output, or a `createRequire(import.meta.url)`
synthesized from `node:module` for ESM output. That shim is only emitted when a
bundle actually contains a dynamic require. On the web there is no runtime
`require`, so a dynamic one is left as-is (it will throw if reached) — point it at a
real module with [`--alias`](./importmaps-and-externals.md) or make the specifier
constant instead.

### Context imports

An interpolated dynamic import with a static prefix and suffix around the dynamic
part is a **context import** — it's expanded into a lazy chunk for every file that
matches:

```js
// loads one of ./locales/en.js, ./locales/fr.js, … on demand
const messages = await import(`./locales/${lang}.js`);
```

netpack globs the prefix's directory (recursively) for files matching the static
prefix and suffix, makes each its own lazy chunk, and rewrites the call to pick the
right one by the runtime value. A nested match keeps its subpath in the key (e.g.
`en/base`). The prefix must be relative (`./` or `../`) and the suffix non-empty; a
template with no matches is left as an ordinary runtime import.

Context `require(`…`)` works the same way but, being synchronous, inlines each
match into the current bundle instead of code-splitting it:

```js
const handler = require(`./commands/${name}.js`);   // all ./commands/*.js inlined, one chosen
```

### Glob imports

`import.meta.glob` gives you all files that match a pattern, in the same way as Vite:

```js
const pages = import.meta.glob("./pages/*.js");
// {
//   "./pages/about.js": () => import("./pages/about.js"),
//   "./pages/home.js": () => import("./pages/home.js"),
// }

for (const load of Object.values(pages)) {
  const page = await load();
}
```

Each file is a lazy chunk, unless you use `eager: true` to import all of them right away.
The options are:

| Option | Default | Meaning |
| --- | --- | --- |
| `eager` | `false` | The values are the modules themselves instead of functions. |
| `import` | all exports | The name of a single export, e.g. `"setup"` or `"default"`. |
| `query` | none | Something to add to each import: `"?raw"` for the content as text, `"?url"` for the location of the file, the parameters of an [image](./images-and-assets.md), or `"?init"` for [WebAssembly](./images-and-assets.md#webassembly). |
| `exhaustive` | `false` | Also look for hidden files, and in `node_modules`. |

```js
const icons = import.meta.glob("./icons/*.svg", { query: "?raw", import: "default", eager: true });
const pages = import.meta.glob(["./pages/**/*.{js,ts}", "!**/*.test.*"]);
```

A pattern starts with `./` or `../`, or with `/` or `**/` for the root of the project, in
which case the keys start with a `/`. It may contain `*`, `**`, `?`, `[abc]` and `{a,b}`. With
several patterns a file has to match one of them, and none that starts with a `!`. Aliases
are not supported.

All arguments have to be literals, as the files are found while the project is built. In
watch mode there is a new build if a file is added or deleted.

## Source maps

```sh
npx netpack bundle src/index.html --sourcemap
```

Emits a `.js.map` next to each JavaScript bundle. `serve` always emits
source maps, regardless of this flag, since you're debugging live.

The option also accepts a mode:

| Mode | Source map | Comment in the bundle |
| --- | --- | --- |
| `--sourcemap=linked` | `.js.map` next to the bundle | name of that file |
| `--sourcemap=inline` | part of the bundle | the source map itself |
| `--sourcemap=external` | `.js.map` next to the bundle | none |

`--sourcemap` alone is the same as `--sourcemap=linked`. Use `external` if the source maps
are only for yourself, e.g. to upload them to an error tracker before the rest gets
published.

The source maps contain the original code. Use `--sources-content=false` to leave it out,
in which case only the paths of the files (relative to the project) remain.

## Output file (`--outfile`)

By default the output is called like its source, within the directory given by `--outdir`. If
the entry point is a script or a stylesheet, use `--outfile` to choose the name of the file:

```sh
npx netpack bundle src/index.ts --outfile lib/my-lib.min.js --minify --sourcemap
```

The source map (`my-lib.min.js.map`), chunks and assets are written to the same directory.
The name is used as it is, i.e. a `[hash]` in `--entry-names` only applies to the chunks. The
option cannot be combined with `--outdir`, and an HTML page as well as several entry points
still need the latter.

## Minification

```sh
npx netpack bundle src/index.html --minify
```

Optimizes JS, CSS and the HTML shell for size. `bundle`'s summary table
shows the effect directly — compare a build with and without `--minify`.

This includes code that never runs, i.e. a branch whose condition is decided by a literal
(`if (false)`, `!true && …`, `0 ? … : …`) and what follows a `return`, `throw`, `break`, or
`continue`. A module that is only loaded by such code does not become a part of the
output. Without `--minify` the code stays as it is, apart from what is decided by a
[constant](#compile-time-constants---define).

## Drop (`--drop`)

Leaves out code that only is of use during development:

```sh
npx netpack bundle src/index.html --drop console --drop debugger
```

- `console` removes all calls of the methods of `console` — **including the arguments**,
  i.e. in `console.log(next())` the function is not called any more. Where the result is
  used it becomes `undefined`. A variable of your own with the name `console` is not
  affected, and neither is `window.console`.
- `debugger` removes all `debugger` statements.

This also applies to the code of packages. Something that is only imported to be logged
is not a part of the output with `--minify`.

## Log level (`--log-level`)

Controls how much netpack prints. It is a global flag — it works with any
command (`bundle`, `serve`, `analyze`, …):

```sh
npx netpack bundle src/index.html --log-level warning
```

The levels, least to most verbose, are `silent`, `error`, `warning`, `info`
(default), `debug`, and `verbose`. Each shows its own tier and everything below
it — `warning` shows warnings and errors but not the normal build chatter,
`silent` shows nothing, and `debug`/`verbose` add extra diagnostic detail on top
of the usual output.

## Compile-time constants (`--define`)

Replaces a global identifier or member expression with a constant expression — the
value is inlined, and what it decides (`if`, `?:`, `&&`, `||`, `!`, comparisons) is
evaluated. Dead branches go away along with the modules they would have loaded.

```sh
npx netpack bundle src/index.html --define __VERSION__=\"1.4.0\" --define DEBUG=false
```

The replacement text must be valid JavaScript, so a string constant keeps its
quotes (`--define API=\"/v2\"`). `process.env.NODE_ENV` is defined for you
(`development` under `serve`, `production` for an optimized build); a `--define`
of your own overrides it. Both `bundle` and `serve` accept the flag, repeatably.

Only uses of the global are replaced: neither a text that contains the name nor a
variable or parameter of the same name, and no assignment (`process.env.NODE_ENV = …`)
either. A name or value that is not JavaScript on its own (such as `@VERSION@`) is
replaced in the text of the file instead, wherever it occurs.

`import.meta.env.MODE` (`"development"` under `serve`, `"production"` otherwise),
`import.meta.env.DEV`, and `import.meta.env.PROD` (both of them boolean) are defined, too,
so code that is only meant for the development does not end up in the build:

```js
if (import.meta.env.DEV) {
  import('./debug.js');
}
```

### `.env` files

The variables of `.env` and `.env.local` (which has precedence) in the current
directory are available as strings, if their name starts with `VITE_`:

```sh
# .env
VITE_API_URL=https://api.example.com
```

```js
fetch(`${import.meta.env.VITE_API_URL}/users`);
```

## Import aliases (`--alias`)

Rewrites an import specifier to another package or a local file.

```sh
npx netpack bundle src/index.html --alias react=preact/compat --alias @=./src
```

A bare target (`preact/compat`) is resolved like any dependency; a path target
(`./src`) is resolved from the working directory. Matching is on the specifier,
so `import "@"` picks up the alias.

### TypeScript `paths`

netpack also honours the `compilerOptions.paths` mapping from the `tsconfig.json`
closest to the **importing file** as a resolution fallback, so aliases like
`@/*` → `./src/*` work without a matching `--alias`. Because the lookup is
per-file, a monorepo where each package has its own `tsconfig.json` (and its own
`paths`) resolves correctly:

```jsonc
// tsconfig.json
{ "compilerOptions": { "baseUrl": ".", "paths": { "@/*": ["./src/*"] } } }
```

With that, `import { Foo } from "@/components"` resolves to `src/components`.
Targets are resolved relative to `baseUrl` (or the tsconfig's own directory when
`baseUrl` is absent). Both options may be inherited by `extends`, from a relative path
or a package. As in TypeScript, `paths` replace the inherited ones as a whole, and
everything is relative to the file that contains it. If a `tsconfig.json` has nothing
but `references` (`"files": []`), the first of them with `paths` is used. Each `tsconfig.json` is parsed at most once and the
directory lookup is cached, and the mapping is only consulted when a specifier
doesn't resolve normally, so it adds no cost to regular imports. An explicit
`--alias` still wins.

## Loaders (`--loader`)

Overrides how a file extension is turned into a module, replacing the built-in
handling.

```sh
npx netpack bundle src/index.html --loader .svg=text --loader .frag=text
```

Available loaders: `js`, `jsx`, `ts`, `tsx`, `json`, `css`, `text` (import the
file's contents as a string), `base64`, `dataurl` (inline as a `data:` URI),
`bytes` (a `Uint8Array`),
`file`/`copy` (emit the file and import its URL), and `empty`. The
inline loaders (`text`/`base64`/`dataurl`/`bytes`/`empty`) produce a JS module, so they
apply to files imported from JavaScript.

### Import attributes

The type of a single import can be given in the code. It wins against the extension and
`--loader`:

```js
import config from './config.txt' with { type: 'json' };
import shader from './shader.js' with { type: 'text' };
import font from './font.ttf' with { type: 'bytes' };    // Uint8Array
import sheet from './element.css' with { type: 'css' };  // CSSStyleSheet, not applied

const { default: data } = await import('./data.json', { with: { type: 'json' } });
```

The former syntax (`assert { type: 'json' }`) is supported as well. The attributes of an
[external](#import-maps-externals--shared-dependencies) are kept if the output is an ES module.

## Cache-busting file names (`--entry-names`)

Adds a content hash to emitted bundle names so they can be served with a
long-lived cache. References from the HTML entry (and between bundles) are
rewritten to the hashed names automatically.

```sh
npx netpack bundle src/index.html --entry-names [name]-[hash]
```

The template understands `[name]` and `[hash]`; the default is `[name]` (no
hash). The entry HTML document keeps its own name so it stays linkable.
Imported assets are content-hashed already, independently of this flag. The hash
reflects each bundle's own contents, so a change confined to a shared bundle
re-hashes that bundle but not the entries that import it.

## Public path (`--public-path`)

Prepends a base path or URL to every reference to an emitted file — bundle
chunks, assets, and the `script`/`link`/`img` targets in the HTML shell — so the
output can be served from a CDN or a sub-path instead of next to the document.

```sh
npx netpack bundle src/index.html --public-path https://cdn.example.com/app
```

With no public path (the default) references stay document-relative
(`./app.js`); with one they become `https://cdn.example.com/app/app.js`. It
applies across every output format. Only chunks that are loaded with `require` (in
CommonJS, and UMD in Node) are still looked up next to the bundle.

## Target (`--target`)

By default, the output has the syntax that the code was written in. With a target, all
syntax that is too new for it is replaced by older one that does the same:

```sh
npx netpack bundle src/index.html --target es2020
npx netpack bundle src/index.html --target chrome100,safari15 --target firefox100
```

A target is either a version of the language (`es2018` to `es2025`, or `esnext`) or an
engine with its version: `chrome`, `edge`, `firefox`, `safari`, `ios`, `node`, or `deno`.
If there are several, the output works in all of them. The oldest ones are those that know
ES2018: `chrome64`, `edge79`, `firefox57`, `safari12`, `ios12`, `node10`, and `deno1`.
`bundle`, `serve` and `analyze` accept the option, and it applies to packages as well.

| Syntax | Part of |
| --- | --- |
| Class fields, `#private` members, `static { }`, `#x in obj` | ES2022 |
| `??=`, `\|\|=`, `&&=`, `1_000` | ES2021 |
| `?.`, `??` | ES2020 |
| `catch { }`, U+2028 and U+2029 in strings | ES2019 |

A regular expression with newer syntax (e.g. `(?<=…)` or the flag `v`) becomes a call of
`new RegExp`. It still does not work where it is not supported, but only fails when it is
used, instead of making the whole file invalid.

What cannot be replaced is an error: `await` outside of a function, and BigInt literals
(`10n`).

Some things are left alone:

- **Functions and objects are not added.** `Array.prototype.at`, `structuredClone`,
  `Promise.any` and the like need a polyfill, e.g. from `core-js`.
- `import()` and `import.meta` depend on the [format](./output-formats.md) rather than on
  the target.
- Scripts that are written directly into a page are not processed. Move them to a file.
- CSS stays as it is.
- The `target` in the `tsconfig.json` does not have an influence on the output, apart from
  [how fields are defined](./react-and-jsx.md#decorators).

Private members become entries of a `WeakMap`, which is slower and larger than the real
ones. So do not choose an older target than necessary.

## Banner (`--banner`)

Places arbitrary text on the very first line of the entry JS bundle, followed by
a newline — typically a license/copyright header or a runtime pragma.

```sh
npx netpack bundle src/index.html --banner "// (c) 2026 Acme, Inc. — MIT"
```

The banner is emitted verbatim, so it is your responsibility to make it valid for
the position it lands in (a `//` or `/* … */` comment, a `"use client"`-style
directive, a shebang, …). It goes on top of every entry JS bundle; shared split
chunks are left untouched. An empty banner (the default) emits nothing. Source
maps stay accurate: mappings are shifted to account for the added lines. Both
`bundle` and `serve` accept the flag.

## Licenses (`--licenses`)

By default netpack collects the **legal comments** in your dependencies — the
`/*! … */`, `//! …`, `@license`, `@preserve` and `@copyright` blocks bundlers are
expected to preserve — and keeps the relevant ones in each bundle's head (after
any `--banner`). `--licenses` picks how that's handled:

| Value | Behaviour |
| --- | --- |
| `skip` (default) | Don't collect or emit any licenses. |
| `preamble` | Keep each module's legal comments at the top of the bundle it lands in, after the banner. |
| `json` | Write a `licenses.json` manifest (package name, version, license id, license text) to the output directory. |
| `spdx` | Write a `licenses.spdx` manifest in the SPDX tag-value format. |

```sh
npx netpack bundle src/index.html --licenses spdx
```

The `json`/`spdx` manifests list one entry per resolved dependency (deduplicated by
name+version). If a file with that name already exists in the output (for example
one copied from `public/`), a short suffix is added — `licenses-1a2b3c.json` — so
nothing is clobbered. The declared license comes from each package's
`package.json` `license` field; the license text, when present, from its `LICENSE`
file.

## Exports conditions (`--conditions`)

Adds custom [`exports`](./platforms.md#entry-point-selection) conditions on top
of the platform defaults, widening which conditional branches of a dependency's
`package.json` `exports` map are eligible.

```sh
npx netpack bundle src/index.html --conditions development --conditions browser
```

User conditions take priority over the platform's built-ins; `default` always
matches last.

## Externalizing packages (`--packages`)

`--packages external` keeps every bare (i.e. `node_modules`) import external
instead of bundling it — the standard way to build a library, or a Node app whose
dependencies are installed separately. Relative and absolute imports are still
bundled.

```sh
npx netpack bundle src/lib.ts --packages external --format esm
```

This is the bulk equivalent of listing every dependency with `--external`.

## Watch mode & HMR

`netpack serve` watches the filesystem and recompiles on every change with
no extra configuration — see
[Getting started](./getting-started.md#serve--dev-server-with-reloadhmr)
for how updates reach the browser (granular hot-swap vs. full reload), and
[React & JSX](./react-and-jsx.md#react-fast-refresh-in-the-dev-server) for
how React component state survives an edit when `react-refresh` is
installed.

For a build without a server, `netpack bundle --watch` rebuilds and rewrites the
output directory whenever a source file that took part in the build changes:

```sh
npx netpack bundle src/index.html --outdir dist --watch
```

It writes to disk (no dev server, no HMR) and runs until interrupted — handy when
another process serves `dist/`.

Files that only a style compiler knows, such as the partials of Sass or what LESS
imports, are watched, too. On Linux the number of watches is limited; if the
project exceeds it there is a message, and `fs.inotify.max_user_watches` has to be
increased.

## Bundle analyzer

Covered in full in [Bundle analyzer](./analyzer.md) — the interactive
graph explorer, the dependency vulnerability audit, and the optimization
recommendations that flag where your chunks could be split more efficiently.

## Build-time code generation

Covered in full in [Build-time code generation](./codegen.md) — a `.codegen`
file is executed as a small Node module at build time, and whatever it
returns becomes that module's JavaScript source.

## Import maps, externals & shared dependencies

Covered in full in [Import maps & externals](./importmaps-and-externals.md).

## Module Federation

Covered in full in [Module Federation](./module-federation.md).

## Native, npm-installable binary

netpack ships as a single Ahead-of-Time-compiled binary per platform
(Linux, macOS and Windows, each for x64 and ARM64, e.g. `@netpack/osx-arm64`), installed
through the `netpack` npm wrapper like any other JS build tool — no JIT
warmup, no separate runtime to install. This is also why the Node
dependency called out above (Sass/LESS/PostCSS/codegen) is opt-in rather
than a baseline requirement: it only spins up when you actually import
something that needs it.
