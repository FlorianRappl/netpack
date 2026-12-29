<script lang="ts" generics="T extends { id: number }">
  import type { Snippet } from "svelte";

  const { items, row }: { items: T[]; row: Snippet<[T]> } = $props();
</script>

{#if items.length}
  <ul>
    {#each items as item (item.id)}<li>{@render row(item)}</li>{/each}
  </ul>
{/if}
