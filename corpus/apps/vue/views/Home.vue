<script setup lang="ts">
import { computed, ref } from "vue";
import { useCounter } from "../store";

interface Item {
  id: number;
  name: string;
}

const counter = useCounter();
const items = ref<Item[]>([{ id: 1, name: "one" }, { id: 2, name: "two" }]);
const names = computed(() => items.value.map((m) => m.name.toUpperCase()));
</script>

<template>
  <main class="home">
    <h1 :title="names.join()">Home</h1>
    <ul>
      <li v-for="(item, index) in items" :key="item.id" :class="{ first: index === 0 }">{{ item.name }}</li>
    </ul>
    <el-button id="add" type="primary" @click="counter.add">Add</el-button>
    <p v-if="counter.count > 0" id="some">Some</p>
    <p v-else id="none">None</p>
  </main>
</template>

<style scoped>
.home {
  color: rgb(1, 2, 3);
}
</style>
