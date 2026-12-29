# Svelte components

Svelte's value is its **compiler** — a `.svelte` file is turned into a small,
imperative JavaScript component ahead of time. That compiler is written in
JavaScript and ships with Svelte itself, so rather than reimplement it, netpack
drives the real thing over the same Node bridge it uses for Sass, LESS and
PostCSS.

```sh
npm i -D svelte
```

```js
// main.js
import App from './App.svelte';
new App({ target: document.getElementById('app') });   // Svelte 4
// (Svelte 5: import { mount } from 'svelte'; mount(App, { target }))
```

Svelte 4 and Svelte 5 are both supported. netpack reads the version of the installed
package and picks the matching options.

## How it works

When netpack encounters a `.svelte` file it sends the source to the Node bridge,
which calls `svelte/compiler`'s `compile()` and returns the generated ES module.
That module is then parsed and bundled like any other JavaScript:

1. **Preprocess.** If there is a `svelte.config.js` its [preprocessors](#preprocessors)
   are applied.
2. **Types.** [TypeScript](#typescript) is turned into JavaScript by netpack itself.
3. **Compile.** The Node side `require('svelte/compiler')` and compiles the
   component for the browser, or [for the server](#rendering-on-the-server).
4. **Styles.** Each component's `<style>` is added to the document at runtime by the
   component itself — no separate CSS file to wire up, unless you
   [ask for one](#styles).
5. **Runtime.** The generated module imports Svelte's runtime (e.g.
   `svelte/internal/client`). Those imports resolve from your `node_modules` and
   are bundled normally, so Svelte's runtime is included just like any other
   dependency (and shared across all components).
6. **Bundle.** The emitted module (`export default Component`) flows through the
   normal pipeline — tree-shaking, minification, output formats, and so on.

With Svelte 5 the modules `*.svelte.js` and `*.svelte.ts` are compiled, too, so that
they can use runes:

```ts
// counter.svelte.ts
export const counter: { value: number } = $state({ value: 0 });
```

Unlike Vue or Astro (which netpack compiles natively), Svelte has no separate compiler
to reimplement — the compiler *is* the framework.

## TypeScript

`<script lang="ts">` works without a preprocessor and with both versions, including what
needs to be converted instead of just removed, such as enums and parameter properties:

```svelte
<script lang="ts">
  import Item, { type Entry } from './Item.svelte';

  enum Size { Small, Large }

  export let entries: Entry[];
  let size: Size = Size.Small;
</script>
```

As a component's markup may use what the script imports, an import is only dropped if it is
marked with `type`. This is what `verbatimModuleSyntax` in the `tsconfig.json` is about, which
Svelte recommends. Types are removed but not checked; use `svelte-check` for that.

Types in the markup, e.g. `{(value as string).length}`, need Svelte 5.

## Preprocessors

The `svelte.config.js` next to the `package.json` of your project is used for all
components (the extensions `.mjs`, `.cjs` and, if your version of Node.js can load it, `.ts`
work as well):

```js
// svelte.config.js
import { sveltePreprocess } from 'svelte-preprocess';

export default {
  preprocess: sveltePreprocess(),
  compilerOptions: { runes: true },
};
```

- **`preprocess`** — one or several preprocessors, e.g. to have `<style lang="scss">`. The
  files they report as dependencies are watched.
- **`compilerOptions`** — passed to the compiler. What depends on the build (`generate`,
  `hmr`, `filename`, and `name`) is decided by netpack.

All other settings, such as those of SvelteKit, have no effect. `<style lang="scss">` without
a preprocessor is not converted.

## Rendering on the server

With `--platform node` (or `deno`) the components are compiled to functions that yield HTML:

```js
// server.js, for Svelte 5
import { render } from 'svelte/server';
import App from './App.svelte';

const { head, body } = render(App, { props: { name: 'netpack' } });
```

```js
// server.js, for Svelte 4
import App from './App.svelte';

const { head, html, css } = App.render({ name: 'netpack' });
```

```sh
netpack bundle src/server.js --platform node --outdir dist/server
netpack bundle src/index.html --outdir dist/client
```

In the browser `hydrate(App, { target, props })` of Svelte 5 takes over that markup. For
Svelte 4 this is `new App({ target, props, hydrate: true })`, which requires
`compilerOptions: { hydratable: true }` in the `svelte.config.js`.

## Hot reload

`netpack serve` replaces a component that you edit without loading the page again:

- **Svelte 5** has this built in.
- **Svelte 4** needs another package: `npm i -D svelte-hmr`. Without it the page is reloaded.

All instances of the component are created anew, i.e. their local state is lost. The state of
all other components stays. Custom elements cannot be replaced, so for these the page is
reloaded, and the same applies to an edit that no component can handle.

## Styles

By default the styles are part of the script. Choose one of the other modes of
[`--css`](./styling-and-assets.md#css-output---css) to treat them like an imported
stylesheet:

```sh
netpack bundle src/index.html --css link
```

This way they end up in the stylesheet of the script (`main.js` → `main.css`) together with
all others, and files that they refer to with `url()` are added to the output.

## Requirements & limitations

- **`svelte` must be installed** and resolvable from the project, as the compilation is a Node
  round-trip.
- **References in styles.** Without `--css` the styles are text within the script, so a
  relative `url()` in there is left as it is.
- **Several configurations.** Only the configuration of the project is used, also for the
  components of installed packages.
