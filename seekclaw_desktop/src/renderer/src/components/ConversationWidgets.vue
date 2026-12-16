<script setup lang="ts">
import { FileDiff } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { loadTurnDiff, type ToolDiffPreview } from '../conversation-diffs'
import type { ConversationWidget, ToolActivity } from '../types'
import '../conversation-widgets.css'
import ScheduleWidgetCard from './ScheduleWidgetCard.vue'
import ArtifactWidgetCard from './ArtifactWidgetCard.vue'

const props = defineProps<{
  widgets: ConversationWidget[]
  sessionId?: string
  workspace?: string
  diff?: ToolDiffPreview | null
  diffTools?: readonly ToolActivity[]
}>()
const emit = defineEmits<{ openDiffPreview: [preview: ToolDiffPreview, trigger: HTMLButtonElement] }>()
const deferredDiff = computed(() => props.diffTools?.some(tool => tool.historyDiff) ?? false)
const count = computed(() => props.widgets.length + (props.diff || deferredDiff.value ? 1 : 0))
const loading = ref(false)
const failed = ref(false)
let readGeneration = 0
watch(() => props.diffTools, () => {
  readGeneration++
  loading.value = false
  failed.value = false
})
onBeforeUnmount(() => { readGeneration++ })

async function openDiff(event: MouseEvent): Promise<void> {
  const trigger = event.currentTarget
  if (!(trigger instanceof HTMLButtonElement) || loading.value) return
  if (!deferredDiff.value) {
    if (props.diff) emit('openDiffPreview', props.diff, trigger)
    return
  }
  const generation = ++readGeneration
  loading.value = true
  failed.value = false
  try {
    const preview = await loadTurnDiff(props.diffTools ?? [])
    if (generation === readGeneration && preview) emit('openDiffPreview', preview, trigger)
  } catch {
    if (generation === readGeneration) failed.value = true
  } finally {
    if (generation === readGeneration) loading.value = false
  }
}
</script>

<template>
  <div v-if="count" class="conversation-widgets" :class="{ 'is-single': count === 1 }" aria-label="本轮任务与成果">
    <template v-for="widget in widgets" :key="widget.id">
      <ScheduleWidgetCard v-if="widget.kind === 'schedule'" :widget="widget" />
      <ArtifactWidgetCard v-else-if="widget.kind === 'artifact'" :widget="widget" :session-id="sessionId" :workspace="workspace" />
    </template>
    <button v-if="diff || deferredDiff" class="conversation-widget turn-diff-card" type="button"
      :disabled="loading" :aria-busy="loading || undefined" @click="openDiff">
      <FileDiff :size="16" class="turn-diff-icon" aria-hidden="true" />
      <span class="turn-diff-label">
        <strong>{{ loading ? '正在加载代码变更' : failed ? '重试加载代码变更' : '查看代码变更' }}</strong>
        <small v-if="diff && !deferredDiff">{{ diff.fileCount }} 个文件</small>
      </span>
      <span v-if="diff && !deferredDiff && (diff.additions || diff.deletions)" class="turn-diff-stats" :aria-label="`新增 ${diff.additions} 行，删除 ${diff.deletions} 行`">
        <span v-if="diff.additions" class="turn-diff-add" aria-hidden="true">+{{ diff.additions }}</span>
        <span v-if="diff.deletions" class="turn-diff-remove" aria-hidden="true">−{{ diff.deletions }}</span>
      </span>
    </button>
  </div>
</template>

<style scoped>
.conversation-widgets {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 250px), 1fr));
  gap: 10px;
  align-items: stretch;
  margin: 12px 0 6px;
  min-width: 0;
}
.conversation-widgets.is-single > :deep(.artifact-widget),
.conversation-widgets.is-single > .turn-diff-card { max-width: 380px; }
.turn-diff-card {
  display: flex;
  align-self: start;
  align-items: center;
  gap: 9px;
  width: 100%;
  min-height: 46px;
  padding: 7px 10px;
  border-radius: 9px;
  text-align: left;
  cursor: pointer;
}
.turn-diff-card:hover { background: var(--surface-hover); }
.turn-diff-card:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
.turn-diff-icon { flex: none; color: var(--text-secondary); }
.turn-diff-label { flex: 1; min-width: 0; }
.turn-diff-label strong { display: block; font-size: 13px; font-weight: 600; line-height: 1.45; }
.turn-diff-label small { display: block; color: var(--text-muted); font-size: 11px; line-height: 1.4; }
.turn-diff-stats { display: flex; gap: 6px; flex-shrink: 0; font: 11px var(--font-mono); }
.turn-diff-add { color: var(--hl-addition-color); }
.turn-diff-remove { color: var(--hl-deletion-color); }
</style>
