import { createComponent, generateHydrationScript, renderToStringAsync, ssr } from "solid-js/web";

export default {
  getHead: () => generateHydrationScript(),
  render: (component, props, slots, { id }) => {
    const contents = Object.fromEntries(Object.entries(slots).map(([name, html]) => [
      name === "default" ? "children" : name,
      ssr(`<astro-slot${name === "default" ? "" : ` name="${name}"`}>${html}</astro-slot>`),
    ]));
    return renderToStringAsync(() => createComponent(component, { ...props, ...contents }), { renderId: id });
  },
};
