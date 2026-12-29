// "astro:transitions" is not supported, i.e. the browser loads each page as usual. This way a
// layout that enables them nevertheless works.
import { $$component } from "netpack:astro";

export const ViewTransitions = $$component(async () => null, "ViewTransitions");
export const ClientRouter = ViewTransitions;
export const fade = () => ({});
export const slide = () => ({});
