import { hydrate, mount } from "svelte";
import { getProps } from "netpack:astro/svelte";

export default (element, component, props, slots, { client }) => {
  const attach = client === "only" ? mount : hydrate;
  attach(component, { target: element, props: getProps(props, slots) });
};
