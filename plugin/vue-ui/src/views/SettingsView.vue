<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue';
import { AppWindow, ArrowLeft, Check, ChevronRight, Crosshair, LocateFixed, Monitor, MousePointer2, PanelBottom, Repeat2, Volume2 } from 'lucide-vue-next';
import { Button } from '@/components/ui/button';
import SettingsToggle from '@/components/SettingsToggle.vue';
import CursorWrapPanel from '@/views/CursorWrapPanel.vue';
import FindMousePanel from '@/views/FindMousePanel.vue';
import { createSettingsApi, cursorWrapDefaults, findMouseDefaults, generalDefaults } from '@/api/settings';
import { useBridgeService, useBridgeServiceEvent } from '@/composables/useDotnetBridge';
import '@/settings.css';

const groups = [
  { name: '窗口与桌面', features: [
    { field: 'windowDragEnabled', group: 'general', label: '窗口拖动', icon: AppWindow, page: 'drag' },
    { field: 'volumeScrollEnabled', group: 'general', label: '滚轮调音量', icon: Volume2 },
    { field: 'desktopIconsToggleEnabled', group: 'general', label: '桌面图标', hint: '双击桌面空白处，隐藏或显示图标', icon: Monitor },
    { field: 'taskbarShowDesktopEnabled', group: 'general', label: '显示桌面', hint: '双击任务栏空白处，显示或还原桌面', icon: PanelBottom },
  ] },
  { name: '指针', features: [
    { field: 'enabled', group: 'findMouse', label: '寻找鼠标', hint: '用聚光灯标出指针位置', icon: LocateFixed, page: 'find' },
    { field: 'enabled', group: 'cursorWrap', label: '光标环绕', hint: '指针移出屏幕边缘时，从对侧出现', icon: Repeat2, page: 'wrap' },
  ] },
];

const exclusionFields = [
  { field: 'excludedApps', label: '排除窗口', description: '匹配的窗口不会被拖动或调整大小。' },
  { field: 'modifierExcludedApps', label: '排除修饰键', description: '匹配的前台应用保留 Alt 或 Win 的原有行为。' },
];

const api = createSettingsApi();
const defaults = { general: generalDefaults, findMouse: findMouseDefaults, cursorWrap: cursorWrapDefaults };
const models = reactive({ general: { ...generalDefaults }, findMouse: { ...findMouseDefaults }, cursorWrap: { ...cursorWrapDefaults } });
const committed = { general: { ...generalDefaults }, findMouse: { ...findMouseDefaults }, cursorWrap: { ...cursorWrapDefaults } };
const pending = { general: new Map(), findMouse: new Map(), cursorWrap: new Map() };
const cursorWrapService = useBridgeService('CursorWrapSettings');
const drafts = reactive({ excludedApps: '', modifierExcludedApps: '' });
const active = ref('overview');
const scroller = ref(null);
let overviewScroll = 0;
let feedbackTimer;
const ready = ref(false);
const loading = ref(false);
const saving = ref(0);
const applying = ref(false);
const picking = ref(null);
const status = ref('');
const isError = ref(false);
let tail = Promise.resolve();
let pickSession;

const general = computed(() => models.general);
const hasDrafts = computed(() => exclusionFields.some(({ field }) => drafts[field] !== general.value[field]));

useBridgeServiceEvent(cursorWrapService, 'StateChanged', snapshot => accept('cursorWrap', snapshot));

const canApply = computed(() => ready.value && hasDrafts.value && !applying.value && !picking.value);
const modifier = computed(() => general.value.activationModifier === 'win' ? 'Win' : 'Alt');
const features = groups.flatMap(group => group.features);
const enabledCount = computed(() => features.filter(item => models[item.group][item.field]).length);

function hint(item) {
  if (item.field === 'windowDragEnabled') return modifier.value + ' + 左键拖动，移动窗口';
  if (item.field === 'volumeScrollEnabled') return modifier.value + ' + 滚轮，调整系统音量';
  if (item.group === 'cursorWrap' && models.cursorWrap.enabled) {
    return models.cursorWrap.isActive ? '已激活，指针可从屏幕对侧出现' : '已暂停，可在详情中激活';
  }
  return item.hint;
}

async function activate(page) {
  const previous = active.value;
  if (previous === 'overview') overviewScroll = scroller.value.scrollTop;
  if (pickSession) void cancelPick();
  active.value = page;
  await nextTick();
  scroller.value.scrollTop = page === 'overview' ? overviewScroll : 0;
  const target = page === 'overview' ? document.getElementById('open-' + previous) : scroller.value.querySelector('h1');
  target?.focus({ preventScroll: true });
}

function setStatus(message = '', error = false) {
  clearTimeout(feedbackTimer);
  status.value = message;
  isError.value = error;
  if (message && !error && !loading.value && !picking.value) {
    feedbackTimer = setTimeout(() => { status.value = ''; }, 4000);
  }
}

function accept(group, response) {
  if (!response || typeof response !== 'object') {
    throw new Error('宿主未返回配置。');
  }
  committed[group] = { ...defaults[group], ...response };
  sync(group);
}

function sync(group) {
  for (const field of Object.keys(defaults[group])) {
    if (!pending[group].has(field)) {
      models[group][field] = committed[group][field];
    }
  }
}

async function load() {
  const retry = isError.value;
  loading.value = true;
  setStatus('正在读取设置…');
  try {
    const [generalSettings, findMouseSettings, cursorWrapSettings] = await Promise.all([
      api.general.load(), api.findMouse.load(), api.cursorWrap.load(),
    ]);
    accept('general', generalSettings);
    accept('findMouse', findMouseSettings);
    accept('cursorWrap', cursorWrapSettings);
    for (const { field } of exclusionFields) {
      drafts[field] = models.general[field];
    }
    ready.value = true;
    setStatus();
    if (retry) {
      await nextTick();
      if (document.activeElement === document.body) scroller.value.querySelector('[role="switch"]:enabled')?.focus();
    }
  } catch (error) {
    setStatus(error.message || '无法读取设置。', true);
  } finally {
    loading.value = false;
  }
}

function enqueue(work) {
  saving.value++;
  const job = tail.then(work).finally(() => saving.value--);
  tail = job.catch(() => {});
  return job;
}

function save(group, field, value) {
  models[group][field] = value;
  const ticket = {};
  pending[group].set(field, ticket);
  setStatus();
  void enqueue(async () => {
    try {
      accept(group, await api[group].save(field, value));
      if (!isError.value) {
        setStatus(api.browser ? '已更新预览' : '已保存');
      }
    } catch (error) {
      setStatus('设置未保存。' + (error.message || '请重试。'), true);
    } finally {
      if (pending[group].get(field) === ticket) {
        pending[group].delete(field);
      }
      sync(group);
    }
  });
}

function normalizeExclusion(text) {
  return text.split(/\r?\n/).map(line => line.trim()).filter(Boolean).join('\n');
}

async function applyExclusions() {
  if (!canApply.value) return;
  applying.value = true;
  const snapshot = { ...drafts };
  setStatus();
  try {
    await enqueue(async () => {
      accept('general', await api.applyExclusions(
        normalizeExclusion(snapshot.excludedApps),
        normalizeExclusion(snapshot.modifierExcludedApps),
      ));
      for (const { field } of exclusionFields) {
        if (drafts[field] === snapshot[field]) {
          drafts[field] = models.general[field];
        }
      }
      setStatus('已应用排除列表。');
    });
  } catch (error) {
    setStatus(error.message || '排除列表未应用。', true);
  } finally {
    applying.value = false;
  }
}

async function beginPick(event, field) {
  if (api.browser || !ready.value || pickSession || event.button !== 0 || event.pointerType !== 'mouse') {
    return;
  }
  event.preventDefault();
  const session = {};
  pickSession = session;
  picking.value = field;
  setStatus('拖到目标窗口后松开。按 Esc 取消。');
  try {
    const filename = (await api.pickApplication())?.trim();
    if (pickSession !== session) return;
    if (!filename) {
      setStatus('未选择窗口。');
      return;
    }
    const entries = normalizeExclusion(drafts[field]).split('\n');
    if (entries.some(entry => entry.toLowerCase() === filename.toLowerCase())) {
      setStatus('列表中已有 ' + filename + '。');
      return;
    }
    const before = drafts[field];
    const separator = before && !before.endsWith('\n') ? '\n' : '';
    drafts[field] = before + separator + filename;
    setStatus('已添加 ' + filename + '，应用列表后生效。');
  } catch (error) {
    if (pickSession === session) {
      setStatus(error.message || '无法拾取窗口。', true);
    }
  } finally {
    if (pickSession === session) {
      pickSession = undefined;
      picking.value = null;
    }
  }
}

async function cancelPick() {
  if (!pickSession) return;
  pickSession = undefined;
  picking.value = null;
  try {
    await api.cancelPick();
    if (!pickSession) setStatus('已取消拖选。');
  } catch (error) {
    setStatus(error.message || '无法取消拖选。', true);
  }
}

function handleEscape(event) {
  if (event.key === 'Escape' && pickSession) {
    event.preventDefault();
    void cancelPick();
  }
}

async function previewNative() {
  await tail;
  try {
    await api.preview();
    setStatus('已启动桌面预览。');
  } catch (error) {
    setStatus(error.message || '无法启动桌面预览。', true);
  }
}

function toggleCursorWrap() {
  return enqueue(async () => {
    accept('cursorWrap', await api.toggleCursorWrap());
    setStatus(models.cursorWrap.isActive ? '已激活环绕' : '已暂停环绕');
  });
}

onMounted(() => {
  window.addEventListener('keydown', handleEscape);
  void load();
});

onBeforeUnmount(() => {
  clearTimeout(feedbackTimer);
  window.removeEventListener('keydown', handleEscape);
  if (pickSession) void cancelPick();
});
</script>

<template>
  <div class="settings-shell">
    <header class="app-bar">
      <div class="bar-inner">
        <p class="settings-brand"><MousePointer2 aria-hidden="true" />鼠标增强</p>
        <span v-if="api.browser" class="preview-label" title="更改仅在当前页面生效">本地预览</span>
      </div>
    </header>

    <main ref="scroller" class="settings-scroll">
      <div class="settings-page">
        <template v-if="active === 'overview'">
          <header class="settings-heading overview-heading">
            <h1>功能设置</h1>
            <span class="count">{{ ready ? '已开启 ' + enabledCount + ' / ' + features.length : '等待读取' }}</span>
          </header>
          <section v-for="group in groups" :key="group.name" class="feature-group">
            <h2>{{ group.name }}</h2>
            <div class="settings-panel feature-list">
              <SettingsToggle
                v-for="item in group.features" :id="item.group + '-' + item.field" :key="item.field + item.group"
                :label="item.label" :description="hint(item)" :model-value="models[item.group][item.field]"
                :disabled="!ready" :known="ready" @update:model-value="save(item.group, item.field, $event)"
              >
                <template #icon><component :is="item.icon" aria-hidden="true" /></template>
                <template v-if="item.page" #action>
                  <button :id="'open-' + item.page" class="detail-link" type="button" :title="item.label + '设置'" :aria-label="item.label + '设置'" @click="activate(item.page)">
                    <ChevronRight aria-hidden="true" />
                  </button>
                </template>
              </SettingsToggle>
            </div>
          </section>
          <div class="settings-panel shared-modifier">
            <fieldset class="setting-row setting-modifier" :disabled="!ready">
              <legend class="sr-only">修饰键</legend>
              <div>
                <p class="control-label">共用修饰键</p>
                <p class="control-hint">用于窗口拖动和滚轮调音量。</p>
              </div>
              <div class="modifier-options">
                <label v-for="choice in ['alt', 'win']" :key="choice">
                  <input
                    type="radio"
                    name="activationModifier"
                    :value="choice"
                    :checked="general.activationModifier === choice"
                    @change="save('general', 'activationModifier', choice)"
                  >
                  {{ choice === 'alt' ? 'Alt' : 'Win' }}
                </label>
              </div>
            </fieldset>
          </div>
        </template>

        <template v-else>
          <button class="back-link" type="button" @click="activate('overview')"><ArrowLeft aria-hidden="true" />全部功能</button>
          <template v-if="active === 'drag'">
            <header class="settings-heading"><h1 tabindex="-1">窗口拖动</h1></header>
            <div class="settings-panel">
              <SettingsToggle id="windowDragEnabled" label="启用窗口拖动" :description="modifier + ' + 左键拖动，移动窗口'"
                :model-value="general.windowDragEnabled" :disabled="!ready" :known="ready"
                @update:model-value="save('general', 'windowDragEnabled', $event)" />
              <SettingsToggle id="rightClickResizeEnabled" label="右键调整大小" description="启用窗口拖动后，按住修饰键并用右键拖动即可缩放。"
                :model-value="general.rightClickResizeEnabled" :disabled="!ready || !general.windowDragEnabled" :known="ready"
                @update:model-value="save('general', 'rightClickResizeEnabled', $event)" />
              <SettingsToggle id="preventAltWindowMenu" label="抑制 Alt 窗口菜单" description="启用窗口拖动且修饰键为 Alt 时可用。"
                :model-value="general.preventAltWindowMenu" :disabled="!ready || !general.windowDragEnabled || modifier !== 'Alt'" :known="ready"
                @update:model-value="save('general', 'preventAltWindowMenu', $event)" />
            </div>
            <details class="advanced">
              <summary>排除规则</summary>
              <p class="control-hint editor-note">{{ api.browser ? '每行一条。预览中请手动输入，宿主内可拖选窗口。' : '每行输入一条规则，或按住拖选按钮选择窗口。' }}</p>
              <div class="exclusion-grid">
                <div v-for="{ field, label, description } in exclusionFields" :key="field" class="settings-panel exclusion-editor">
                  <label class="control-label" :for="field">{{ label }}</label>
                  <p :id="field + '-hint'" class="control-hint">{{ description }}</p>
                  <textarea
                    :id="field"
                    v-model="drafts[field]"
                    :disabled="!ready"
                    :aria-describedby="field + '-hint'"
                    rows="3"
                    spellcheck="false"
                    placeholder="每行一个进程名或窗口标题关键字"
                  />
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    :disabled="!ready || api.browser || picking !== null || applying"
                    :aria-label="'拖选窗口添加到' + label"
                    @pointerdown="beginPick($event, field)"
                  >
                    <Crosshair class="size-4" aria-hidden="true" />
                    {{ picking === field ? '正在拖选…' : '按住拖选窗口' }}
                  </Button>
                </div>
              </div>
              <div class="exclusion-actions">
                <Button
                  type="button"
                  :aria-disabled="!canApply"
                  @click="applyExclusions"
                >{{ applying ? '正在应用…' : '应用排除列表' }}</Button>
                <span :class="{ invisible: !hasDrafts || applying }" class="control-hint">有未应用的更改</span>
              </div>
            </details>
          </template>
          <FindMousePanel v-else-if="active === 'find'" :settings="models.findMouse" :ready="ready" :browser="api.browser"
            @save="(field, value) => save('findMouse', field, value)" @preview="previewNative" />
          <CursorWrapPanel v-else :settings="models.cursorWrap" :ready="ready" :toggle-active="toggleCursorWrap"
            @save="(field, value) => save('cursorWrap', field, value)" @error="message => setStatus(message, true)" />
        </template>
      </div>
    </main>

    <footer class="settings-status">
      <div class="bar-inner">
        <p role="status" aria-live="polite" aria-atomic="true" :class="{ 'settings-error': isError }" tabindex="0">
          <Check v-if="status && !isError && !saving && !loading && !picking" aria-hidden="true" />
          {{ saving && !isError ? '正在保存…' : status || (api.browser ? '预览更改仅在当前页面生效' : '开关更改自动保存') }}
        </p>
        <Button v-if="!ready && !loading" variant="outline" size="sm" @click="load">重新读取</Button>
      </div>
    </footer>
  </div>
</template>
