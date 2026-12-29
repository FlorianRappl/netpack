import { render } from "svelte/server";
import { getProps } from "netpack:astro/svelte";

export default {
  render: async (component, props, slots, { id }) => {
    const { body, head } = await render(component, { props: getProps(props, slots), idPrefix: id });
    return head + body;
  },
};
