// What the compiled `.astro` components call ("netpack:astro"). It turns them into HTML, both
// for a site and for a script that uses a component on its own.

const render = Symbol.for("netpack:astro-render");

const booleans = /^(?:allowfullscreen|async|autofocus|autoplay|checked|controls|default|defer|disabled|disablepictureinpicture|disableremoteplayback|formnovalidate|hidden|inert|loop|nomodule|novalidate|open|playsinline|readonly|required|reversed|scoped|seamless|selected|itemscope)$/i;
const enumerations = /^(?:contenteditable|draggable|spellcheck|value|autoReverse|externalResourcesRequired|focusable|preserveAlpha)$/i;
const voids = /^(?:area|base|br|col|command|embed|hr|img|input|keygen|link|meta|param|source|track|wbr)$/i;

/** Markup, i.e. a text that must not be escaped. */
export class Html {
  constructor(value) {
    this.value = value;
  }

  toString() {
    return this.value;
  }
}

/** What a template or an expression with markup evaluates to. */
class Template {
  constructor(strings, values) {
    this.strings = strings;
    this.values = values;
  }
}

/** A component that is rendered once its position in the page is reached. */
class Instance {
  constructor(name, component, props, slots, island) {
    this.name = name;
    this.component = component;
    this.props = props;
    this.slots = slots;
    this.island = island;
  }
}

export const escapeHtml = (value) =>
  String(value).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const escapeAttribute = (value) => String(value).replace(/&/g, "&amp;").replace(/"/g, "&quot;");

const isPromise = (value) => typeof value?.then === "function";

export function $$html(strings, ...values) {
  return new Template(strings, values);
}

/** `set:html`, which may also be what `Astro.slots.render` or `fetch` return. */
export function $$raw(value) {
  if (isPromise(value)) {
    return value.then($$raw);
  }

  if (typeof Response === "function" && value instanceof Response) {
    return value.text().then($$raw);
  }

  return value == null || value instanceof Html || value instanceof Template ? value : new Html(Array.isArray(value) ? value.join("") : String(value));
}

export function $$classes(value) {
  if (typeof value === "string" || typeof value === "number") {
    return value ? String(value) : "";
  }

  if (value && typeof value === "object") {
    const items = Array.isArray(value) || value instanceof Set ? [...value].map($$classes) : Object.keys(value).filter((key) => value[key]);
    return items.filter(Boolean).join(" ");
  }

  return "";
}

const toStyle = (value) => {
  if (Array.isArray(value)) {
    return value.map(toStyle).filter(Boolean).join(";");
  }

  if (value && typeof value === "object" && !(value instanceof Html)) {
    return Object.entries(value)
      .filter(([, v]) => typeof v === "number" || (typeof v === "string" && v.trim()))
      .map(([k, v]) => `${k.startsWith("--") ? k : k.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`)}:${v}`)
      .join(";");
  }

  return value == null || value === false ? "" : String(value);
};

const attribute = (name, value) => {
  if (value == null || name === "set:html" || name === "set:text") {
    return "";
  }

  if (name === "class:list") {
    const classes = $$classes(value);
    return classes && ` class="${escapeAttribute(classes)}"`;
  }

  if (value === false) {
    return enumerations.test(name) || /^(?:aria|data)-/i.test(name) ? ` ${name}="false"` : "";
  }

  if (name === "style" && typeof value === "object") {
    return ` style="${escapeAttribute(toStyle(value))}"`;
  }

  if (value === true && (name.startsWith("data-") || booleans.test(name))) {
    return ` ${name}`;
  }

  return ` ${name === "className" ? "class" : name}="${escapeAttribute(value)}"`;
};

export function $$attr(value, name) {
  return new Html(attribute(name, value));
}

export function $$spread(values) {
  return new Html(Object.entries(values ?? {}).map(([name, value]) => attribute(name, value)).join(""));
}

/** `<style define:vars={{ color }}>` provides custom properties. */
export function $$styleVars(definitions) {
  return definitions.flatMap((m) => Object.entries(m ?? {})).filter(([, value]) => value != null && value !== false).map(([key, value]) => `--${key}: ${value}`).join(";");
}

const toScript = (value) => (JSON.stringify(value) ?? "undefined").replace(/</g, "\\x3C").replace(/\u2028/g, "\\u2028").replace(/\u2029/g, "\\u2029");

/** `<script define:vars={{ color }}>` provides constants. */
export function $$scriptVars(values) {
  const toName = (key) => key.trim().replace(/\W+(\w?)/g, (_, c) => c.toUpperCase());
  return new Html(Object.entries(values ?? {}).map(([key, value]) => `const ${toName(key)} = ${toScript(value)};\n`).join(""));
}

/** The script of a component, which a page only needs once. */
export function $$script(result, url) {
  if (result.scripts.has(url)) {
    return null;
  }

  result.scripts.add(url);
  return new Html(place(result, `<script type="module" src="${url}"></script>`));
}

/** The content of a component of another framework may never make it to the page, i.e. what
 * others count on has to come after the component. */
export function place(result, markup) {
  if (result.hoisted) {
    result.hoisted.push(markup);
    return "";
  }

  return markup;
}

/** `Astro.glob`, whose files are known by now. */
export async function $$glob(modules) {
  return Object.values(modules);
}

export function $$slot(result, slots, name, fallback) {
  const slot = slots?.[name];

  if (slot == null) {
    return fallback?.();
  }

  // Somebody who calls the component by hand may provide a text instead.
  return typeof slot === "function" ? slot() : typeof slot === "string" ? new Html(slot) : slot;
}

/** Adds the slots that depend on an expression, which may also be a list. */
export function $$mergeSlots(slots, ...others) {
  const result = { ...slots };

  const add = (other) => {
    if (Array.isArray(other)) {
      other.forEach(add);
    } else if (other && typeof other === "object") {
      for (const [name, slot] of Object.entries(other)) {
        const previous = result[name];
        result[name] = previous ? async () => [await previous(), await slot()] : slot;
      }
    }
  };

  add(others);
  return result;
}

export function $$render(result, name, component, props, slots, island) {
  return new Instance(name, component, props, slots, island);
}

/** Creates the function that a module exports for its component. */
export function $$component(body, name) {
  const component = async (props = {}, slots = {}) => {
    const result = createResult({});
    const html = await toHtml(result, component[render](result, props ?? {}, slots ?? {}));

    if (result.styles.size === 0) {
      return html;
    }

    const style = `<style>${[...result.styles].join("\n").replace(/<\/(style)/gi, "<\\/$1")}</style>`;
    const head = html.value.search(/<\/head\s*>/i);
    return new Html(head < 0 ? style + html.value : html.value.slice(0, head) + style + html.value.slice(head));
  };

  component[render] = async (result, props, slots) => body(result, createAstro(result, component, props, slots), props, slots);
  Object.defineProperty(component, "name", { value: name });
  return component;
}

export const isAstroComponent = (component) => typeof component === "function" && typeof component[render] === "function";

/** Runs a component without writing anything yet. It may return a `Response` instead. */
export const start = (component, result, props, slots) => component[render](result, props, slots);

/** Creates what the components of a page have in common. */
export function createResult(astro, site) {
  return { astro, site, scripts: new Set(), styles: new Set(), heads: new Set(), hoisted: null, islands: 0 };
}

function createAstro(result, self, props, slots) {
  return Object.assign(Object.create(result.astro), { props, self, slots: createSlots(result, slots) });
}

function createSlots(result, slots) {
  const api = {
    has: (name) => slots?.[name] != null,
    async render(name, args = []) {
      if (!api.has(name)) {
        return undefined;
      }

      const content = await $$slot(result, slots, name);
      const expressions = content instanceof Template ? content.values : [];

      // The content is a function: `<List>{(item) => <li>{item}</li>}</List>`.
      const value = expressions.length === 1 && typeof expressions[0] === "function" ? expressions[0](...args) : content;
      return (await toHtml(result, value)).value;
    },
  };

  for (const name of Object.keys(slots ?? {})) {
    if (!(name in api)) {
      Object.defineProperty(api, name, { get: () => true, enumerable: true });
    }
  }

  return api;
}

/** Provides the markup of anything that may be part of a template. */
export async function toHtml(result, value) {
  const out = [];
  await write(out, result, value);
  return new Html(out.join(""));
}

/** Renders all slots, as other frameworks expect their content right away. */
export async function renderSlots(result, slots) {
  const contents = {};

  for (const name of Object.keys(slots ?? {})) {
    contents[name] = (await toHtml(result, $$slot(result, slots, name))).value;
  }

  return contents;
}

// Only returns a promise if there is something to wait for. Everything is written in the order
// of the page, so that a script is where the component is used first.
function write(out, result, value) {
  if (typeof value === "string") {
    out.push(escapeHtml(value));
  } else if (value instanceof Html) {
    out.push(value.value);
  } else if (value instanceof Template) {
    return writeAll(out, result, value.values, value.strings);
  } else if (value instanceof Instance) {
    return writeComponent(out, result, value);
  } else if (Array.isArray(value)) {
    return writeAll(out, result, value);
  } else if (isPromise(value)) {
    return value.then((m) => write(out, result, m));
  } else if (typeof value === "function") {
    return write(out, result, value());
  } else if (value || value === 0 || value === 0n) {
    if (typeof value === "object" && typeof value[Symbol.asyncIterator] === "function") {
      return writeStream(out, result, value);
    }

    if (typeof value === "object" && typeof value[Symbol.iterator] === "function") {
      return writeAll(out, result, [...value]);
    }

    if (typeof Response === "function" && value instanceof Response) {
      throw new Error("Only a page can return a Response, e.g. by means of Astro.redirect. It is not possible in a component.");
    }

    out.push(escapeHtml(value));
  }
}

function writeAll(out, result, values, strings) {
  let i = 0;

  for (const value of values) {
    if (isPromise(value)) {
      // Nobody listens before it is its turn, which is an unhandled rejection for Node.
      value.then(undefined, () => {});
    }
  }

  const next = () => {
    while (i < values.length) {
      if (strings) {
        out.push(strings[i]);
      }

      const pending = write(out, result, values[i++]);

      if (pending) {
        return pending.then(next);
      }
    }

    if (strings) {
      out.push(strings[i]);
    }
  };

  return next();
}

async function writeStream(out, result, values) {
  for await (const value of values) {
    await write(out, result, value);
  }
}

async function writeComponent(out, result, { name, component, props, slots, island }) {
  component = await component;

  if (typeof component === "string") {
    const content = await renderSlots(result, slots);
    out.push(`<${component}${$$spread(props)}>`);

    if (!voids.test(component)) {
      out.push(content.default ?? "", `</${component}>`);
    }

    return;
  }

  if (isAstroComponent(component)) {
    if (island) {
      throw new Error(`<${name}> cannot be used with 'client:${island.client}', as there is nothing of an Astro component left in the browser. Use a <script> instead.`);
    }

    return write(out, result, component[render](result, props, slots));
  }

  if (component == null && island?.client !== "only") {
    throw new Error(`<${name}> cannot be rendered, as it is ${component}. Is it imported correctly?`);
  }

  if (!result.site) {
    throw new Error(`<${name}> is not an Astro component. Those of other frameworks can only be used in a complete site, i.e. if the entry point is the directory with its pages.`);
  }

  out.push(await result.site.renderComponent(result, name, component, props, slots, island));
}
