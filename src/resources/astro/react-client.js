import { createElement, startTransition } from "react";
import { createRoot, hydrateRoot } from "react-dom/client";
import { getProps } from "netpack:astro/react";

export default (element, component, props, slots, { client, id }) => {
  const content = createElement(component, getProps(createElement, props, slots));
  const options = { identifierPrefix: id };

  startTransition(() => {
    if (client === "only") {
      createRoot(element, options).render(content);
    } else {
      hydrateRoot(element, content, options);
    }
  });
};
