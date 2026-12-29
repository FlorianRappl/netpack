<script module lang="ts">
  let instances = 0;
</script>

<script lang="ts">
  import { fade } from "svelte/transition";
  import { writable, type Writable } from "svelte/store";
  import List from "./List.svelte";
  import { Status, Tasks, type Task } from "./store.svelte";

  type Props = { title: string; names?: string[] };
  const { title, names = ["one", "two"] }: Props = $props();
  const tasks = new Tasks(names);
  const clicks: Writable<number> = writable(0);
  let name = $state<string>("");
  let isLong = $derived((name as string).length > 3);
  instances++;

  function add(event: SubmitEvent) {
    event.preventDefault();
    tasks.add(name);
    name = "";
    $clicks += 1;
  }

  const toggle = (task: Task) => (task.status = task.status === Status.Open ? Status.Done : Status.Open);
</script>

<svelte:head><meta name="app" content={title} /></svelte:head>

<h1 class="title">{title} <small>{tasks.open}/{tasks.items.length}</small></h1>

<form onsubmit={add}>
  <input bind:value={name} class:long={isLong} />
  <button>Add {$clicks satisfies number}</button>
</form>

<List items={tasks.items}>
  {#snippet row(task: Task)}
    <button class="task" data-status={task.status} onclick={() => toggle(task)} in:fade={{ duration: 0 }}>{task.name}</button>
  {/snippet}
</List>
<p id="instances">{instances}</p>

<style>
  .title {
    color: @accent;
  }
</style>
