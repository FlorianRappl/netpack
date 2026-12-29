# Overview

Usage docs for netpack, in addition to the feature overview in the
[project README](../README.md).

## General

- **[Getting started](./getting-started.md)** — install, entry points, and
  the `bundle` / `serve` / `analyze` commands.
- **[Configuration & presets](./configuration.md)** — shareable JSONC config
  files, composing presets (`extends`-style), and option precedence.
- **[Hooks](./hooks.md)** — preset-registered JavaScript modules that tap the
  build lifecycle (post-transformation, asset rewriting, and more).
- **[Programmatic use](./programmatic-api.md)** — drive the bundler from a
  Node.js program with the typed `netpack` object (and low-level `run`).

## Frameworks

- **[React & JSX](./react-and-jsx.md)** — the default `React.createElement`
  factory, the automatic runtime, retargeting it project-wide or per file,
  decorators, and React Fast Refresh in the dev server.
- **[Solid components](./solid.md)** — `.jsx`/`.tsx` compiled with Solid's
  `babel-preset-solid` transform over the Node bridge (auto-detected when
  `solid-js` is a dependency), server-side rendering, hydration, and hot reload.
- **[Vue single-file components](./vue.md)** — native `.vue` compilation:
  `<script setup>` and its macros, build-time template precompilation, scoped
  styles, and the runtime-compiler fallback.
- **[Astro sites and components](./astro.md)** — static sites from a directory such
  as `src/pages`: routes, scoped styles, islands, images, Markdown, and content
  collections, or single `.astro` components as functions, and what is not supported.
- **[Svelte components](./svelte.md)** — `.svelte` compilation via the Svelte
  compiler over the Node bridge (requires `svelte` installed): TypeScript,
  preprocessors, server-side rendering, and hot reload, with runtime
  style injection.
- **[Angular components](./angular.md)** — components with external templates and
  stylesheets for Angular's JIT compiler, by means of `@angular/compiler-cli` over the
  Node bridge, and what is not supported (AoT, `angular.json`).

## Use cases

- **[Module Federation](./module-federation.md)** — exposing and consuming
  federated modules via a `federation.json` entry point.
- **[Native Federation](./native-federation.md)** — the same `federation.json`
  with `"kind": "native"`, emitting a plain-ESM remote whose shared deps are
  wired up through an import map.
- **[Styling & assets](./styling-and-assets.md)** — CSS, CSS Modules, and
  Sass/LESS/PostCSS (incl. Tailwind).
- **[Images & assets](./images-and-assets.md)** — importing images and other
  files, the SkiaSharp-based optimization pass, on-demand resized/re-encoded
  image variants, content hashing, and the `public/` folder.
- **[Workers & `new URL()`](./workers.md)** — bundling workers and referring to
  files by their location.

## Advanced

- **[Platforms](./platforms.md)** — targeting web, Node or Deno with
  `--platform`: which modules stay external as runtime built-ins and how entry
  points are chosen.
- **[Output formats](./output-formats.md)** — emitting ESM (default),
  CommonJS, UMD or SystemJS with `--format`, their trade-offs, and why ESM is
  the best choice.
- **[Import maps & externals](./importmaps-and-externals.md)** — leaving a
  dependency out of the bundle with `--external`, or having netpack build
  and wire it up itself with `--shared`.
- **[Build-time code generation](./codegen.md)** — `.codegen` files: the
  loader context, async support, and the current watch-mode limitations.
- **[Bundle analyzer](./analyzer.md)** — the interactive graph explorer, the
  dependency vulnerability audit, and the optimization recommendations that flag
  where your chunks could be split more efficiently.
- **[Other features](./other-features.md)** — output formats, tree shaking,
  source maps, minification, `--define`/`--alias`/`--loader`, banners, licenses,
  and more.

## .NET

- **[Using netpack from .NET](./dotnet-libraries.md)** — overview of the two
  NuGet packages and when to reach for each.
- **[NetPack.Core](./netpack-core.md)** — the bundler engine as a managed
  library: bundle programmatically, or use the TypeScript/JSX parser/printer.
- **[NetPack.Build](./netpack-build.md)** — MSBuild integration: bundle into
  `wwwroot` on `dotnet build`, with cross-platform image processing.

This content is written to also serve as the source material for the
project's docs site (`www/docs`) — it's kept as plain, self-contained
Markdown for that reason. The site groups these same docs into the same
sections in its sidebar (see `www/docs/src/lib/docs.ts`).
