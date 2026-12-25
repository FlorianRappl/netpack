# Platforms

`--platform` tells netpack which runtime a bundle targets. Like esbuild's option
of the same name, it decides two things: which bare specifiers are **runtime
built-ins** (provided by the platform, so netpack keeps them external instead of
bundling a copy) and how a dependency's `package.json` entry point is chosen.

```sh
npx netpack bundle src/main.js --platform web    # default
npx netpack bundle src/server.js --platform node
npx netpack bundle src/main.ts --platform deno
```

| `--platform` | Built-ins kept external | `browser` field |
| --- | --- | --- |
| `web` (default) | none | used |
| `node` | `node:*` and Node core modules (`fs`, `path`, `http`, `crypto`, …, incl. subpaths like `fs/promises`) | ignored |
| `deno` | `node:*`, `npm:*`, `jsr:*` | ignored |

## Built-ins stay external

A built-in for the target platform is left as a bare import — it is never bundled,
because the runtime supplies it:

```js
// in (built with --platform node):
import { readFile } from 'node:fs/promises';
import path from 'path';

// out (esm): the imports are hoisted, bare core names get the `node:` scheme
import { readFile } from "node:fs/promises";
import path from "node:path";
```

Under `--platform node`, both the `node:` scheme and the classic bare names (`fs`,
`path`, `crypto`, `test`, …) — including subpaths such as `fs/promises` — are
recognised. A bare core name is emitted under the canonical `node:` scheme
(`path` → `node:path`); an already-prefixed specifier is left as-is (never
`node:node:`).

A bare name is resolved **locally first**, so an installed package that shares a
core module's name wins — `import 'test'` picks up your `node_modules/test` if it
exists, and only falls back to `node:test` when nothing resolves. (This differs
slightly from Node, where the core module always wins; it lets you deliberately
shadow a built-in.) A file next to the importing one needs a `./` as everywhere
else: `import 'stream'` never refers to a neighboring `stream.js`.

Under `--platform deno`, Deno's URL-like schemes (`node:`, `npm:`, `jsr:`) are kept
external for the Deno runtime to resolve.

Under `--platform web` (the default) nothing is treated as a built-in: everything
resolves through `node_modules` (or an [import map / external](./importmaps-and-externals.md)),
so importing a Node core module on the web is a resolution error rather than a
silent external — which is what you want when shipping to a browser.

This composes with the output [format](./output-formats.md): the external is wired
up the format's way, e.g. a real `import` in ESM, a `require("node:fs/promises")`
in CommonJS, and so on.

## Entry-point selection

When a dependency declares an [`exports`](https://nodejs.org/api/packages.html#package-entry-points)
field, that field is authoritative: only the subpaths it lists are importable,
and the legacy `browser` / `module` / `main` fields are ignored. netpack resolves
`exports` following Node's algorithm — subpath maps (`"."`, `"./feature"`),
`"*"` wildcard patterns, fallback arrays, and `null` blocking — selecting a
target from the active conditions, which vary by platform:

- **`web`** — `import`, `module`, `browser`, `default`.
- **`node`** — `import`, `module`, `node`, `default`.
- **`deno`** — `import`, `module`, `deno`, `node`, `default`.

netpack is ESM-first, so `import` / `module` lead: a dual package resolves to its
ESM entry (better tree-shaking). Only a `require('pkg')` uses the `require`
condition in place of `import`, as in Node. The caller counts on what the CommonJS
file exports, e.g. a function, where the ESM one has a `default`.

Packages **without** an `exports` field fall back to top-level field selection,
which the platform also governs:

- **`web`** prefers `browser`, then `module`, then `main` — so a package that
  ships a browser-specific build is used on the web.
- **`node` / `deno`** ignore `browser` and prefer `module`, then `main` — so the
  same package resolves to its Node/universal build instead.

Here, too, a `require('pkg')` gets `main` instead of `module`. If the package is
imported elsewhere in the project, all of them use `main`, so that there is only one
instance of it.

## Files and folders

A path refers to the first match of

1. the file itself,
2. the file with one of the known extensions (`.js`, `.ts`, `.tsx`, …, `.json`),
3. the `package.json` in the folder with that name, and
4. the `index` file in that folder.

A path that ends with `/`, `.` or `..` always is a folder. In TypeScript projects
the name of the output works as well: `./util.js` finds `util.ts` if there is no
such `util.js` (likewise `.jsx` → `.tsx`, `.mjs` → `.mts`, `.cjs` → `.cts`).

A package can refer to its own files via its name (if it has `exports`) or via the
`#names` in the [`imports` field](https://nodejs.org/api/packages.html#subpath-imports)
of its `package.json`.

### Linked packages

A package that is only linked in `node_modules` is identified by its actual location,
as in Node. This is what the layout of pnpm relies on, where the dependencies of a package
are found next to that location. The package is bundled once, however many links lead
to it.

The packages of a workspace are linked as well. They are treated like the code of the
project, including the closest `tsconfig.json`, and `serve` and `bundle --watch` also notice
changes in there.

## The `browser` object-map (web)

Besides the string form above (a whole-package browser entry), the `browser` field
can be an **object** that swaps individual modules out for browser-friendly ones,
or disables them entirely. On `--platform web` netpack applies it to the bare
specifiers imported from within the declaring package:

```json
{
  "browser": {
    "node-only-dep": "./browser-shim.js",
    "fs": false
  }
}
```

A string value **remaps** the specifier (a `./…` value resolves against the
package that declares the map); `false` **stubs** it with an empty module — a
default import then resolves to an empty object and named imports are `undefined`.
Both **bare-specifier** keys (`"fs"`, `"some-dep"`) and **relative-file** keys
(`"./node.js": "./browser.js"`, matched extension-insensitively) are supported. On
`node` / `deno` the map is ignored, so the same package keeps its Node
implementation.

## Node built-ins in the browser (polyfills)

netpack does **not** auto-polyfill Node built-ins for the browser: on `web`,
importing `fs`, `crypto`, `stream`, and friends is a resolution error by design,
so you don't ship a surprise shim. When you do want a browser implementation,
point the specifier at one yourself with [`--alias`](./importmaps-and-externals.md):

```sh
npx netpack bundle src/main.js --alias buffer=buffer/ --alias process=process/browser
```

A dependency can do the same automatically for its own imports through the
`browser` object-map above (e.g. `"crypto": "crypto-browserify"`).

### Bundled shims

netpack ships small, dependency-free shims for common built-ins, and a preset that wires
them up:

```sh
npx netpack bundle src/main.js --preset netpack/node-polyfills
```

That aliases each of these builtins (and their `node:` forms) to the shim. Only what is
imported somewhere ends up in the bundle.

| Module | What is covered |
|---|---|
| `buffer` | `Buffer` with all encodings, searching, and reading and writing of numbers. No `transcode`. |
| `events` | `EventEmitter` and `once`. No `on` (the async iterator) and no warnings about leaks. |
| `path` | Everything, with the semantics of POSIX. |
| `process` | What libraries look for when they are loaded, and `nextTick`. The `env` is empty. |
| `querystring` | `parse`, `stringify`, `escape`, `unescape`. |
| `util` | `inspect`, `format`, `promisify`, `callbackify`, `inherits`, `deprecate`, `isDeepStrictEqual`, `types`, and the old `is…` functions. The line breaks of `inspect` may be different. |

The global variables `Buffer`, `process` and `global` are available as well.

`stream` and `crypto` are not part of it, as they would be larger than most applications.
There are established packages for them, which work together with the preset:

```sh
npm i -D stream-browserify crypto-browserify
```

```jsonc
// netpack.json
{
  "presets": ["netpack/node-polyfills"],
  "alias": {
    "stream": "stream-browserify",
    "crypto": "crypto-browserify",
    // The own aliases replace those of the preset, so repeat what is needed.
    "buffer": "netpack/browser/buffer.cjs",
    "events": "netpack/browser/events.cjs",
    "util": "netpack/browser/util.cjs",
    "process": "netpack/browser/process.cjs"
  }
}
```

For new code there is no need for `crypto`, as browsers have `crypto.subtle` and
`crypto.getRandomValues`.

You can also alias one directly, e.g. `--alias path=netpack/browser/path.cjs`. For built-ins
netpack doesn't shim (`fs`, …), alias to an npm polyfill as above.

### Global variables

`--provide <name>=<module>` takes a global variable from a module, in every file that uses
it without declaring it. Add `#` and the name of an export if it is not the module as a
whole:

```sh
npx netpack bundle src/main.js --provide Buffer=buffer#Buffer --provide $=jquery
```

`__dirname` and `__filename` — the CommonJS path globals a browser doesn't have —
are defined per module on `web` when a module references them, using the module's
path under a root-relative virtual scheme (`/src/util.js`, dir `/src`). This keeps
a package that reads them from throwing a `ReferenceError`; the paths are virtual,
not real filesystem locations. On `node` / `deno` they're left to the runtime.

## Not covered yet

- **`development` / `production` conditions.** The active condition set is
  platform-derived; netpack does not yet toggle `development` / `production`
  `exports` conditions from the build mode.
- **Platform globals / defines.** A platform does not (yet) inject or gate
  runtime globals (for example service-worker or `Deno.*` APIs) beyond the
  built-in resolution described here; netpack does not type-check, so these are
  left to the runtime.
