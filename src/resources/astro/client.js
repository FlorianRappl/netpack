// Brings the islands of a page to life ("netpack:astro/client"). For each component there is
// a script that tells how to load it. The element decides when.

import { deserialize } from "netpack:astro/props";

const components = new Map();
const waiting = new Map();

/** Tells how to load a component along with the function that attaches it to its markup. */
export function define(key, load) {
  components.set(key, load);
  waiting.get(key)?.forEach((resolve) => resolve());
  waiting.delete(key);
}

// The scripts of other components may come first.
const whenDefined = (key) => components.has(key)
  ? Promise.resolve()
  : new Promise((resolve) => waiting.set(key, [...(waiting.get(key) ?? []), resolve]));

const directives = {
  load: () => Promise.resolve(),
  only: () => Promise.resolve(),
  idle: (_, options) => new Promise((resolve) => {
    if ("requestIdleCallback" in window) {
      window.requestIdleCallback(resolve, options);
    } else {
      setTimeout(resolve, options?.timeout ?? 200);
    }
  }),
  media: (_, query) => new Promise((resolve) => {
    const list = matchMedia(query);

    if (list.matches) {
      resolve();
    } else {
      list.addEventListener("change", resolve, { once: true });
    }
  }),
  visible: (element, options) => new Promise((resolve) => {
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) {
        observer.disconnect();
        resolve();
      }
    }, options);

    // The element itself does not have a box.
    for (const child of element.children) {
      observer.observe(child);
    }
  }),
};

class Island extends HTMLElement {
  connectedCallback() {
    if (this.isStarted) {
      return;
    }

    this.isStarted = true;
    this.start().catch((error) => console.error(`The component '${this.getAttribute("component")}' could not be started.`, error));
  }

  async start() {
    const key = this.getAttribute("component");
    const client = this.getAttribute("client");
    const value = this.getAttribute("value");
    await directives[client](this, value ? JSON.parse(value) : undefined);
    await whenDefined(key);
    const [component, attach] = await components.get(key)();

    // What is within another island is only final once that one has been started.
    const parent = this.parentElement?.closest("astro-island[ssr]");

    if (parent) {
      await new Promise((resolve) => parent.addEventListener("astro:hydrate", resolve, { once: true }));
    }

    if (!this.isConnected) {
      this.isStarted = false;
      return;
    }

    await attach(this, component, deserialize(this.getAttribute("props")), this.takeSlots(), { client, id: this.id });
    this.removeAttribute("ssr");
    this.dispatchEvent(new CustomEvent("astro:hydrate"));
  }

  takeSlots() {
    const isOwn = (element) => element.closest("astro-island") === this;
    const slots = {};

    for (const slot of this.querySelectorAll("astro-slot")) {
      if (isOwn(slot)) {
        slots[slot.getAttribute("name") ?? "default"] = slot.innerHTML;
      }
    }

    for (const template of this.querySelectorAll("template[data-astro-template]")) {
      if (isOwn(template)) {
        slots[template.getAttribute("data-astro-template")] = template.innerHTML;
        template.remove();
      }
    }

    return slots;
  }
}

if (!customElements.get("astro-island")) {
  customElements.define("astro-island", Island);
}
