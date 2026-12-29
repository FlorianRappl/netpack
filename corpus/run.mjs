// Runs a bundle in a DOM: node run.mjs <directory> <page or script> [<script that uses it>]
import { readFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { JSDOM } from "jsdom";

const [directory, entry, check] = process.argv.slice(2);
const isPage = entry.endsWith(".html");
const page = isPage ? await readFile(join(directory, entry), "utf8") : '<!doctype html><div id="root"></div>';
const { window } = new JSDOM(page, { url: "http://localhost/", pretendToBeVisual: true });

// Something else than the ones of Node, which do not work together with the DOM.
const replaced = new Set(["Event", "EventTarget", "CustomEvent", "MessageEvent", "FormData", "Blob", "File", "navigator"]);

for (const name of Object.getOwnPropertyNames(window)) {
  if (!(name in globalThis) || replaced.has(name)) {
    const value = window[name];
    // Functions such as `addEventListener`, but not classes.
    const isFunction = typeof value === "function" && !value.prototype;
    Object.defineProperty(globalThis, name, { value: isFunction ? value.bind(window) : value, configurable: true, writable: true });
  }
}

// What jsdom does not have.
window.matchMedia = globalThis.matchMedia = (media) => ({ media, matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {} });
const { getComputedStyle } = window;
window.getComputedStyle = globalThis.getComputedStyle = (element) => getComputedStyle.call(window, element);
globalThis.ResizeObserver ??= window.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
globalThis.EventSource ??= window.EventSource = class { addEventListener() {} close() {} };

globalThis.until = async (condition) => {
  for (let i = 0; i < 500 && !condition(); i++) {
    await new Promise((done) => setTimeout(done, 10));
  }

  if (!condition()) {
    throw new Error(`Timeout while waiting for ${condition}. The page is ${document.body.innerHTML.slice(0, 500)}`);
  }
};

// Those come first, as modules wait until the page is complete.
for (const script of isPage ? document.querySelectorAll("script:not([type]):not([src])") : []) {
  (0, eval)(script.textContent);
}

const scripts = isPage ? [...document.querySelectorAll("script[type=module]")].map((m) => m.getAttribute("src")) : [entry];

for (const script of scripts) {
  await import(pathToFileURL(resolve(directory, script)));
}

if (check) {
  await import(pathToFileURL(resolve(check)));
}

// There may be timers left.
process.exit(0);
