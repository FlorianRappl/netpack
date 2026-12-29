import { createElement } from "react";
import { renderToPipeableStream } from "react-dom/server";
import { Writable } from "node:stream";
import { getProps } from "netpack:astro/react";

const renderToString = (element, options) => new Promise((resolve, reject) => {
  const chunks = [];
  const target = new Writable({
    write(chunk, _, next) {
      chunks.push(Buffer.from(chunk));
      next();
    },
    final(next) {
      resolve(Buffer.concat(chunks).toString("utf8"));
      next();
    },
  });
  const stream = renderToPipeableStream(element, { ...options, onError: reject, onAllReady: () => stream.pipe(target) });
});

export default {
  render: (component, props, slots, { id }) => renderToString(createElement(component, getProps(createElement, props, slots)), { identifierPrefix: id }),
};
