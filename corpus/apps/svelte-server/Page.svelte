<script lang="ts">
  import { cart } from "./cart.svelte";

  interface User {
    name: string;
    tags: string[];
  }

  let { user }: { user: User } = $props();
  const count = $derived(user.tags.length + cart.size);
</script>

<svelte:head><title>{user.name}</title></svelte:head>

<h1 onclick={() => cart.size++}>{user.name} {count}</h1>
{#each user.tags as tag, i}<b>{i}{tag}</b>{/each}

<style>
  h1 {
    color: red;
  }
</style>
