# Vue single-file components

netpack compiles Vue single-file components (`.vue`) **natively** — there is no
Node round-trip through `@vue/compiler-sfc`. AngleSharp (already used for HTML)
splits the file into its top-level blocks, and a native compiler turns them into
a virtual JavaScript module. Templates are precompiled to render functions at
build time, so your app does **not** need a compiler-included Vue build.

Nothing to configure: importing a `.vue` file just works.

```js
// main.js
import { createApp } from 'vue';
import App from './App.vue';

createApp(App).mount('#app');
```

## The blocks

A `.vue` file is parsed into its top-level `<template>`, `<script>`,
`<script setup>` and `<style>` blocks (one template and script each; any number
of styles). Every block understands a `src` attribute, which loads its contents
from another file (resolved relative to the `.vue` file):

```html
<template src="./app.html" />
<script src="./app.js" />
<style src="./app.css" />
```

`<script>` (and `<script setup>`) may be written in TypeScript with `lang="ts"`;
the types are erased the same way `.ts` files are.

## The `<script>` block

A classic `<script>` block's `default` export becomes the component. netpack
rebinds it to a local so it can attach the template and styles, keeping every
other statement (imports, helpers) verbatim:

```html
<!-- in: -->
<script>
import { defineComponent } from 'vue';
export default defineComponent({ name: 'Hello' });
</script>
```

```js
// out (simplified):
import { defineComponent } from 'vue';
const __sfc_main = defineComponent({ name: 'Hello' });
__sfc_main.render = function (_ctx, _cache) { /* … */ };
export default __sfc_main;
```

## The `<script setup>` block

`<script setup>` is compiled to a `setup()` function. Imports are hoisted to
module scope, every top-level binding is returned so the template can see it,
and the compiler macros are expanded:

```html
<!-- in: -->
<script setup>
import { ref } from 'vue';
const props = defineProps({ msg: String });
const emit = defineEmits(['change']);
const count = ref(0);
function inc() { count.value++; emit('change'); }
</script>
```

```js
// out (simplified):
import { ref } from 'vue';
const __sfc_main = {
  props: { msg: String },
  emits: ['change'],
  setup(__props, __ctx) {
    const props = __props;
    const emit = __ctx.emit;
    const count = ref(0);
    function inc() { count.value++; emit('change'); }
    return { ref, props, emit, count, inc };
  }
};
export default __sfc_main;
```

The supported macros:

- **`defineProps(...)`** — hoisted to the `props` option; the call evaluates to `__props`. The props can also be [declared by a type](#type-only-props-and-events).
- **`withDefaults(defineProps(...), { … })`** — merged into `props` (via a tiny generated `__mergeDefaults` helper).
- **`defineEmits(...)`** — hoisted to the `emits` option; the call evaluates to the emit function.
- **`defineModel(...)`** — declares a prop together with its `update:` event, see [models](#models).
- **`defineSlots<…>()`** — evaluates to the slots.
- **`defineExpose({ … })`** — becomes `__ctx.expose({ … })`.
- **`defineOptions({ … })`** — spread into the component options.

They have to be used at the top level of `<script setup>`, either as a statement or as the
value of a variable. Anywhere else they are a build error, as they do not exist at runtime.

A classic `<script>` **alongside** `<script setup>` is allowed: its default
export contributes base options that the setup component is spread on top of
(`{ ...__sfc_base, setup() { … } }`).

### Type-only props and events

With `lang="ts"` a type is sufficient. netpack derives the declaration for the runtime
from it:

```html
<script setup lang="ts">
interface Props {
  title: string;
  size?: number;
  kind?: "a" | "b";
}

const props = withDefaults(defineProps<Props>(), { size: 10 });
const emit = defineEmits<{ change: [id: number] }>();
</script>
```

```js
// out (simplified):
props: __mergeDefaults({
  title: { type: String, required: true },
  size: { type: Number, required: false },
  kind: { type: String, required: false },
}, { size: 10 }),
emits: ["change"],
```

The type may be a literal, an interface (with `extends`), or an alias, including unions,
intersections, and `Partial`, `Required`, `Readonly`, `Pick`, and `Omit`. It has to be
**declared in the same file**, either in `<script setup>` or in the `<script>` next to it.
If the members are not known, e.g. because the type is imported, the build fails and tells
where. There are three ways out: move the type to the component, use the declaration for
the runtime (`defineProps({ … })`), or put `/* @vue-ignore */` in front of a type that
an interface extends, if its members are not meant to be props.

This is only about the type as a whole. The type of a single prop may be imported (or
anything else that netpack cannot follow). Vue does not check the value of such a prop.

### Models

```html
<script setup lang="ts">
const model = defineModel<string>({ required: true });
const [name, modifiers] = defineModel<string>("firstName", {
  default: "nobody",
  set: (value) => (modifiers.trim ? value.trim() : value),
});
</script>

<template>
  <input v-model="model" />
  <input v-model="name" />
</template>
```

The name has to be a string literal, and the options an object literal. Models need Vue
3.4 or later.

## Template precompilation

The `<template>` is compiled to a render function built from Vue's public
runtime helpers (`h`, `toDisplayString`, `renderList`, …), imported under
`_vue_*` aliases. Template expressions are rewritten so free identifiers resolve
against the render context — `count` becomes `_ctx.count`, while `v-for` items,
inline arrow parameters and JavaScript globals (`Math`, `JSON`, `true`, …) are
left alone.

```html
<!-- in: -->
<template>
  <p v-if="count">{{ label }}: {{ count }}</p>
  <button @click="inc">+</button>
  <li v-for="item in items" :key="item.id">{{ item.name }}</li>
</template>
```

```js
// out (simplified body of render):
_ctx.count
  ? _vue_h("p", null, _vue_toDisplayString(_ctx.label) + ": " + _vue_toDisplayString(_ctx.count))
  : _vue_createCommentVNode("v-if", true),
_vue_h("button", { onClick: _ctx.inc }, "+"),
_vue_h(_vue_Fragment, null, _vue_renderList(_ctx.items, (item) =>
  _vue_h("li", { key: item.id }, _vue_toDisplayString(item.name))))
```

Supported in the render compiler:

- Text interpolation `{{ … }}`.
- `v-bind` / `:attr` (incl. `.prop` / `.attr` / `.camel` modifiers), `v-on` / `@event` (incl. system/key/`.capture`/`.once`/`.passive` modifiers, e.g. `@click.stop.prevent`, `@keyup.enter`, `@scroll.passive`), and both with an object (`v-bind="attrs"`, `v-on="listeners"`).
- `v-if` / `v-else-if` / `v-else`, `v-for` (incl. destructuring, e.g. `v-for="({ id, name }, index) in items"`).
- `v-show`, `v-html`, `v-text`.
- `v-model` — native form controls (via the `vModel*` directives) and components (`modelValue` + `onUpdate:modelValue`), with `.lazy` / `.number` / `.trim` modifiers.
- Custom directives with argument and modifiers. In `<script setup>` a variable such as `vFocus` is available as `v-focus`.
- `key`, `ref`, static and dynamic attributes.
- Components, `<component :is="…">` (via `resolveDynamicComponent`), default and named slots, and `<slot>` outlets.

### Graceful fallback

Anything outside that subset makes netpack **fall back to Vue's runtime
compiler** for that component. The compiler (`vue/dist/vue.esm-bundler.js`) is only
added to the bundle if there is such a component, and shares the runtime with the
others. It evaluates code, which a strict content security policy does not allow.
Constructs that currently fall back: `v-memo`, directives with a dynamic argument
(`v-tip:[side]`), and event handlers with several statements.

If Vue is not part of the bundle, e.g. since it is an external, the component gets
the raw template string as `.template`. Make sure to provide a build of Vue that
includes the compiler in this case.

### Component resolution

Component tags are resolved with `resolveComponent`, matching Vue's own runtime
semantics (it looks up the `components` option and globally registered
components, camelizing/capitalizing as needed). For `<script setup>`, imported
components used by the template are **auto-registered** into a `components`
option so `resolveComponent` finds them.

Because the template is parsed as HTML, tag names are lowercased — so **use
kebab-case for child components** in templates (`<my-widget>`, not
`<MyWidget>`). `resolveComponent("my-widget")` still resolves a component
imported/registered as `MyWidget`. For the same reason they need a **closing tag**:
`<my-widget />` would contain everything that follows it.

## The `<style>` blocks

Each `<style>` block's CSS is injected at runtime via a `<style>` element.

- **`scoped`** — netpack computes a `data-v-*` scope id and rewrites the block's
  selectors to require it (`.box` → `.box[data-v-1a2b3c]`). The precompiled
  render is wrapped in `pushScopeId`/`popScopeId` (and the component's
  `__scopeId` is set) so every element it renders is stamped with the attribute.
- **`module`** — the names of the classes are made unique and are available as `$style`,
  or by the name that is given (`<style module="theme">`). In `<script setup>` use
  `useCssModule()` or `useCssModule("theme")`.
- **`lang="scss" | "sass" | "less"`** — preprocessed with the same pipeline as
  standalone stylesheets (when the corresponding tool is enabled via
  `package.json`; see [Styling & assets](./styling-and-assets.md)).
- **`src`** — loads the CSS from a file.

## Requirements & limits

- `vue` must be available to the bundle — either bundled normally, or left
  external (see [Import maps & externals](./importmaps-and-externals.md)) when
  you load it from a CDN.
- Because templates are precompiled, a runtime-compiler Vue build is only needed
  for components that fall back to runtime compilation.
- Props that are destructured (`const { title } = defineProps(…)`) are not reactive, for
  which there is a warning. Assign them to a variable instead.
