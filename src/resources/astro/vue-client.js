import { createApp, createSSRApp, h } from "vue";
import { getSlots } from "netpack:astro/vue";

export default (element, component, props, slots, { client, id }) => {
  const create = client === "only" ? createApp : createSSRApp;
  const app = create({ render: () => h(component, props, getSlots(slots)) });
  app.config.idPrefix = id;
  app.mount(element, client !== "only");
};
