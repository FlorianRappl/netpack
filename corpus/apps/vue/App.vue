<script setup lang="ts">
import { useCounter } from "./store";

const counter = useCounter();
</script>

<template>
  <nav>
    <router-link to="/details/7">Details</router-link>
    <span id="total">{{ counter.count }} / {{ counter.double }}</span>
  </nav>
  <router-view />
</template>
