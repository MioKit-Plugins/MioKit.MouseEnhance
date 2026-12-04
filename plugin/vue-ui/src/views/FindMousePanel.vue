<script setup>
import { computed, reactive, ref } from 'vue';
import { Play } from 'lucide-vue-next';
import { Button } from '@/components/ui/button';
import SettingsGroup from '@/components/SettingsGroup.vue';
import SettingsToggle from '@/components/SettingsToggle.vue';
import SpotlightSample from '@/components/SpotlightSample.vue';

const fields = [
  { field: 'spotlightColor', label: '聚光灯颜色', type: 'color' },
  { field: 'spotlightDiameter', label: '聚光灯直径', min: 48, max: 640, unit: ' px' },
  { field: 'maskOpacity', label: '遮罩强度', min: 0, max: 100, unit: '%' },
  { field: 'glowOpacity', label: '光晕强度', min: 0, max: 100, unit: '%' },
  { field: 'animationDurationMs', label: '动画时长', min: 0, max: 2000, unit: ' ms' },
  { field: 'holdDurationMs', label: '停留时长', min: 100, max: 5000, unit: ' ms' },
];

const props = defineProps({
  settings: { type: Object, required: true },
  ready: Boolean,
  browser: Boolean,
});
const emit = defineEmits(['save', 'preview']);
const sample = ref(null);
const playing = ref(false);
const drafts = reactive({});
const displaySettings = computed(() => ({ ...props.settings, ...drafts }));

function sliderInput(field, event) {
  const value = event.target.type === 'range' ? event.target.valueAsNumber : event.target.value;
  drafts[field] = value;
}

function sliderChange(field, event) {
  sliderInput(field, event);
  emit('save', field, drafts[field]);
  delete drafts[field];
}

function preview() {
  if (props.browser) {
    sample.value.play();
  } else {
    emit('preview');
  }
}

function format(field) {
  const value = displaySettings.value[field.field];
  return field.type === 'color' ? value.toUpperCase() : value + field.unit;
}

function rangeStyle(value, min, max) {
  return { '--range-progress': ((value - min) / (max - min) * 100) + '%' };
}
</script>

<template>
  <SettingsGroup id="spotlight-title" title="聚光灯预览">
    <div class="spotlight-stage">
      <SpotlightSample ref="sample" :settings="displaySettings" :interactive="browser" @playing="playing = $event" />
    </div>
    <div class="preview-actions">
      <p class="control-hint" role="status">
        {{ browser
          ? (playing ? '正在播放浏览器预览。' : '浏览器中模拟双屏聚光灯。')
          : '功能关闭时也可以预览。' }}
      </p>
      <Button type="button" class="settings-button" :disabled="!ready" @click="preview">
        <Play aria-hidden="true" /> 预览效果
      </Button>
    </div>
  </SettingsGroup>

  <div class="spotlight-settings">
    <SettingsGroup id="find-trigger" title="触发方式">
      <SettingsToggle
        id="enabled"
        label="启用寻找鼠标"
        :model-value="settings.enabled"
        :disabled="!ready"
        @update:model-value="$emit('save', 'enabled', $event)"
      />
      <SettingsToggle
        id="doubleCtrlEnabled"
        label="双击 Ctrl"
        description="快速按下并松开同一侧 Ctrl 两次。"
        :model-value="settings.doubleCtrlEnabled"
        :disabled="!ready"
        @update:model-value="$emit('save', 'doubleCtrlEnabled', $event)"
      />
      <SettingsToggle
        id="shakeEnabled"
        label="摇晃鼠标"
        description="快速来回移动，拖动期间暂停识别。"
        :model-value="settings.shakeEnabled"
        :disabled="!ready"
        @update:model-value="$emit('save', 'shakeEnabled', $event)"
      />
      <div class="range-setting shake-threshold">
        <label for="shakeThreshold" class="control-label">摇晃阈值</label>
        <span class="setting-value" aria-hidden="true">{{ displaySettings.shakeThreshold }} 次</span>
        <input
          id="shakeThreshold"
          type="range"
          min="3"
          max="12"
          :value="displaySettings.shakeThreshold"
          :style="rangeStyle(displaySettings.shakeThreshold, 3, 12)"
          :aria-valuetext="displaySettings.shakeThreshold + ' 次'"
          aria-describedby="shake-threshold-hint"
          :disabled="!ready"
          @input="sliderInput('shakeThreshold', $event)"
          @change="sliderChange('shakeThreshold', $event)"
        >
        <p id="shake-threshold-hint" class="control-hint">阈值越低，越容易触发。</p>
      </div>
    </SettingsGroup>
    <SettingsGroup id="find-appearance" title="外观与时间">
      <div class="appearance-grid">
        <div v-for="entry in fields" :key="entry.field" class="range-setting">
          <label :for="entry.field" class="control-label">{{ entry.label }}</label>
          <span class="setting-value" aria-hidden="true">{{ format(entry) }}</span>
          <input
            :id="entry.field"
            :type="entry.type || 'range'"
            :min="entry.min"
            :max="entry.max"
            :value="displaySettings[entry.field]"
            :style="entry.type === 'color' ? undefined : rangeStyle(displaySettings[entry.field], entry.min, entry.max)"
            :aria-valuetext="entry.type ? undefined : format(entry)"
            :disabled="!ready"
            @input="sliderInput(entry.field, $event)"
            @change="sliderChange(entry.field, $event)"
          >
        </div>
      </div>
    </SettingsGroup>
  </div>
</template>
