import { createSSRApp, h } from "vue";
import { renderToString } from "vue/server-renderer";
import { getSlots } from "netpack:astro/vue";

export default {
  render: (component, props, slots, { id }) => {
    const app = createSSRApp({ render: () => h(component, props, getSlots(slots)) });
    app.config.idPrefix = id;
    return renderToString(app);
  },
};
