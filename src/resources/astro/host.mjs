// The part of a site that is not bundled ("Astro" without the package). It runs in the Node
// process of the build, and deals with files and with the packages of the project.

import { existsSync, readdirSync, readFileSync, realpathSync, statSync } from "node:fs";
import { createRequire } from "node:module";
import { basename, dirname, extname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

let settings;
let userConfig = {};
let processor;
const images = new Map();
const files = new Set();
const directories = new Set();

const toPosix = (path) => path.split(sep).join("/");

/** Imports a package of the project, or null if it is not installed. Its dependencies do not
 * have to be visible to the project, so they are looked up from the packages that have them. */
async function load(name, ...owners) {
  for (const owner of [null, ...owners]) {
    try {
      let from = join(settings.root, "package.json");

      for (const step of owner ? owner.split(">") : []) {
        from = realpathSync(createRequire(from).resolve(step === "astro" ? "astro/package.json" : step));
      }

      const path = createRequire(from).resolve(name);
      const module = await import(pathToFileURL(path).href);
      return module.default && Object.keys(module).length === 1 ? module.default : module;
    } catch (error) {
      if (!["MODULE_NOT_FOUND", "ERR_MODULE_NOT_FOUND", "ERR_PACKAGE_PATH_NOT_EXPORTED"].includes(error.code)) {
        throw error;
      }
    }
  }

  return null;
}

/** Turns an exception into something that can be sent to the bundler. */
const guard = (fn) => async (...args) => {
  try {
    return { ...(await fn(...args)) };
  } catch (error) {
    return { error: String(error?.message ?? error), stack: String(error?.stack ?? "") };
  }
};

// -- configuration -------------------------------------------------------------------

const knownIntegrations = /^@astrojs\/(?:react|preact|vue|svelte|solid-js|solid)$/;

// What has an effect, either here or while the pages are rendered, or is only about the tools
// of Astro. Everything else has to be mentioned.
const knownOptions = {
  "": ["site", "base", "trailingSlash", "redirects", "publicDir", "srcDir", "root", "compressHTML", "build", "markdown", "integrations", "vite", "output", "adapter", "i18n", "server", "devToolbar", "cacheDir", "experimental"],
  build: ["format"],
  // Flags of Astro 4 for what is the only way here.
  experimental: ["contentLayer", "directRenderScript", "contentIntellisense", "contentCollectionCache"],
  vite: ["plugins", "server", "preview", "cacheDir", "logLevel", "clearScreen"],
};

const isUsed = (value) => value !== undefined && value !== null && value !== false;

const findUnknown = (options, section) => Object.keys(options ?? {})
  .filter((name) => isUsed(options[name]) && !knownOptions[section].includes(name))
  .map((name) => `the option '${section && `${section}.`}${name}'`);

export const configure = guard(async (json) => {
  settings = JSON.parse(json);
  // Decides which build of a framework is used.
  process.env.NODE_ENV = settings.mode;
  const module = settings.config ? await import(pathToFileURL(settings.config).href) : {};
  userConfig = (typeof module.default === "function" ? await module.default({ command: settings.isDevelopment ? "dev" : "build" }) : module.default) ?? {};
  const ignored = (userConfig.integrations ?? []).flat(Infinity).filter(Boolean).map((m) => m.name).filter((name) => !knownIntegrations.test(name)).map((name) => `the integration '${name}'`);

  for (const plugin of (userConfig.vite?.plugins ?? []).flat(Infinity)) {
    if (plugin?.name) {
      ignored.push(`the Vite plugin '${plugin.name}'`);
    }
  }

  if (userConfig.output === "server" || userConfig.adapter) {
    ignored.push("rendering on a server (all pages are created at build time)");
  }

  if (userConfig.i18n?.routing || userConfig.i18n?.fallback) {
    ignored.push("the routing of 'i18n'");
  }

  ignored.push(...findUnknown(userConfig, ""), ...findUnknown(userConfig.build, "build"), ...findUnknown(userConfig.vite, "vite"), ...findUnknown(userConfig.experimental, "experimental"));

  const toDirectory = (value) => resolve(settings.root, value instanceof URL ? fileURLToPath(value) : value);
  const base = `/${String(userConfig.base ?? "").replace(/^\/+|\/+$/g, "")}`;
  settings.site = userConfig.site ?? "";
  settings.base = base;
  return {
    site: settings.site,
    base,
    compress: userConfig.compressHTML !== false,
    publicDirectory: toDirectory(userConfig.publicDir ?? "public"),
    actualRoot: realpathSync(settings.root),
    actualWorkDirectory: realpathSync(dirname(fileURLToPath(import.meta.url))),
    ignored,
  };
});

// -- images --------------------------------------------------------------------------

function measureSvg(bytes) {
  const tag = /<svg\b([^>]*)>/i.exec(bytes.toString("utf8"))?.[1] ?? "";
  const read = (name) => new RegExp(`(?:^|\\s)${name}\\s*=\\s*["']([^"']*)["']`, "i").exec(tag)?.[1];
  const [, , boxWidth, boxHeight] = (read("viewBox") ?? "").trim().split(/[\s,]+/).map(Number);
  const toPixels = (value) => (/^[\d.]+(?:px)?$/.test(value ?? "") ? parseFloat(value) : undefined);
  let width = toPixels(read("width"));
  let height = toPixels(read("height"));

  if (boxWidth && boxHeight) {
    height ??= width ? (width * boxHeight) / boxWidth : boxHeight;
    width ??= (height * boxWidth) / boxHeight;
  }

  return { width: Math.round(width ?? 300), height: Math.round(height ?? 150), format: "svg" };
}

function measureJpeg(bytes) {
  let isRotated = false;

  for (let i = 2; i + 9 < bytes.length; ) {
    if (bytes[i] !== 0xff) {
      i++;
      continue;
    }

    const marker = bytes[i + 1];

    if (marker === 0xff || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd8)) {
      i += marker === 0xff ? 1 : 2;
      continue;
    }

    const length = bytes.readUInt16BE(i + 2);

    if (marker === 0xe1 && bytes.toString("latin1", i + 4, i + 8) === "Exif") {
      isRotated = getOrientation(bytes.subarray(i + 10, i + 2 + length)) >= 5;
    } else if (marker >= 0xc0 && marker <= 0xcf && ![0xc4, 0xc8, 0xcc].includes(marker)) {
      const height = bytes.readUInt16BE(i + 5);
      const width = bytes.readUInt16BE(i + 7);
      return { width: isRotated ? height : width, height: isRotated ? width : height, format: "jpg" };
    }

    i += 2 + length;
  }

  return null;
}

function getOrientation(exif) {
  try {
    const isLittle = exif.toString("latin1", 0, 2) === "II";
    const read16 = (i) => (isLittle ? exif.readUInt16LE(i) : exif.readUInt16BE(i));
    const start = isLittle ? exif.readUInt32LE(4) : exif.readUInt32BE(4);

    for (let i = 0; i < read16(start); i++) {
      const entry = start + 2 + i * 12;

      if (read16(entry) === 0x0112) {
        return read16(entry + 8);
      }
    }
  } catch {
    // It is not complete, i.e. there is nothing to know.
  }

  return 1;
}

function measureWebp(bytes) {
  const read24 = (i) => bytes[i] | (bytes[i + 1] << 8) | (bytes[i + 2] << 16);

  switch (bytes.toString("latin1", 12, 16)) {
    case "VP8X":
      return { width: read24(24) + 1, height: read24(27) + 1, format: "webp" };
    case "VP8L": {
      const bits = bytes.readUInt32LE(21);
      return { width: (bits & 0x3fff) + 1, height: ((bits >> 14) & 0x3fff) + 1, format: "webp" };
    }
    default:
      return { width: bytes.readUInt16LE(26) & 0x3fff, height: bytes.readUInt16LE(28) & 0x3fff, format: "webp" };
  }
}

function measure(bytes, name) {
  const text = bytes.toString("latin1", 0, 16);
  let result = null;

  if (text.startsWith("\x89PNG")) {
    result = { width: bytes.readUInt32BE(16), height: bytes.readUInt32BE(20), format: "png" };
  } else if (text.startsWith("GIF8")) {
    result = { width: bytes.readUInt16LE(6), height: bytes.readUInt16LE(8), format: "gif" };
  } else if (text.startsWith("\xff\xd8")) {
    result = measureJpeg(bytes);
  } else if (text.startsWith("RIFF") && text.slice(8, 12) === "WEBP") {
    result = measureWebp(bytes);
  } else if (text.slice(4, 8) === "ftyp") {
    const start = bytes.indexOf("ispe");
    result = start > 0 ? { width: bytes.readUInt32BE(start + 8), height: bytes.readUInt32BE(start + 12), format: "avif" } : null;
  } else if (/<svg\b/i.test(bytes.toString("utf8"))) {
    result = measureSvg(bytes);
  }

  if (!result) {
    throw new Error(`'${name}' is not an image whose size can be determined.`);
  }

  return result;
}

/** The placeholder for the URL of a file. It only consists of characters that stay the same
 * wherever it is used, and is replaced when the page is written. */
const getUrl = (file, { width, height, format } = {}) => `/__netpack_${Buffer.from([file, width, height, format].join("\n"), "utf8").toString("hex")}__`;

function getImage(file) {
  if (!images.has(file)) {
    files.add(file);
    images.set(file, measure(readFileSync(file), relative(settings.root, file)));
  }

  return Object.defineProperty({ src: getUrl(file), ...images.get(file) }, "fsPath", { value: file });
}

export const image = guard(async (file) => measure(readFileSync(file), file));

// Without a processor for them the images would stay what they are.
const canRead = (image) => settings.imageTypes.includes(extname(image.fsPath).toLowerCase());
const canWrite = (image, format) => format === image.format || (canRead(image) && ["png", "jpg", "jpeg", "webp"].includes(format));

function convert(image, { width, height, format }) {
  const variant = {};

  if (canRead(image) && (width !== image.width || height !== image.height)) {
    Object.assign(variant, { width, height });
  }

  if (format !== image.format && canWrite(image, format)) {
    variant.format = format;
  }

  return getUrl(image.fsPath, variant);
}

function resolveImage(value, file) {
  const alias = value.replace(/^~?\/?src\//, `${settings.source}/`);
  const path = alias !== value && !value.startsWith("/") ? alias : resolve(dirname(file ?? settings.root), decodeURI(value));

  if (!existsSync(path)) {
    throw new Error(`The image '${value}' does not exist.`);
  }

  return path;
}

// Shown by the build, as this one only gets the result.
const warnings = new Set();
const warn = (message) => void warnings.add(message);

// -- data ----------------------------------------------------------------------------

async function parseYaml(text, file) {
  const yaml = await load("js-yaml", "astro", "astro>@astrojs/markdown-remark", "@astrojs/markdown-remark") ?? await load("yaml");
  return yaml ? (yaml.load ?? yaml.parse)(text) : parseSimpleYaml(text, file);
}

/** Reads what is common for the frontmatter: texts, numbers, and lists of them. */
function parseSimpleYaml(text, file) {
  const data = {};
  let list = null;

  const parse = (value) => {
    if (/^".*"$/s.test(value)) {
      return JSON.parse(value);
    }

    if (/^'.*'$/s.test(value)) {
      return value.slice(1, -1).replace(/''/g, "'");
    }

    if (/^\[.*\]$/s.test(value) && !/[[{"']/.test(value.slice(1))) {
      return value.slice(1, -1).split(",").map((m) => m.trim()).filter(Boolean).map(parse);
    }

    if (/^\d{4}-\d\d-\d\d(?:[T ][\d:.]+(?:Z|[+-]\d\d:?\d\d)?)?$/.test(value)) {
      return new Date(value);
    }

    if (/^-?(?:0|[1-9]\d*)(?:\.\d+)?$/.test(value)) {
      return Number(value);
    }

    if (/^[[{&*!|>%@`]/.test(value)) {
      throw new Error(`The data in '${relative(settings.root, file)}' requires the package 'js-yaml'. Install it with: npm install js-yaml`);
    }

    return { true: true, false: false, null: null, "~": null, "": null }[value] !== undefined ? { true: true, false: false, null: null, "~": null, "": null }[value] : value;
  };

  for (const line of text.split(/\r?\n/)) {
    const content = /^(?:[^"'#]|"[^"]*"|'[^']*'|\S#)*/.exec(line)[0].trimEnd();
    const item = /^\s*-\s+(.*)$/.exec(content);
    const pair = /^([\w$-]+):(?:\s+(.*))?$/.exec(content);

    if (!content.trim()) {
      continue;
    } else if (item && list && !/^[\w$-]+:\s/.test(item[1])) {
      data[list] = [...(data[list] ?? []), parse(item[1].trim())];
    } else if (pair) {
      list = pair[2] ? null : pair[1];
      data[pair[1]] = parse((pair[2] ?? "").trim());
    } else {
      throw new Error(`The data in '${relative(settings.root, file)}' requires the package 'js-yaml'. Install it with: npm install js-yaml`);
    }
  }

  return data;
}

async function parseToml(text, file) {
  const toml = await load("smol-toml", "astro", "astro>@astrojs/markdown-remark", "@astrojs/markdown-remark") ?? await load("toml");

  if (!toml) {
    throw new Error(`The data in '${relative(settings.root, file)}' requires the package 'smol-toml'. Install it with: npm install smol-toml`);
  }

  return toml.parse(text);
}

async function readFrontmatter(text, file) {
  const match = /^\uFEFF?\s*(---|\+\+\+)[^\S\n]*\r?\n([^]*?)(?:^|\r?\n)\1[^\S\n]*(?:\r?\n|$)/.exec(text);

  if (!match) {
    return { data: {}, body: text };
  }

  const data = await (match[1] === "---" ? parseYaml : parseToml)(match[2], file).catch((error) => {
    throw new Error(`The frontmatter of '${relative(settings.root, file)}' is not valid. ${error.message}`);
  });
  return { data: data ?? {}, body: text.slice(match[0].length) };
}

async function readData(text, file) {
  switch (extname(file).toLowerCase()) {
    case ".json":
      try {
        return JSON.parse(text);
      } catch (error) {
        throw new Error(`'${relative(settings.root, file)}' is not valid. ${error.message}`);
      }
    case ".yaml":
    case ".yml":
      return parseYaml(text, file);
    case ".toml":
      return parseToml(text, file);
    default:
      throw new Error(`The type of '${relative(settings.root, file)}' is not supported.`);
  }
}

// -- Markdown ------------------------------------------------------------------------

async function createProcessor() {
  // The one that Astro itself uses. It knows about the options of the configuration.
  const remark = await load("@astrojs/markdown-remark", "astro");

  if (remark) {
    const { render } = await remark.createMarkdownProcessor(userConfig.markdown);
    return async (text, file, frontmatter) => {
      const { code, metadata } = await render(text, { fileURL: pathToFileURL(file), frontmatter });
      return { html: code, headings: metadata.headings, frontmatter: metadata.frontmatter };
    };
  }

  if (userConfig.markdown) {
    warn("The option 'markdown' of the configuration is ignored, as it requires the package '@astrojs/markdown-remark'.");
  }

  const marked = await load("marked");

  if (marked) {
    return async (text, _, frontmatter) => ({ ...addHeadings(await marked.marked.parse(text, { gfm: true })), frontmatter });
  }

  const MarkdownIt = await load("markdown-it");

  if (MarkdownIt) {
    const Parser = MarkdownIt.default ?? MarkdownIt;
    const parser = new Parser({ html: true, linkify: true });
    return async (text, _, frontmatter) => ({ ...addHeadings(parser.render(text)), frontmatter });
  }

  throw new Error("Markdown requires one of the packages '@astrojs/markdown-remark', 'marked', or 'markdown-it'. Install it with: npm install @astrojs/markdown-remark");
}

const decode = (text) => text.replace(/&(?:amp|lt|gt|quot|#39|#x22|#x27|#x26|#x3C|#38|#34);/gi, (m) => ({
  "&amp;": "&", "&#38;": "&", "&#x26;": "&", "&lt;": "<", "&#x3c;": "<", "&gt;": ">", "&quot;": '"', "&#34;": '"', "&#x22;": '"', "&#39;": "'", "&#x27;": "'",
})[m.toLowerCase()]);

function addHeadings(html) {
  const headings = [];
  const seen = new Map();
  const result = html.replace(/<h([1-6])>([^]*?)<\/h\1>/g, (_, depth, content) => {
    const text = decode(content.replace(/<[^>]+>/g, ""));
    const slug = text.toLowerCase().trim().replace(/[^\p{L}\p{M}\p{N}\p{Pc}\- ]/gu, "").replace(/ /g, "-");
    const count = seen.get(slug) ?? 0;
    seen.set(slug, count + 1);
    const id = count ? `${slug}-${count}` : slug;
    headings.push({ depth: Number(depth), slug: id, text });
    return `<h${depth} id="${id}">${content}</h${depth}>`;
  });
  return { html: result, headings };
}

const escape = (value) => String(value).replace(/&/g, "&amp;").replace(/"/g, "&quot;");

/** Images are relative to the file, and part of the output like those of a component. */
function replaceImages(html, file) {
  const toMarkup = (attributes) => {
    const { src, index, ...others } = attributes;
    const local = getImage(resolveImage(src, file));
    const format = local.format === "svg" ? "svg" : "webp";
    const values = { src: convert(local, { width: local.width, height: local.height, format }), width: local.width, height: local.height, loading: "lazy", decoding: "async", ...others };
    return Object.entries(values).map(([key, value]) => `${key}="${escape(value)}"`).join(" ");
  };

  return html
    .replace(/__ASTRO_IMAGE_="([^"]*)"/g, (_, json) => toMarkup(JSON.parse(decode(json))))
    .replace(/<img src="(\.\.?\/[^"]*)"/g, (_, src) => `<img ${toMarkup({ src: decode(src) })}`);
}

async function markdown(text, file, frontmatter) {
  processor ??= createProcessor();
  const result = await (await processor)(text, file, frontmatter);
  return { html: replaceImages(result.html, file), metadata: { headings: result.headings, frontmatter: result.frontmatter } };
}

/** Compiles a Markdown file, which can be a page as well as be imported by one. */
export const compileMarkdown = guard(async (file, url) => {
  const { data, body } = await readFrontmatter(readFileSync(file, "utf8"), file);
  const { html, metadata } = await markdown(body, file, data);
  const { layout, ...others } = metadata.frontmatter ?? data;
  const js = `import { $$component, $$html, $$raw, $$render } from "netpack:astro";
${layout ? `import Layout from ${JSON.stringify(layout)};` : ""}
const html = ${JSON.stringify(html)};
const headings = ${JSON.stringify(metadata.headings ?? [])};
export const frontmatter = ${JSON.stringify(layout ? { layout, ...others } : others)};
export const file = ${JSON.stringify(toPosix(file))};
export const url = ${JSON.stringify(url || undefined)};
export const rawContent = () => ${JSON.stringify(body)};
export const compiledContent = () => html;
export const getHeadings = () => headings;
export const Content = $$component(async ($$result) => ${layout
    ? "$$html`${$$render($$result, \"Layout\", Layout, { file, url, content: { ...frontmatter, file, url }, frontmatter: { ...frontmatter, file, url }, headings, rawContent, compiledContent }, { default: async () => $$raw(html) })}`"
    : "$$raw(html)"}, ${JSON.stringify(basename(file))});
export default Content;
`;
  return { js, files: [...files] };
});

// -- files ---------------------------------------------------------------------------

/** Translates a pattern such as `**\/*.{md,mdx}`. */
function toRegex(pattern) {
  let result = "";
  let depth = 0;

  for (let i = 0; i < pattern.length; i++) {
    const c = pattern[i];

    if (c === "*") {
      if (pattern[i + 1] === "*") {
        const isDirectory = pattern[i + 2] === "/";
        result += isDirectory ? "(?:(?!\\.)[^/]+/)*" : ".*";
        i += isDirectory ? 2 : 1;
      } else {
        result += i === 0 || pattern[i - 1] === "/" ? "(?!\\.)[^/]*" : "[^/]*";
      }
    } else if (c === "?") {
      result += "[^/]";
    } else if (c === "{") {
      result += "(?:";
      depth++;
    } else if (c === "}" && depth > 0) {
      result += ")";
      depth--;
    } else if (c === "," && depth > 0) {
      result += "|";
    } else if (c === "[" && pattern.indexOf("]", i) > 0) {
      const end = pattern.indexOf("]", i);
      result += `[${pattern.slice(i + 1, end).replace(/^!/, "^")}]`;
      i = end;
    } else {
      result += c.replace(/[\\^$.|+()[\]{}]/g, "\\$&");
    }
  }

  return new RegExp(`^${result}$`);
}

function findFiles(directory, patterns) {
  const all = [patterns].flat().map((pattern) => pattern.replace(/^\.\//, ""));
  const included = all.filter((pattern) => !pattern.startsWith("!")).map(toRegex);
  const excluded = all.filter((pattern) => pattern.startsWith("!")).map((pattern) => toRegex(pattern.slice(1).replace(/^\.\//, "")));
  const isDeep = all.some((pattern) => pattern.includes("/") || pattern.includes("**"));
  const result = [];

  const visit = (current) => {
    directories.add(current);

    for (const entry of readdirSync(current, { withFileTypes: true })) {
      const path = join(current, entry.name);

      if (entry.isDirectory() || (entry.isSymbolicLink() && statSync(path).isDirectory())) {
        if (isDeep && entry.name !== "node_modules") {
          visit(path);
        }
      } else {
        const name = toPosix(relative(directory, path));

        if (included.some((m) => m.test(name)) && !excluded.some((m) => m.test(name))) {
          files.add(path);
          result.push(name);
        }
      }
    }
  };

  if (!isDirectory(directory)) {
    warn(`The directory '${directory}' does not exist.`);
    return [];
  }

  visit(directory);
  return result.sort();
}

const isDirectory = (path) => existsSync(path) && statSync(path).isDirectory();

const toPath = (value) => (value instanceof URL ? fileURLToPath(value) : /^file:/.test(value) ? fileURLToPath(value) : value);

// -- rendering -----------------------------------------------------------------------

export const render = guard(async (bundle) => {
  globalThis[Symbol.for("netpack:astro")] = {
    root: settings.root,
    config: { ...userConfig, base: settings.base, root: pathToFileURL(`${settings.root}/`) },
    contentDirectory: join(settings.source, "content"),
    image: getImage,
    svg: getSvg,
    measure,
    convert,
    canWrite,
    warn,
    toName: (file) => relative(settings.root, file),
    resolveImage,
    markdown,
    readFrontmatter,
    readData,
    findFiles,
    isDirectory,
    toPath,
    toUrl: (path) => pathToFileURL(`${path}/`),
    watch: (path) => files.add(path),
  };
  // The stack of an error then leads to the components.
  process.setSourceMapsEnabled(true);
  const { default: create } = await import(pathToFileURL(bundle).href);
  const { site, trailingSlash = "ignore", redirects, i18n, build } = userConfig;
  const result = await create({ site, base: settings.base, trailingSlash, redirects, i18n, format: build?.format ?? "directory" }).render();
  return { ...result, warnings: [...warnings], watchedFiles: [...files], watchedDirectories: [...directories] };
});

function getSvg(file) {
  const [, tag, svg] = /<svg\b((?:[^>"']|"[^"]*"|'[^']*')*)>([^]*)<\/svg>/i.exec(readFileSync(file, "utf8")) ?? [, "", ""];
  const attributes = Object.fromEntries(Array.from(tag.matchAll(/([^\s=/]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g), ([, name, a, b]) => [name, decode(a ?? b)]));
  return { svg, attributes };
}
