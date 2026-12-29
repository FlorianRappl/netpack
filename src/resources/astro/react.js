// The content of a component comes from Astro, i.e. is a text that React has to leave alone.
import { Component } from "react";

class Slot extends Component {
  shouldComponentUpdate() {
    return false;
  }

  render() {
    const { create, name, html } = this.props;
    return create("astro-slot", { name, suppressHydrationWarning: true, dangerouslySetInnerHTML: { __html: html } });
  }
}

const toCamelCase = (name) => name.replace(/[-_]([a-z])/g, (_, c) => c.toUpperCase());

export function getProps(create, props, slots) {
  const result = { ...props };

  for (const [name, html] of Object.entries(slots)) {
    const isDefault = name === "default";
    result[isDefault ? "children" : toCamelCase(name)] = create(Slot, { create, html, name: isDefault ? undefined : name });
  }

  return result;
}
