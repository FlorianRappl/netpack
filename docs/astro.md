# Astro sites and components

netpack knows two ways of using `.astro` files. The entry point decides which one it is:

| Entry point | Result |
| --- | --- |
| a directory with an `index.astro`, by convention `src/pages` | A **static site**: every page is rendered at build time and ends up as an HTML file. |
| anything else, e.g. an HTML file or a script that imports a component | A **function** that provides HTML. |

```sh
npx netpack bundle src/pages    # creates dist/index.html, dist/about/index.html, ...
npx netpack serve src/pages     # the same as a dev server
```

A directory called `pages` is also a site if only one of its subdirectories has components.
If you name a single file (`src/pages/index.astro`), you get the function.

The components are compiled natively. To render the pages of a site netpack runs them with
Node.js, which therefore has to be installed. The package `astro` is not needed.

## Static sites

### Pages

The files in the directory are the routes, just like in Astro:

| File | Output |
| --- | --- |
| `index.astro` | `index.html` |
| `about.astro`, `about.md`, `about.html` | `about/index.html` |
| `404.astro` | `404.html` |
| `blog/[slug].astro`, `[...path].astro` | a file for each entry of `getStaticPaths` |
| `feed.xml.js`, `data.json.ts` | `feed.xml`, `data.json`: what the exported `GET` responds |
| `_draft.astro`, `_parts/a.astro` | nothing, because of the underscore |

`getStaticPaths` may use `paginate`. What is in the directory `public` next to the
`package.json` is copied.

### Configuration

An `astro.config.mjs` (or `.js`, `.ts`, `.mts`, ...) next to the `package.json` is used. These options
have an effect: `site`, `base`, `trailingSlash`, `redirects`, `publicDir`, `compressHTML`,
`build.format`, `markdown`, and the `locales` of `i18n`. There is a warning for all other options
that would change the result. The output directory comes from `--outdir`.

All assets are referred to by the `base`, unless there is a `--public-path`.

### Styles and scripts

- The styles of all components of a page, and the stylesheets they import, become a single
  file. It is shared by pages that need the same. With `--css style` it is part of the page.
- `<style>` is limited to its component. `is:global`, `:global()`, `define:vars`, and `lang`
  (`scss`, `sass`, `less`) are supported.
- `<script>` is bundled, may be TypeScript, and is part of a page only once. With `is:inline`
  both elements stay as they are.

### Islands

Components of React, Preact, Vue, Svelte, and Solid can be used in a page. Without a directive
they only provide their HTML. With one of them they also become interactive in the browser:

```astro
---
import Counter from "../components/Counter.tsx";
---
<Counter start={5} client:visible />
```

| Directive | Loads the component |
| --- | --- |
| `client:load` | immediately |
| `client:idle` | as soon as the browser has nothing else to do |
| `client:visible` | when it gets visible, optionally with `{{ rootMargin: "200px" }}` |
| `client:media="(min-width: 600px)"` | when the media query matches |
| `client:only="react"` | immediately, and without any HTML in the page |

The integrations of these frameworks (`@astrojs/react`, ...) are not needed. It is enough that
the framework is installed; for Preact this includes `preact-render-to-string`. As usual, only one
of the frameworks with JSX can be used in a project.

Properties may be everything that Astro accepts, including `Date`, `Map`, `Set`, `URL`, and
`BigInt`. A function is an error. Children and named slots are passed as well.

### Images

An imported image has the properties `src`, `width`, `height`, and `format`. `Image`, `Picture`,
and `getImage` of `astro:assets` resize and convert it to WebP, PNG, or JPEG. For other
formats, such as AVIF, there is a warning. Images of other servers are not changed.

### Markdown and content collections

Markdown files can be pages, with an optional `layout`, or imported (`Content`, `frontmatter`,
`getHeadings`). One of these packages has to be installed: `@astrojs/markdown-remark` (the one of
Astro, which is also used if `astro` is installed), `marked`, or `markdown-it`. Only the first one
considers the option `markdown` and highlights code.

`astro:content` provides the collections of a `src/content.config.ts` or `src/content/config.ts`,
with the loaders `glob` and `file`, your own ones, or as directories in `src/content`. Entries are
checked if the collection has a schema, which requires the package `zod` (or `astro`).

### Development

`serve` shows the pages by their path, below the `base`, and reloads them if one of their sources
has changed. This includes the configuration, the content, and new pages. A path without a page
leads to `404.html`.

`preview` finds the pages of a site, too. It always serves the directory at `/`, so with a `base`
the links do not fit.

### What is not supported

netpack creates static files. What requires a server, or is part of Astro's own tooling, is not
available. You always get to know if something of a project is affected:

| Leads to an error | Leads to a warning, and is ignored |
| --- | --- |
| MDX | `prerender = false`: the page is left out |
| other modules of Astro, e.g. `astro:actions` or `astro:env` | `output: "server"`, adapters, middleware, cookies |
| `Astro.clientAddress`, `Astro.rewrite`, `Astro.callAction` | view transitions (`astro:transitions`, `transition:*`) |
| live collections | `server:defer`: the component is part of the page |
| | integrations other than those of the frameworks above, and Vite plugins |
| | the routing of `i18n` |

## Components as functions

Without a site, a component is a module with an asynchronous function:

```js
import Card from "./Card.astro";

const html = String(await Card({ title: "Hello" }, { default: "<p>Content</p>" }));
```

The first argument has the properties, the second one the slots. This is useful to create HTML in a
script of your own, e.g. on a server (`--platform node`).

The styles of the components are in front of the HTML, once for each call. There are no pages, so
`<script>` and the `client:*` directives have no effect, which leads to a warning. Use
`is:inline` to keep a script. Components of other frameworks are only possible in a site.

## The syntax

Both ways support the same syntax. The part between the `---` lines is TypeScript that runs each time
the component is rendered. Its imports and exports belong to the module.

```astro
---
import Layout from "./Layout.astro";

interface Props {
  title: string;
}

const { title } = Astro.props;
const posts = await getPosts();
---

<Layout title={title}>
  <h1 class:list={["title", { empty: !posts.length }]}>{title}</h1>
  {posts.map((post) => <a href={post.url}>{post.name}</a>)}
  <p slot="footer">{posts.length} posts</p>
</Layout>
```

- It is HTML: `<img>` and `<br>` do not have to be closed, attributes keep their names, and
  comments are part of the output.
- Values are escaped, unless they are given by `set:html`. There is also `set:text`.
- `null`, `undefined`, and `false` are not shown.
- `<slot />`, `<slot name="footer">` with a default content, and slots that are passed on.
- `<Fragment>`, `is:raw`, and names of elements that are only known at runtime (`const Tag = "h1"`).
- `Astro.props`, `Astro.slots`, and `Astro.self`; within a site also `Astro.url`, `Astro.site`,
  `Astro.params`, `Astro.request`, `Astro.redirect`, `Astro.currentLocale`, and `Astro.glob`.
