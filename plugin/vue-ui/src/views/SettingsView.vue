<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue';
import { useMediaQuery } from '@vueuse/core';
import { AppWindow, Check, CircleAlert, Crosshair, LoaderCircle, LocateFixed, PanelsTopLeft, Repeat2, Volume2 } from 'lucide-vue-next';
import pluginIcon from '../../../Assets/icon.png';
import { Button } from '@/components/ui/button';
import SettingsGroup from '@/components/SettingsGroup.vue';
import SettingsToggle from '@/components/SettingsToggle.vue';
import CursorWrapPanel from '@/views/CursorWrapPanel.vue';
import FindMousePanel from '@/views/FindMousePanel.vue';
import { createSettingsApi, cursorWrapDefaults, findMouseDefaults, generalDefaults } from '@/api/settings';
import { useBridgeService, useBridgeServiceEvent } from '@/composables/useDotnetBridge';
import '@/settings.css';

const sections = [
  { id: 'drag', label: '窗口拖动', icon: AppWindow, description: '按住修饰键，在窗口任意位置拖动或调整大小。' },
  { id: 'volume', label: '滚轮音量', icon: Volume2, description: '用鼠标滚轮调节系统音量。' },
  { id: 'desktop', label: '桌面与任务栏', icon: PanelsTopLeft, description: '设置桌面和任务栏空白处的双击操作。' },
  { id: 'find-mouse', label: '寻找鼠标', icon: LocateFixed, description: '通过全局手势唤出跟随指针的聚光灯。' },
  { id: 'cursor-wrap', label: '光标环绕', icon: Repeat2, description: '让指针从屏幕的一侧移到对侧。' },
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
const generalService = useBridgeService('MouseEnhanceSettings');
const cursorWrapService = useBridgeService('CursorWrapSettings');
const drafts = reactive({ excludedApps: '', modifierExcludedApps: '' });
const active = ref('drag');
const wideLayout = useMediaQuery('(min-width: 768px)');
const viewport = ref(null);
const ready = ref(false);
const loading = ref(false);
const saving = ref(0);
const applying = ref(false);
const picking = ref(null);
const pickTarget = ref(null);
const status = ref('');
const isError = ref(false);
let tail = Promise.resolve();
let pickSession;
let nextPickId = 0;

const general = computed(() => models.general);
const currentSection = computed(() => sections.find(section => section.id === active.value));
const hasDrafts = computed(() => exclusionFields.some(({ field }) => drafts[field] !== general.value[field]));
const working = computed(() => loading.value || (saving.value > 0 && !isError.value));
const statusText = computed(() => {
  if (picking.value && !isError.value) {
    return pickTarget.value
      ? '松开以添加 ' + pickTarget.value
      : '拖到目标窗口后松开，按 Esc 取消。';
  }
  if (saving.value && !isError.value) return '正在保存…';
  if (status.value || !ready.value) return status.value;
  return api.browser ? '浏览器预览 · 设置仅在当前页面生效' : '常规设置会自动保存';
});

useBridgeServiceEvent(generalService, 'WindowDragEnabledChanged', enabled => {
  if (typeof enabled !== 'boolean') return;
  committed.general.windowDragEnabled = enabled;
  sync('general');
});
useBridgeServiceEvent(generalService, 'PickTargetChanged', target => {
  if (pickSession && pickSession.id === target?.requestId && !pickSession.canceled) {
    pickTarget.value = target.process;
  }
});
useBridgeServiceEvent(cursorWrapService, 'StateChanged', snapshot => accept('cursorWrap', snapshot));

function activate(id, focus = false) {
  const changed = active.value !== id;
  if (changed && pickSession) {
    void cancelPick();
  }
  active.value = id;
  void nextTick(() => {
    if (changed) viewport.value?.scrollTo({ top: 0, left: 0 });
    const tab = document.getElementById('tab-' + id);
    if (focus) tab?.focus({ preventScroll: true });
    tab?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  });
}

function navigateByKey(event) {
  const index = sections.findIndex(section => section.id === active.value);
  let next;
  switch (event.key) {
    case 'ArrowDown':
    case 'ArrowRight':
      next = (index + 1) % sections.length;
      break;
    case 'ArrowUp':
    case 'ArrowLeft':
      next = (index + sections.length - 1) % sections.length;
      break;
    case 'Home':
      next = 0;
      break;
    case 'End':
      next = sections.length - 1;
      break;
    default:
      return;
  }
  event.preventDefault();
  activate(sections[next].id, true);
}

function setStatus(message = '', error = false) {
  status.value = message;
  isError.value = error;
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
        setStatus('已保存。');
      }
    } catch (error) {
      setStatus(error.message || '设置未保存。', true);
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
  if (applying.value) return;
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
  const session = { id: ++nextPickId, canceled: false };
  pickSession = session;
  picking.value = field;
  setStatus();
  try {
    const filename = (await api.pickApplication(session.id))?.trim();
    if (pickSession !== session || session.canceled) return;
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
    if (pickSession === session && !session.canceled) {
      setStatus(error.message || '无法拾取窗口。', true);
    }
  } finally {
    if (pickSession === session) {
      pickSession = undefined;
      picking.value = null;
      pickTarget.value = null;
    }
  }
}

async function cancelPick() {
  const session = pickSession;
  if (!session || session.canceled) return;
  session.canceled = true;
  picking.value = null;
  pickTarget.value = null;
  setStatus('已取消拖选。');
  try {
    await api.cancelPick(session.id);
  } catch (error) {
    if (nextPickId === session.id) setStatus(error.message || '无法取消拖选。', true);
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
  });
}

onMounted(() => {
  window.addEventListener('keydown', handleEscape);
  void load();
});

onBeforeUnmount(() => {
  window.removeEventListener('keydown', handleEscape);
  if (pickSession) void cancelPick();
});
</script>

<template>
  <div class="settings-shell">
    <aside class="row-start-1 flex min-h-0 min-w-0 flex-col border-b border-border/80 bg-card/60 backdrop-blur-md md:row-span-2 md:border-r md:border-b-0">
      <div class="flex shrink-0 items-center gap-3 px-4 py-4 md:px-5">
        <img :src="pluginIcon" alt="" class="brand-icon size-9 shrink-0 rounded-[4px] object-cover" />
        <div class="min-w-0">
          <p class="truncate text-sm font-semibold text-foreground">鼠标增强</p>
          <p class="text-xs text-muted-foreground">MioKit 插件设置</p>
        </div>
      </div>
      <div
        class="flex min-h-0 gap-1 overflow-x-auto px-3 pb-3 md:flex-1 md:flex-col md:overflow-x-hidden md:overflow-y-auto md:pb-4"
        role="tablist"
        aria-label="设置分类"
        :aria-orientation="wideLayout ? 'vertical' : 'horizontal'"
        @keydown="navigateByKey"
      >
        <button
          v-for="section in sections"
          :id="'tab-' + section.id"
          :key="section.id"
          type="button"
          role="tab"
          class="settings-tab"
          :aria-selected="active === section.id"
          :aria-controls="active === section.id ? 'panel-' + section.id : undefined"
          :tabindex="active === section.id ? 0 : -1"
          @click="activate(section.id)"
        >
          <span class="settings-tab-icon" aria-hidden="true">
            <component :is="section.icon" class="size-3.5" />
          </span>
          <span class="whitespace-nowrap pr-2">{{ section.label }}</span>
        </button>
      </div>
    </aside>

    <main class="settings-main flex min-h-0 min-w-0 flex-col overflow-hidden">
      <header class="relative shrink-0 border-b border-border/70 bg-background/80 px-4 py-4 backdrop-blur-sm md:px-5">
        <div
          class="pointer-events-none absolute inset-x-0 bottom-0 h-px bg-gradient-to-r from-transparent via-primary/30 to-transparent"
          aria-hidden="true"
        />
        <h1 class="text-xl font-semibold tracking-tight text-foreground">{{ currentSection.label }}</h1>
        <p class="mt-1 text-sm text-muted-foreground">{{ currentSection.description }}</p>
      </header>

      <section
        :id="'panel-' + active"
        ref="viewport"
        role="tabpanel"
        :aria-labelledby="'tab-' + active"
        :aria-busy="loading"
        class="settings-content settings-viewport min-h-0 flex-1 overflow-auto"
      >
        <template v-if="active === 'drag' || active === 'volume'">
          <SettingsGroup id="mouse-operation" title="操作设置">
            <SettingsToggle
              v-if="active === 'drag'"
              id="windowDragEnabled"
              label="启用窗口拖动"
              description="按住修饰键并用鼠标左键拖动窗口。"
              :model-value="general.windowDragEnabled"
              :disabled="!ready"
              @update:model-value="save('general', 'windowDragEnabled', $event)"
            />
            <SettingsToggle
              v-else
              id="volumeScrollEnabled"
              label="启用滚轮调音量"
              description="按住修饰键时，滚轮调整音量。"
              :model-value="general.volumeScrollEnabled"
              :disabled="!ready"
              @update:model-value="save('general', 'volumeScrollEnabled', $event)"
            />

            <fieldset class="setting-row setting-modifier" :disabled="!ready">
              <legend class="sr-only">修饰键</legend>
              <div>
                <p class="control-label">修饰键</p>
                <p class="control-hint">窗口拖动和滚轮音量使用同一个修饰键。</p>
              </div>
              <div class="modifier-options">
                <label v-for="choice in ['alt', 'win']" :key="choice">
                  <input
                    type="radio"
                    :name="active + '-modifier'"
                    :value="choice"
                    :checked="general.activationModifier === choice"
                    @change="save('general', 'activationModifier', choice)"
                  >
                  {{ choice === 'alt' ? 'Alt' : 'Win' }}
                </label>
              </div>
            </fieldset>

            <template v-if="active === 'drag'">
              <SettingsToggle
                id="rightClickResizeEnabled"
                label="右键调整大小"
                description="按住修饰键并用右键拖动窗口边缘。"
                :model-value="general.rightClickResizeEnabled"
                :disabled="!ready"
                @update:model-value="save('general', 'rightClickResizeEnabled', $event)"
              />
              <SettingsToggle
                id="preventAltWindowMenu"
                label="阻止 Alt 打开窗口菜单"
                :model-value="general.preventAltWindowMenu"
                :disabled="!ready"
                @update:model-value="save('general', 'preventAltWindowMenu', $event)"
              />
            </template>
          </SettingsGroup>

          <SettingsGroup v-if="active === 'drag'" id="exclusion-title" title="排除列表">
            <div class="exclusion-grid">
              <div v-for="{ field, label, description } in exclusionFields" :key="field" class="exclusion-editor">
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
              <span class="control-hint">
                {{ hasDrafts ? '有未应用的更改' : '编辑后点击应用，排除列表才会生效。' }}
              </span>
              <Button
                type="button"
                :disabled="!ready || !hasDrafts || applying || picking !== null"
                @click="applyExclusions"
              >{{ applying ? '正在应用…' : '应用排除列表' }}</Button>
            </div>
          </SettingsGroup>
        </template>

        <SettingsGroup v-else-if="active === 'desktop'" id="desktop-actions" title="双击操作">
            <SettingsToggle
              id="desktopIconsToggleEnabled"
              label="双击桌面切换图标"
              description="双击桌面空白处，隐藏或显示桌面图标。"
              :model-value="general.desktopIconsToggleEnabled"
              :disabled="!ready"
              @update:model-value="save('general', 'desktopIconsToggleEnabled', $event)"
            />
            <SettingsToggle
              id="taskbarShowDesktopEnabled"
              label="双击任务栏显示桌面"
              description="双击任务栏空白处，显示或还原桌面。"
              :model-value="general.taskbarShowDesktopEnabled"
              :disabled="!ready"
              @update:model-value="save('general', 'taskbarShowDesktopEnabled', $event)"
            />
        </SettingsGroup>

        <FindMousePanel
          v-else-if="active === 'find-mouse'"
          :settings="models.findMouse"
          :ready="ready"
          :browser="api.browser"
          @save="(field, value) => save('findMouse', field, value)"
          @preview="previewNative"
        />

        <CursorWrapPanel
          v-else
          :settings="models.cursorWrap"
          :ready="ready"
          :toggle-active="toggleCursorWrap"
          @save="(field, value) => save('cursorWrap', field, value)"
          @error="message => setStatus(message, true)"
        />
      </section>
    </main>

    <footer class="settings-status">
      <p role="status" :class="{ 'settings-error': isError }">
        <CircleAlert v-if="isError" class="size-4 shrink-0" aria-hidden="true" />
        <Crosshair v-else-if="picking" class="size-4 shrink-0" aria-hidden="true" />
        <LoaderCircle v-else-if="working" class="size-4 shrink-0 motion-safe:animate-spin" aria-hidden="true" />
        <Check v-else-if="ready" class="size-4 shrink-0" aria-hidden="true" />
        <span>{{ statusText }}</span>
      </p>
      <Button v-if="picking" type="button" variant="outline" size="sm" @click="cancelPick">取消拖选</Button>
      <Button v-if="!ready && !loading" type="button" variant="outline" size="sm" @click="load">重新读取</Button>
    </footer>
  </div>
</template>
