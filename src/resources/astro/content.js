// "astro:content", i.e. collections of Markdown and data files that are checked by a schema.

import { $$component, $$raw } from "netpack:astro";
import { createImage } from "astro:assets";
import { z } from "astro/zod";
import { readFile } from "node:fs/promises";
import { basename, extname, relative, resolve } from "node:path";
import { createHash } from "node:crypto";

export { z };

const host = globalThis[Symbol.for("netpack:astro")];

/** Marks a reference to an entry of another collection, which is not looked up before all of
 * them are known. */
export const reference = (collection) => z.union([
  z.string(),
  z.object({ id: z.string(), collection: z.string() }).passthrough(),
  z.object({ slug: z.string(), collection: z.string() }).passthrough(),
]).transform((value) => {
  if (typeof value !== "string") {
    return value;
  }

  // Collections without a loader can have both of them.
  return isLegacy(collection) && definitions[collection]?.type !== "data" ? { slug: value, collection } : { id: value, collection };
});

export const defineCollection = (definition) => definition;
export const defineLiveCollection = () => {
  throw new Error("Live collections are not supported, as there is no server.");
};

let definitions = {};
let loaded = new Map();

/** To be called with what the configuration exports, before any page needs it. */
export function register(collections) {
  definitions = collections ?? {};
  loaded = new Map();
}

const isLegacy = (name) => !definitions[name]?.loader;

const digest = (value) => createHash("sha256").update(typeof value === "string" ? value : JSON.stringify(value)).digest("hex").slice(0, 16);

const slugify = (text) => text.toLowerCase().trim().replace(/[^\p{L}\p{M}\p{N}\p{Pc}\- ]/gu, "").replace(/ /g, "-");

const toId = (path) => path.replace(/\.[^./]+$/, "").split("/").map(slugify).join("/").replace(/\/index$/, "");

const isMarkdown = (file) => /\.(?:md|markdown|mdown|mkdn|mkd|mdwn)$/i.test(file);

/** Checks the data of an entry, which can thereby also be changed. */
async function parseData(collection, { id, data, filePath }) {
  const { schema: definition } = definitions[collection] ?? {};

  if (!definition) {
    return data;
  }

  const file = filePath && resolve(host.root, filePath);
  const image = () => z.string().transform((value, context) => {
    try {
      return createImage(host.resolveImage(value, file));
    } catch (error) {
      context.addIssue({ code: "custom", message: error.message });
      return z.NEVER;
    }
  });
  const schema = typeof definition === "function" ? definition({ image }) : definition;
  const result = await schema.safeParseAsync(data);

  if (!result.success) {
    const issues = result.error.issues.map((issue) => `  ${issue.path.join(".") || "(root)"}: ${issue.message}`);
    throw new Error(`The entry '${id}' of the collection '${collection}' does not match its schema${file ? ` (${relative(host.root, file)})` : ""}:\n${issues.join("\n")}`);
  }

  return result.data;
}

async function readEntry(file) {
  const text = await readFile(file, "utf8");

  if (isMarkdown(file)) {
    const { data, body } = await host.readFrontmatter(text, file);
    return { data, body, rendered: await host.markdown(body, file, data) };
  }

  if (/\.mdx$/i.test(file)) {
    throw new Error(`'${relative(host.root, file)}' cannot be used, as MDX is not supported.`);
  }

  return { data: await host.readData(text, file) };
}

/** The loader for files that match a pattern, see "astro/loaders". */
export function glob({ pattern, base = ".", generateId }) {
  return {
    name: "glob",
    async load({ store, parseData, collection }) {
      const directory = resolve(host.root, host.toPath(base));

      for (const path of host.findFiles(directory, pattern)) {
        const file = resolve(directory, path);
        const { data, body, rendered } = await readEntry(file);
        const id = generateId?.({ entry: path, base: host.toUrl(directory), data }) ?? data.slug ?? toId(path);
        const filePath = relative(host.root, file).replace(/\\/g, "/");

        if (store.has(id)) {
          host.warn(`The collection '${collection}' has several entries with the id '${id}'. The one in '${filePath}' replaces the other one.`);
        }

        store.set({ id, data: await parseData({ id, data, filePath }), body, filePath, digest: digest(body ?? data), rendered });
      }
    },
  };
}

/** The loader for a single file with all of the entries, see "astro/loaders". */
export function file(name, { parser } = {}) {
  return {
    name: "file",
    async load({ store, parseData }) {
      const path = resolve(host.root, host.toPath(name));
      host.watch(path);
      const text = await readFile(path, "utf8");
      const data = parser ? await parser(text) : await host.readData(text, path);
      const filePath = relative(host.root, path).replace(/\\/g, "/");

      for (const [key, item] of getItems(data, name)) {
        store.set({ id: key, data: await parseData({ id: key, data: item, filePath }), filePath, digest: digest(item) });
      }
    },
  };
}

function getItems(data, name) {
  if (!Array.isArray(data)) {
    return Object.entries(data ?? {});
  }

  return data.map((item) => {
    const id = item?.id ?? item?.slug;

    if (id == null) {
      throw new Error(`Each item of '${name}' has to have an 'id'.`);
    }

    return [String(id), item];
  });
}

function createStore(collection) {
  const entries = new Map();
  return {
    entries,
    get: (id) => entries.get(id),
    has: (id) => entries.has(id),
    delete: (id) => entries.delete(id),
    clear: () => entries.clear(),
    keys: () => [...entries.keys()],
    values: () => [...entries.values()],
    addModuleImport() {},
    set(entry) {
      entries.set(String(entry.id), { ...entry, id: String(entry.id), collection });
      return true;
    },
  };
}

const logger = {
  info: (message) => console.log(`[netpack] ${message}`),
  warn: (message) => host.warn(`${message}`),
  error: (message) => console.error(`[netpack] ${message}`),
  debug() {},
  fork: () => logger,
};

async function load(name) {
  const definition = definitions[name];
  const loader = definition?.loader;
  const store = createStore(name);
  const parse = (entry) => parseData(name, entry);

  if (typeof loader === "function") {
    for (const [id, item] of getItems(await loader(), name)) {
      store.set({ id, data: await parse({ id, data: item }), digest: digest(item) });
    }
  } else if (loader) {
    const meta = new Map();
    const schema = definition.schema ?? (typeof loader.schema === "function" ? await loader.schema() : loader.schema);

    if (schema && !definition.schema) {
      definitions[name] = { ...definition, schema };
    }

    await loader.load({ collection: name, store, meta, logger, config: host.config, parseData: parse, generateDigest: digest, renderMarkdown: (text) => host.markdown(text, host.root, {}) });
  } else {
    await loadLegacy(name, store, parse);
  }

  return store.values();
}

// Before there were loaders, each collection was a directory in `src/content`.
async function loadLegacy(name, store, parse) {
  const directory = resolve(host.contentDirectory, name);

  if (!definitions[name] && !host.isDirectory(directory)) {
    host.warn(`The collection '${name}' does not exist.`);
    return;
  }

  const isData = definitions[name]?.type === "data";

  for (const path of host.findFiles(directory, isData ? "**/*.{json,yaml,yml,toml}" : "**/*.{md,markdown,mdx}")) {
    if (path.split("/").some((part) => part.startsWith("_"))) {
      continue;
    }

    const file = resolve(directory, path);
    const { data: { slug, ...data }, body, rendered } = await readEntry(file);
    const id = isData ? path.replace(/\.[^./]+$/, "") : path;
    const filePath = relative(host.root, file).replace(/\\/g, "/");
    const entry = { id, data: await parse({ id, data, filePath }), body, filePath, digest: digest(body ?? data), rendered };
    store.set(isData ? entry : { ...entry, slug: slug ?? toId(path), render() { return render(this); } });
  }
}

function getEntriesOf(name) {
  if (!loaded.has(name)) {
    loaded.set(name, load(name));
  }

  return loaded.get(name);
}

export async function getCollection(name, filter) {
  const entries = await getEntriesOf(name);
  // Whoever gets them may sort them or add something.
  const copies = entries.map((entry) => ({ ...entry }));
  return filter ? copies.filter((entry) => filter(entry)) : copies;
}

export async function getEntry(collection, id) {
  if (typeof collection === "object") {
    id = collection.id ?? collection.slug;
    collection = collection.collection;
  }

  const entries = await getEntriesOf(collection);
  const entry = entries.find((m) => m.id === id) ?? entries.find((m) => m.slug === id);
  return entry && { ...entry };
}

export const getEntries = (references) => Promise.all(references.map((m) => getEntry(m)));
export const getEntryBySlug = getEntry;
export const getDataEntryById = getEntry;

export async function render(entry) {
  if (!entry) {
    throw new Error("There is no entry to render. Does it exist?");
  }

  const { html = "", metadata = {} } = entry.rendered ?? {};
  return {
    Content: $$component(async () => $$raw(html), basename(entry.filePath ?? entry.id, extname(entry.filePath ?? ""))),
    headings: metadata.headings ?? [],
    remarkPluginFrontmatter: metadata.frontmatter ?? {},
  };
}

export const renderEntry = render;
