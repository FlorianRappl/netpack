import { createRawSnippet } from "svelte";

/** The content of a component comes from Astro, i.e. is a text that Svelte has to leave alone.
 * It is available as a snippet as well as for the former `<slot />`. */
export function getProps(props, slots) {
  const result = { ...props };
  const legacy = {};

  for (const [name, html] of Object.entries(slots)) {
    const isDefault = name === "default";
    const attribute = isDefault ? "" : ` name="${name}"`;
    result[isDefault ? "children" : name] = createRawSnippet(() => ({ render: () => `<astro-slot${attribute}>${html}</astro-slot>` }));
    legacy[name] = isDefault ? true : result[name];
  }

  return { ...result, $$slots: legacy };
}
