import { hydrate, render } from "preact";
import { create } from "netpack:astro/preact";

export default (element, component, props, slots, { client }) => {
  const attach = client === "only" ? render : hydrate;
  attach(create(component, props, slots), element);
};
