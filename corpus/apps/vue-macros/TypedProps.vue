<script lang="ts">
export interface Base {
  title: string;
  size?: number;
}
</script>

<script setup lang="ts">
type Kind = "small" | "large";

interface Props extends Base {
  disabled?: boolean;
  tags?: string[];
  kind?: Kind;
  format?: (value: number) => string;
}

const props = withDefaults(defineProps<Props>(), {
  size: 10,
  tags: () => ["none"],
  format: (value: number) => `<${value}>`,
});

const emit = defineEmits<{
  (event: "change", id: number): void;
  (event: "update:size", value: number): void;
}>();

function grow() {
  emit("change", 7);
  emit("update:size", props.size + 1);
}
</script>

<template>
  <button @click="grow">{{ title }} {{ format(size) }} {{ disabled }} {{ tags!.join("+") }} {{ kind ?? "no kind" }}</button>
</template>
