# Solid components

Solid's JSX is not a `createElement`-style factory call like React or Preact —
it's a whole compile-time transform (`dom-expressions`) that turns markup into
fine-grained DOM operations and reactive updates. That transform ships as the
official `babel-preset-solid`, so rather than reimplement it, netpack drives the
real thing over the same Node bridge it uses for Sass, LESS, PostCSS and Svelte.

```sh
npm i solid-js
npm i -D @babel/core babel-preset-solid
```

```jsx
// App.jsx
import { createSignal } from 'solid-js';

export default function App() {
  const [count, setCount] = createSignal(0);
  return <button onClick={() => setCount(count() + 1)}>{count()}</button>;
}
```

```js
// main.jsx
import { render } from 'solid-js/web';
import App from './App';

render(() => <App />, document.getElementById('app'));
```

## How it works

netpack decides a project is a Solid project when `solid-js` is a dependency and
`react` is not. In that mode, every `.jsx`/`.tsx` file is sent to the Node bridge
before parsing:

1. **Compile.** The Node side runs `@babel/core` with `babel-preset-solid`
   (plus `@babel/preset-typescript` for `.tsx`, to parse and strip the types).
   The JSX becomes Solid's template/`insert`/`effect`/`createComponent` output —
   plain JavaScript with no JSX left.
2. **Runtime.** That output imports Solid's runtime from `solid-js` /
   `solid-js/web`. Those imports resolve from your `node_modules` and are bundled
   normally, so the runtime is shared across all components.
3. **Bundle.** The compiled module flows through the normal pipeline — resolution,
   tree-shaking, minification, output formats, source maps, and so on — like any
   other JavaScript module.

Because netpack's own `createElement` JSX lowering never runs in Solid mode, there
is no `React`/`Preact` auto-import and no factory retargeting; the whole JSX story
is handed to Solid's compiler.

## Solid next to React

JSX does not tell whether it is meant for Solid or React. If both are installed React wins,
unless you name the files that belong to Solid in a [preset](./configuration.md#frameworks):

```jsonc
// netpack.json
{
  "frameworks": {
    "solid": { "include": "src/solid/" }
  }
}
```

The JSX in this folder is compiled by Solid, and the one in all other folders is for React (or
Preact). This also works for `serve`, where each of them takes care of its own components.
`"solid": false` is the opposite, i.e. Solid does not get any file.

- JSX in packages always belongs to Solid then, since React libraries come without any.
- It is not possible for the pages of an [Astro](./astro.md) site.

## Rendering on the server

With `--platform node` (or `deno`) the components are compiled to code that yields HTML,
and `solid-js/web` is the one for the server:

```jsx
// server.jsx
import { renderToString } from 'solid-js/web';
import App from './App';

export const render = () => renderToString(() => <App />);
```

```sh
netpack bundle src/server.jsx --platform node --outdir dist/server
```

`renderToStringAsync` and `renderToStream` work as well.

## Hydration (`--hydratable`)

To let the browser take over the markup from the server instead of creating it again, both
builds need the option `--hydratable`. It is available for `bundle`, `serve`, and `analyze`,
as well as in a [preset](./configuration.md) (`"hydratable": true`).

```sh
netpack bundle src/server.jsx --platform node --hydratable --outdir dist/server
netpack bundle src/client.jsx --hydratable --outdir dist/client
```

```jsx
// server.jsx
import { generateHydrationScript, renderToString } from 'solid-js/web';
import App from './App';

export const render = () => `<!doctype html>
<html>
  <head>${generateHydrationScript()}</head>
  <body>
    <div id="app">${renderToString(() => <App />)}</div>
    <script type="module" src="/client.js"></script>
  </body>
</html>`;
```

```jsx
// client.jsx
import { hydrate } from 'solid-js/web';
import App from './App';

hydrate(() => <App />, document.getElementById('app'));
```

Both sides have to render the same components, otherwise Solid does not find the elements it
is looking for.

## Hot reload

Install `solid-refresh` to have `netpack serve` replace the components you edit without
loading the page again:

```sh
npm i -D solid-refresh
```

If only the markup of a component changed its state is kept. With another change it starts
from scratch, while the state of all other components stays. The page is still reloaded if a
component is removed or renamed, and for every edit if the package is not installed.

## Packages with components

Libraries for Solid usually provide their components as JSX, by means of the condition `solid`
in the `exports` of their `package.json`. netpack prefers these files, since only then the
components are compiled for the same target as yours. In addition `serve` uses the condition
`development`, i.e. the build of Solid with warnings and what `solid-refresh` needs.

## Requirements & limitations

- **`@babel/core` and `babel-preset-solid` must be installed** and resolvable from
  the project (`@babel/preset-typescript` too, if you use `.tsx`). Like Svelte,
  this is a Node round-trip — the compiler *is* the framework.
- **Detection is by dependency.** Solid mode turns on when `solid-js` is present
  and `react` is not. If a project needs both, it has to say
  [which files belong to Solid](#solid-next-to-react).
- **Applies to `.jsx`/`.tsx`.** Only these extensions are routed through the Solid
  transform; plain `.js`/`.ts` files are bundled as-is.
- **Solid 1.** Solid 2 moved the runtime to another package and is not supported yet.
