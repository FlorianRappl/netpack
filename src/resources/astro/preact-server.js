import { renderToStringAsync } from "preact-render-to-string";
import { create } from "netpack:astro/preact";

export default {
  render: (component, props, slots) => renderToStringAsync(create(component, props, slots)),
};
