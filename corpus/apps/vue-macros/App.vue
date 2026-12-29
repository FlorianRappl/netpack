<script setup lang="ts">
import { reactive, ref } from "vue";
import { Item } from "./types";
import TypedProps from "./TypedProps.vue";
import ModelField from "./ModelField.vue";
import StyledBox from "./StyledBox.vue";
import RuntimeTemplate from "./RuntimeTemplate.vue";

const items = ref<Item[]>([{ id: 1, name: "one" }, { id: 2, name: "two" }]);
const size = ref(1);
const events = ref<string[]>([]);
const text = ref("start");
const firstName = ref("Jane");
const attributes = reactive({ id: "spread", class: "b", "data-x": 1 });
const listeners = { click: () => events.value.push("clicked") };
const vMark = { mounted: (el: HTMLElement, { value }: { value: string }) => el.setAttribute("data-mark", value) };
</script>

<template>
  <typed-props id="defaults" title="A" @change="(id) => events.push('change ' + id)"></typed-props>
  <typed-props id="given" title="B" :size="size" disabled :tags="['x', 'y']" kind="large" @update:size="(value: number) => (size = value)"></typed-props>
  <p id="events">{{ events.join() }}</p>
  <model-field v-model.trim="text" v-model:firstName="firstName"></model-field>
  <p id="models">{{ text }} / {{ firstName }}</p>
  <styled-box></styled-box>
  <a class="a" v-bind="attributes" v-on="listeners" v-mark="'local'">link</a>
  <b v-upper:arg.x.y>global</b>
  <ul>
    <li v-for="({ id, name = 'none' }, index) in items" :key="id">{{ index }}{{ id }}{{ name }}</li>
  </ul>
  <runtime-template :names="items.map((m) => m.name)"><i>slot</i></runtime-template>
</template>
