<script lang="ts">
  import { writable } from "svelte/store";
  import Field from "./Field.svelte";

  enum Step {
    Small = 1,
    Large = 10,
  }

  export let title: string;
  const total = writable<number>(0);
  let value: string = "abc";
  $: size = (value as string).length;
  $: if (size > 5) $total += Step.Large;
</script>

<h1>{title} %NAME%</h1>
<button on:click={() => ($total += Step.Small)}>{$total}</button>
<Field bind:value on:clear={() => (value = "")}><i slot="label" let:length>{length} {size}</i></Field>

<style>
  h1 {
    color: rgb(4, 5, 6);
  }
</style>
