<script setup>
defineProps(["name"]);
</script>

<template>
  <slot v-bind="{ name, length: name.length }" extra="!">empty</slot>
</template>
