// Renders the pages of a site ("netpack:astro/site"). This is the entry point of what runs
// in Node, where the pages, the configuration etc. are provided by a generated module.

import { $$script, createResult, escapeHtml, isAstroComponent, place, renderSlots, start, toHtml } from "netpack:astro";
import { serialize } from "netpack:astro/props";

const defaultOrigin = "http://localhost:4321";

// How to recognize the components of a framework, in the order in which this is tried.
const checks = {
  svelte: (component) => typeof component === "function" && component[Symbol.for("netpack:svelte")] === true,
  vue: (component) => typeof component === "object" && !component.$$typeof && ["setup", "render", "template", "__name", "__file"].some((key) => key in component),
  solid: (component) => typeof component === "function",
  preact: (component) => typeof component === "function",
  react: (component) => typeof component === "function" || typeof component.$$typeof === "symbol",
};

const host = globalThis[Symbol.for("netpack:astro")];

// The framework may add attributes of its own.
const hasSlot = (html, name) => (html.match(/<astro-slot\b[^>]*>/g) ?? []).some((tag) => (/ name="([^"]*)"/.exec(tag)?.[1] ?? "default") === name);

const trimSlashes = (path) => path.replace(/^\/+|\/+$/g, "");

/** Makes a route of a file, e.g. `blog/[...slug].astro` or `rss.xml.js`. */
function createRoute(file, module) {
  const isEndpoint = /\.[cm]?[jt]s$/.test(file);
  const segments = file.replace(/\.[^./]+$/, "").split("/");

  if (segments.at(-1) === "index") {
    segments.pop();
  }

  const parts = segments.map((segment) => segment.split(/(\[[^\]]+\])/).filter(Boolean).map((text) => {
    const match = /^\[(\.\.\.)?(.+)\]$/.exec(text);
    return match ? { name: match[2], isRest: Boolean(match[1]) } : { text };
  }));

  return { file, module, isEndpoint, parts, isDynamic: parts.flat().some((part) => part.name), pattern: `/${segments.join("/")}` };
}

// If two of them lead to the same page it is the more specific one that counts.
function compareRoutes(a, b) {
  const rank = (part) => (!part ? 0 : part.every((m) => m.text) ? 1 : part.some((m) => m.isRest) ? 3 : 2);

  for (let i = 0; i < Math.max(a.parts.length, b.parts.length); i++) {
    const difference = rank(a.parts[i]) - rank(b.parts[i]);

    if (difference) {
      return difference;
    }
  }

  return a.file < b.file ? -1 : 1;
}

function getPath(route, params) {
  const segments = route.parts.map((part) => part.map((m) => {
    if (m.text) {
      return m.text;
    }

    const value = params[m.name];

    if (value == null || value === "") {
      if (m.isRest) {
        return "";
      }

      throw new Error(`getStaticPaths() of '${route.file}' has to provide the parameter '${m.name}' for each page.`);
    }

    if (typeof value !== "string" && typeof value !== "number") {
      throw new Error(`The parameter '${m.name}' that getStaticPaths() of '${route.file}' provides has to be a string, but is of type ${typeof value}.`);
    }

    const text = m.isRest ? trimSlashes(String(value)) : String(value);

    if (text.split("/").some((n) => n === ".." || n === ".")) {
      throw new Error(`The parameter '${m.name}' with the value '${value}' does not lead to a page.`);
    }

    if (!m.isRest && text.includes("/")) {
      throw new Error(`The parameter '${m.name}' with the value '${value}' consists of several parts. Use [...${m.name}] in the name of the file for this.`);
    }

    return text;
  }).join(""));

  return segments.filter(Boolean).join("/");
}

function createPaginate(route, toUrl) {
  return (data, { pageSize = 10, params = {}, props = {} } = {}) => {
    const part = route.parts.flat().find((m) => m.name === "page");

    if (!part) {
      throw new Error(`paginate() requires a parameter called 'page' in the name of the file '${route.file}'.`);
    }

    const total = data.length;
    const lastPage = Math.max(1, Math.ceil(total / pageSize));
    const getParams = (page) => ({ ...params, page: part.isRest && page === 1 ? undefined : String(page) });
    const getUrl = (page) => (page >= 1 && page <= lastPage ? toUrl(getPath(route, getParams(page))) : undefined);

    return Array.from({ length: lastPage }, (_, i) => {
      const currentPage = i + 1;
      const from = i * pageSize;
      const page = {
        data: data.slice(from, from + pageSize),
        start: from,
        end: Math.min(from + pageSize, total) - 1,
        size: pageSize,
        total,
        currentPage,
        lastPage,
        url: {
          current: getUrl(currentPage),
          next: getUrl(currentPage + 1),
          prev: getUrl(currentPage - 1),
          first: currentPage === 1 ? undefined : getUrl(1),
          last: currentPage === lastPage ? undefined : getUrl(lastPage),
        },
      };
      return { params: getParams(currentPage), props: { ...props, page } };
    });
  };
}

export function createSite({ pages, renderers, config }) {
  const { site, base, trailingSlash, format, i18n } = config;
  const siteUrl = site ? new URL(site) : undefined;
  const files = new Map();
  const errors = [];
  // Pages that need a server.
  const skipped = [];
  const islands = {};

  // The address that a page has in the browser.
  const toUrl = (path, isFile = false) => {
    const prefix = base === "/" ? "/" : `${base}/`;

    if (isFile) {
      return prefix + path;
    }

    if (path === "") {
      return trailingSlash === "never" && base !== "/" ? base : prefix;
    }

    return format === "file" ? `${prefix}${path}.html` : `${prefix}${path}${trailingSlash === "never" ? "" : "/"}`;
  };

  const toFile = (path) => {
    if (path === "") {
      return "index.html";
    }

    // These are looked up by the server, which expects them to have that name.
    return format === "file" || path === "404" || path === "500" ? `${path}.html` : `${path}/index.html`;
  };

  const getLocale = (path) => {
    const locales = i18n?.locales?.map((m) => (typeof m === "string" ? { path: m, code: m } : { path: m.path, code: m.codes[0] })) ?? [];
    return locales.find((m) => m.path === path.split("/")[0])?.code ?? i18n?.defaultLocale;
  };

  const createContext = (route, pathname, path, params, props) => {
    const url = new URL(pathname, siteUrl ?? defaultOrigin);
    const unavailable = (name) => () => {
      throw new Error(`Astro.${name} is not available, as '${route.file}' is rendered at build time.`);
    };
    const ignoreCookie = () => host.warn(`Cookies are ignored, as '${route.file}' is rendered at build time.`);

    return {
      url,
      params,
      props,
      site: siteUrl,
      generator: "netpack",
      request: new Request(url),
      response: { status: 200, statusText: "OK", headers: new Headers() },
      locals: {},
      cookies: { get: () => undefined, has: () => false, set: ignoreCookie, delete: ignoreCookie, headers: () => [][Symbol.iterator]() },
      currentLocale: getLocale(path),
      preferredLocale: undefined,
      preferredLocaleList: [],
      routePattern: route.pattern,
      isPrerendered: true,
      redirect: (location, status = 302) => new Response(null, { status, headers: { Location: String(location) } }),
      rewrite: unavailable("rewrite"),
      callAction: unavailable("callAction"),
      getActionResult: () => undefined,
      get clientAddress() {
        return unavailable("clientAddress")();
      },
    };
  };

  const createRedirect = (from, location) => {
    const target = escapeHtml(location);
    const canonical = siteUrl && !/^\w+:/.test(location) ? escapeHtml(new URL(location, siteUrl)) : target;
    return `<!DOCTYPE html><html><head><title>Redirecting to: ${target}</title><meta http-equiv="refresh" content="0;url=${target}"><meta name="robots" content="noindex"><link rel="canonical" href="${canonical}"></head><body><a href="${target}">Redirecting from <code>${escapeHtml(from)}</code> to <code>${target}</code></a></body></html>`;
  };

  const add = (route, name, file) => {
    // The first one is more specific.
    if (!files.has(name)) {
      files.set(name, { name, route: route.file, ...file });
    }
  };

  const addResponse = async (route, name, response, from) => {
    const location = response.headers.get("Location");

    if (location && response.status >= 300 && response.status < 400) {
      add(route, name, { html: createRedirect(from, location) });
    } else {
      add(route, name, { body: Buffer.from(await response.arrayBuffer()).toString("base64") });
    }
  };

  const renderEndpoint = async (route, path, params, props) => {
    const handler = route.module.GET ?? route.module.ALL;

    if (typeof handler !== "function") {
      throw new Error(`'${route.file}' does not export a function called GET, which provides the content of the file.`);
    }

    const context = createContext(route, toUrl(path, true), path, params, props);
    const response = await handler(context);

    if (!(response instanceof Response)) {
      throw new Error(`GET of '${route.file}' has to return a Response.`);
    }

    await addResponse(route, path || "index", response, context.url.pathname);
  };

  const renderPage = async (route, path, params, props) => {
    const component = route.module.default;

    if (!isAstroComponent(component)) {
      throw new Error(`'${route.file}' does not export a component.`);
    }

    const context = createContext(route, toUrl(path), path, params, props);
    // Those of the page are provided per component.
    const { props: _, ...astro } = Object.getOwnPropertyDescriptors(context);
    const result = createResult(Object.defineProperties({}, astro), api);
    const content = await start(component, result, props, {});

    if (content instanceof Response) {
      return addResponse(route, toFile(path), content, context.url.pathname);
    }

    const { value } = await toHtml(result, content);
    const isPartial = Boolean(route.module.partial);
    add(route, toFile(path), { html: isPartial || /^\s*(?:<!--[^]*?-->\s*)*<!doctype/i.test(value) ? value : `<!DOCTYPE html>${value}`, isPartial });
  };

  const renderRoute = async (route) => {
    const { module, isDynamic, isEndpoint } = route;

    if (module.prerender === false) {
      skipped.push(route.file);
      return;
    }

    const renderOne = isEndpoint ? renderEndpoint : renderPage;

    if (!isDynamic) {
      return renderOne(route, getPath(route, {}), {}, {});
    }

    if (typeof module.getStaticPaths !== "function") {
      throw new Error(`'${route.file}' has to export a function called getStaticPaths, as its name contains a parameter.`);
    }

    const paths = await module.getStaticPaths({ paginate: createPaginate(route, (path) => toUrl(path, isEndpoint)), routePattern: route.pattern });

    if (!Array.isArray(paths)) {
      throw new Error(`getStaticPaths() of '${route.file}' has to return an array.`);
    }

    for (const entry of paths.flat(Infinity)) {
      if (!entry?.params || typeof entry.params !== "object") {
        throw new Error(`getStaticPaths() of '${route.file}' has to return objects with 'params'.`);
      }

      const params = Object.fromEntries(Object.entries(entry.params).map(([key, value]) => [key, value == null ? undefined : String(value)]));
      await renderOne(route, getPath(route, entry.params), params, entry.props ?? {});
    }
  };

  const findRenderer = async (name, component, island) => {
    const only = island?.client === "only" && typeof island.value === "string" ? island.value.replace(/^@astrojs\//, "").replace(/-js$/, "") : null;
    const available = Object.keys(renderers);
    const renderer = only ?? (component == null ? null : available.find((m) => checks[m](component)));

    if (!renderer) {
      throw new Error(component == null
        ? `<${name}> has to tell the framework it is made for, e.g. client:only="react".`
        : `<${name}> is not a component of Astro${available.map((m) => `, ${m}`).join("")}. Make sure that the packages of its framework are installed.`);
    }

    if (!available.includes(renderer)) {
      throw new Error(`<${name}> requires the framework '${renderer}', which is not installed.`);
    }

    return { name: renderer, ...(await renderers[renderer]()).default };
  };

  const renderIsland = async (result, renderer, name, component, props, slots, island) => {
    const contents = await renderSlots(result, slots);
    const id = `${renderer.name[0]}${result.islands++}`;
    const own = Object.fromEntries(Object.entries(props).filter(([key]) => !key.startsWith("data-astro-cid-")));
    const html = component == null ? "" : await renderer.render(component, own, contents, { id, isStatic: !island });

    if (!island) {
      return html;
    }

    islands[island.url] = renderer.name;

    if (!result.hasIslands) {
      result.hasIslands = true;
      place(result, "<style>astro-island,astro-slot{display:contents}</style>");
    }

    if (!result.heads.has(renderer.name)) {
      result.heads.add(renderer.name);
      place(result, renderer.getHead?.() ?? "");
    }

    $$script(result, island.url);

    // The framework may not have used it, so the browser cannot find it in the markup.
    const unused = Object.entries(contents)
      .filter(([key]) => !hasSlot(html, key))
      .map(([key, content]) => `<template data-astro-template="${escapeHtml(key)}">${content}</template>`)
      .join("");
    const value = island.value === true || island.client === "only" ? "" : ` value="${escapeHtml(JSON.stringify(island.value))}"`;
    return `<astro-island id="${id}" component="${escapeHtml(island.key)}" client="${island.client}"${value} props="${escapeHtml(serialize(own, name))}"${component == null ? "" : " ssr"}>${html}${unused}</astro-island>`;
  };

  const api = {
    /** Renders a component of another framework, and prepares it for the browser. */
    async renderComponent(result, name, component, props, slots, island) {
      const renderer = await findRenderer(name, component, island);

      if (island?.client === "media" && typeof island.value !== "string") {
        throw new Error(`'client:media' of <${name}> requires a media query, e.g. client:media="(min-width: 600px)".`);
      }

      const hoisted = result.hoisted;
      result.hoisted ??= [];

      try {
        const markup = await renderIsland(result, renderer, name, component, props, slots, island);
        return hoisted ? markup : markup + result.hoisted.join("");
      } finally {
        result.hoisted = hoisted;
      }
    },
  };

  return {
    async render() {
      const routes = pages.map(([file, module]) => createRoute(file, module)).sort(compareRoutes);

      for (const route of routes) {
        try {
          await renderRoute(route);
        } catch (error) {
          errors.push({ route: route.file, message: String(error?.message ?? error), stack: String(error?.stack ?? "") });
        }
      }

      for (const [from, target] of Object.entries(config.redirects ?? {})) {
        const location = typeof target === "string" ? target : target.destination;

        if (from.includes("[")) {
          errors.push({ route: "", message: `The redirect from '${from}' is not possible, as a static site can only have one for a certain page.` });
        } else {
          add({ file: "" }, toFile(trimSlashes(from)), { html: createRedirect(from, location) });
        }
      }

      return { files: [...files.values()], errors, islands, skipped };
    },
  };
}
