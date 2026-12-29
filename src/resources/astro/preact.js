// The content of a component comes from Astro, i.e. is a text that Preact has to leave alone.
import { Component, h } from "preact";

class Slot extends Component {
  shouldComponentUpdate() {
    return false;
  }

  render({ name, html }) {
    return h("astro-slot", { name, dangerouslySetInnerHTML: { __html: html } });
  }
}

const toCamelCase = (name) => name.replace(/[-_]([a-z])/g, (_, c) => c.toUpperCase());

export function create(component, props, slots) {
  const result = { ...props };

  for (const [name, html] of Object.entries(slots)) {
    const isDefault = name === "default";
    result[isDefault ? "children" : toCamelCase(name)] = h(Slot, { html, name: isDefault ? undefined : name });
  }

  return h(component, result);
}
