# Workers & `new URL()`

A file that is not imported, but needed by its location, is referred to with
`new URL(…, import.meta.url)`. netpack recognizes this pattern, adds the file to the
output, and replaces the name by the one it has there:

```js
const image = new URL('./logo.png', import.meta.url);

fetch(new URL('./data.json', import.meta.url));
```

- The name has to be a constant (`'./a.png'`, `` `./a.png` ``) that is relative to the
  file. Everything else — a variable, `/a.png`, `https://…` — stays as it is.
- A file that does not exist leads to a warning, and the URL is left alone.
- `.html` and `.css` files are processed like any other entry point; scripts get a bundle
  of their own (see below); everything else is copied under a hashed name. Images support
  the usual [variants](./images-and-assets.md#image-variants) (`./logo.png?w=100`).

## Workers

```js
const worker = new Worker(new URL('./worker.js', import.meta.url));
```

The same goes for `new SharedWorker(…)`, `navigator.serviceWorker.register(…)`,
`….addModule(…)` (worklets), and `Worker` of Node's `worker_threads`. The script can be
written in TypeScript and import whatever it wants.

The bundle of such a script works on its own: it contains all of its modules, including
those it loads by `import()`, and does not share anything with the page. A module that
is used by both exists twice, as it does without a bundler.

On the web it is a classic script, unless it is started with `{ type: 'module' }` (which
is always the case for a worklet) or requires a module, e.g. because of a top-level
`await` or an external dependency. In the latter case, `type: 'module'` has to be set.

Only the pattern above is recognized: with `new Worker('./worker.js')` the path is
relative to the *page*, so there is nothing to bundle. Under `serve` a change in a worker
reloads the page.
