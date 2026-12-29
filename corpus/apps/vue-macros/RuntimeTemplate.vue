<script setup lang="ts">
import { ref } from "vue";
import ListItem from "./Item.vue";

defineProps<{ names: string[] }>();
defineSlots<{ default(): unknown }>();
const count = ref(0);
const vLocal = { mounted: (el: HTMLElement) => el.setAttribute("data-local", "yes") };
</script>

<!-- v-memo and several statements in a handler are up to the compiler of Vue. -->
<template>
  <section id="runtime" v-local v-memo="[count, names]">
    <list-item v-for="name in names" :key="name" :name="name" v-slot="{ name: text, length, extra }">{{ text }}{{ length }}{{ extra }}</list-item>
    <list-item name="x"></list-item>
    <slot></slot>
    <button id="runtime-add" @click="count++; count++">{{ count > 1 && count < 5 ? "some" : "none" }}</button>
  </section>
</template>
