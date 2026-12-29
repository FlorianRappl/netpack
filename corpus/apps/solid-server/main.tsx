import { createResource, Suspense } from "solid-js";
import { isServer, renderToString, renderToStringAsync } from "solid-js/web";
import { Page } from "./Page";

function Later() {
  const [value] = createResource(() => Promise.resolve("loaded"));
  return <Suspense fallback="loading"><b>{value()}</b></Suspense>;
}

console.log(isServer);
console.log(renderToString(() => <Page name="<netpack>" tags={["a", "b"]} />));
console.log((await renderToStringAsync(() => <Later />)).replace(/<script[\s\S]*?<\/script>/g, ""));
