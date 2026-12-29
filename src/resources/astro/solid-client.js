import { createComponent, hydrate, render } from "solid-js/web";

export default (element, component, props, slots, { client, id }) => {
  const contents = {};

  for (const [name, html] of Object.entries(slots)) {
    // Solid uses the elements that are there already.
    let slot = client === "only" ? null : [...element.querySelectorAll("astro-slot")].find((m) => (m.getAttribute("name") ?? "default") === name && m.closest("astro-island") === element);

    if (!slot) {
      slot = document.createElement("astro-slot");
      slot.innerHTML = html;
    }

    contents[name === "default" ? "children" : name] = slot;
  }

  const attach = client === "only" ? render : hydrate;
  attach(() => createComponent(component, { ...props, ...contents }), element, { renderId: id });
};
