import { render } from "svelte/server";
import Page from "./Page.svelte";

const { head, body } = render(Page, { props: { user: { name: "<netpack>", tags: ["a", "b"] } } });
console.log(head.replace(/<!--.*?-->/g, ""));
console.log(body.replace(/<!--.*?-->/g, ""));
