<script setup>
import { Switch } from '@/components/ui/switch';

defineProps({
  id: { type: String, required: true },
  label: { type: String, required: true },
  description: { type: String, default: '' },
  modelValue: Boolean,
  disabled: Boolean,
  known: { type: Boolean, default: true },
});
defineEmits(['update:modelValue']);
</script>

<template>
  <div class="setting-row toggle-row" :class="{ 'has-icon': $slots.icon }">
    <span v-if="$slots.icon" class="feature-icon"><slot name="icon" /></span>
    <div class="row-label">
      <label :id="`${id}-label`" :for="id" class="control-label">{{ label }}</label>
      <p v-if="description" :id="`${id}-hint`" class="control-hint">{{ description }}</p>
    </div>
    <span class="state-label" aria-hidden="true">{{ !known ? '待读取' : disabled ? (modelValue ? '已选' : '未选') : modelValue ? '已开启' : '已关闭' }}</span>
    <Switch
      :id="id"
      :model-value="modelValue"
      :aria-labelledby="`${id}-label`"
      :aria-describedby="description ? `${id}-hint` : undefined"
      :disabled="disabled"
      @update:model-value="$emit('update:modelValue', $event)"
    />
    <slot name="action" />
  </div>
</template>
