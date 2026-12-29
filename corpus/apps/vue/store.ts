import { computed, ref } from "vue";
import { defineStore } from "pinia";

export const useCounter = defineStore("counter", () => {
  const count = ref(0);
  const double = computed(() => count.value * 2);
  const add = () => count.value++;
  return { count, double, add };
});
