import { h } from "vue";

/** The content of a component comes from Astro, i.e. is a text that Vue has to leave alone. */
export const getSlots = (slots) => Object.fromEntries(Object.entries(slots).map(([name, html]) => [
  name,
  () => h("astro-slot", { name: name === "default" ? undefined : name, innerHTML: html }),
]));
