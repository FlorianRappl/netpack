<script setup lang="ts">
import { ref } from "vue";

const props = defineProps({ id: String });
const name = ref("netpack");
</script>

<template>
  <h2 id="title">Details of {{ props.id }}</h2>
  <el-input v-model="name"></el-input>
  <p id="name">{{ name }}</p>
</template>
