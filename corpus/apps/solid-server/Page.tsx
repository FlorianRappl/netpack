import { createSignal, For, Show } from "solid-js";

export function Page(props: { name: string; tags: string[] }) {
  const [count, setCount] = createSignal<number>(1);
  return (
    <main class="page" title={props.name}>
      <h1 onClick={() => setCount(count() + 1)}>{props.name} {count()}</h1>
      <Show when={props.tags.length > 1}>
        <For each={props.tags}>{(tag) => <b>{tag}</b>}</For>
      </Show>
    </main>
  );
}
