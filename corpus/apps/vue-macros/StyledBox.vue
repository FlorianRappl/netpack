<script setup>
import { useCssModule } from "vue";
const theme = useCssModule("theme");
</script>

<template>
  <div id="box" class="plain" :class="[$style.box, theme.dark]">styled</div>
</template>

<style module>
.box {
  color: rgb(1, 2, 3);
}
</style>

<style module="theme">
.dark {
  background-color: rgb(4, 5, 6);
}
</style>
