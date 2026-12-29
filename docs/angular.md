# Angular components

Angular components are ordinary TypeScript files, which may refer to an HTML file for the
template and to stylesheets. netpack recognizes these files and turns them into code that
Angular's **JIT compiler** can use, i.e. the templates are compiled in the browser when the
application starts. Compiling them ahead of time (AoT) is [not supported](#limitations).

```sh
npm i @angular/core @angular/common @angular/platform-browser @angular/compiler
npm i -D @angular/compiler-cli typescript
```

```ts
// app.component.ts
import { Component } from '@angular/core';

@Component({
  selector: 'app-root',
  templateUrl: './app.component.html',
  styleUrl: './app.component.scss',
})
export class AppComponent {
  title = 'Hello';
}
```

```ts
// main.ts
import { bootstrapApplication } from '@angular/platform-browser';
import { AppComponent } from './app.component';

bootstrapApplication(AppComponent).catch((err) => console.error(err));
```

```html
<!-- index.html -->
<app-root></app-root>
<script type="module" src="./main.ts"></script>
```

```sh
netpack serve src/index.html
netpack bundle src/index.html --minify
```

In contrast to the Angular CLI the page has to contain the `<script>`. There is nothing to
configure: what counts is that a `.ts` file imports `@angular/core` and has decorators.

## How it works

1. **Transform.** The file is sent to the Node bridge, where `@angular/compiler-cli` applies
   the transformation that the Angular CLI uses for JIT, too. It keeps what is otherwise lost
   together with the types: the parameters of constructors (for dependency injection), and
   signal-based members such as `input()`, `model()`, `output()`, and `viewChild()`.
2. **Resources.** `templateUrl`, `styleUrl`, and `styleUrls` become imports. So a missing file
   is an error, and changing one leads to a rebuild.
3. **Bundle.** netpack removes the types, lowers the decorators, and bundles the result like
   any other module. A `loadComponent` or `loadChildren` with `import()` gets a file of its own.
4. **Compiler.** `@angular/compiler` is loaded before `@angular/core`, without being imported
   anywhere in your code. Libraries from npm need it as well.

Each file is transformed on its own and types are **not checked**. Run `ngc --noEmit` for that,
which also knows the templates.

## Styles

The stylesheets of components are processed like all others: Sass, LESS, and PostCSS are
available if the package (e.g. `sass`) is a dependency of the project, and files behind `url()`
are added to the output. See [Styling & assets](./styling-and-assets.md). The view encapsulation
is up to Angular and works as usual.

The Angular CLI brings its own Sass, so in an existing project you may have to add it:

```sh
npm i -D sass
```

Inline styles (`styles`) are not processed, i.e. they have to be CSS.

## TypeScript

Decorators are always those of TypeScript in these files, even without `experimentalDecorators`
in the `tsconfig.json`. If there is neither `useDefineForClassFields` nor a `target`, fields are
assigned after the parameter properties, so that they can use them:

```ts
export class UserComponent {
  user = this.service.getUser();

  constructor(private service: UserService) {}
}
```

An interface does not exist at runtime. As usual with Angular a parameter of such a type needs
an `@Inject(TOKEN)`.

## Production mode

`bundle` defines `ngDevMode` as `false`, which leaves out the checks and messages that Angular
has for development. To have them nevertheless use `--define ngDevMode=true`.

## Zone.js

Since Angular 21 applications do not use `zone.js` by default. If yours does, import it at the
top of the entry point:

```ts
import 'zone.js';
```

`zone.js` cannot see what happens after an `await`, unless `async` functions are converted for
older browsers. The Angular CLI does that, while netpack leaves them as they are. So use signals,
or call `markForCheck()`, if something changes afterwards.

## Limitations

- **No AoT.** The compiler is a part of the application, which makes it considerably larger and
  slower to start. Mistakes in a template are only noticed in the browser. As the compiler creates
  functions from text, a content security policy has to allow `unsafe-eval`.
- **No `angular.json`.** Polyfills, global styles, and assets have to be referenced by the page or
  the entry point, or be in the [`public` folder](./images-and-assets.md). There
  is nothing like `fileReplacements`, but values can be set with `--define` or
  [`.env` files](./other-features.md).
- **Constant locations.** `templateUrl` and `styleUrls` have to be plain strings within
  the decorator.
- **`@defer`** delays rendering, but the components are not loaded separately.
- **Reload instead of hot reload.** `serve` loads the page again after each change.
- **Server-side rendering**, hydration, i18n, and the service worker of Angular are not supported.
- **Angular 17 or later.** Tested with 17, 19, 21, and 22. Mind that each version requires certain
  versions of TypeScript and Node.js.
