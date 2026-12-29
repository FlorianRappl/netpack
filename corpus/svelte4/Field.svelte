<script lang="ts">
  import { createEventDispatcher } from "svelte";

  export let value: string;
  const dispatch = createEventDispatcher<{ clear: void }>();
</script>

<slot name="label" length={value.length} />
<input bind:value />
<b on:click={() => dispatch("clear")}>x</b>
