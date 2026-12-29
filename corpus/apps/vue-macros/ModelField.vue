<script setup lang="ts">
const [model, modifiers] = defineModel<string>({ required: true, set: (value) => value + suffix });
const firstName = defineModel<string>("firstName", { default: "nobody" });
const missing = defineModel("missing", { default: "default" });
const suffix = "!";
</script>

<template>
  <input id="model" v-model="model" />
  <input id="first" v-model="firstName" />
  <span id="modifiers">{{ Object.keys(modifiers).join() }} {{ missing }}</span>
</template>
