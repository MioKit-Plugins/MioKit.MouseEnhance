<script setup>
defineProps({
  id: { type: String, required: true },
  title: { type: String, required: true },
});
</script>

<template>
  <section class="settings-group" :aria-labelledby="id">
    <h2 :id="id" class="group-title">{{ title }}</h2>
    <div class="settings-panel">
      <slot />
    </div>
  </section>
</template>
