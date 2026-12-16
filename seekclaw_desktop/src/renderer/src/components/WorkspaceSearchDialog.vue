<script setup lang="ts">
import { Archive, ArchiveRestore, MessageSquare, Search, X } from '@lucide/vue'
import { computed, nextTick, ref, watch } from 'vue'
import { vAppOverlay } from '../app-overlay'
import { adjacentSearchIndex, type SearchResult, type SearchScope, type TaskSearchFilter } from '../workspace-search'

const props = defineProps<{
  open: boolean
  scope: SearchScope
  query: string
  taskFilter: TaskSearchFilter
  results: SearchResult[]
  canSearchConversation: boolean
  conversationLoading: boolean
  selectedHitId: string
  restorePending: string
  restoreError: string
}>()
const emit = defineEmits<{
  close: []
  closed: []
  select: [id: string]
  restore: [id: string]
  'update:scope': [scope: SearchScope]
  'update:query': [query: string]
  'update:taskFilter': [filter: TaskSearchFilter]
}>()

const taskFilters = [
  { id: 'active', label: '未归档' },
  { id: 'archived', label: '已归档' },
  { id: 'all', label: '全部' }
] as const

const dialog = ref<HTMLDialogElement | null>(null)
const input = ref<HTMLInputElement | null>(null)
const resultsList = ref<HTMLElement | null>(null)
const highlightedIndex = ref(-1)
const queryModel = computed({
  get: () => props.query,
  set: value => emit('update:query', value)
})

function focusInput(): void {
  input.value?.focus({ preventScroll: true })
}
defineExpose({ focusInput })

function revealHighlighted(): void {
  resultsList.value?.children[highlightedIndex.value]?.scrollIntoView({ block: 'nearest' })
}

watch(() => props.open, async open => {
  if (!open) return
  await nextTick()
  if (!props.open) return
  if (dialog.value && !dialog.value.open) dialog.value.showModal()
  focusInput()
  revealHighlighted()
})

watch([() => props.query, () => props.scope, () => props.open, () => props.taskFilter], () => {
  const selected = props.scope === 'conversation' ? props.results.findIndex(result => result.id === props.selectedHitId) : -1
  highlightedIndex.value = selected >= 0 ? selected : 0
}, { flush: 'post' })

watch(() => props.results.length, length => {
  highlightedIndex.value = length ? Math.min(Math.max(0, highlightedIndex.value), length - 1) : -1
})

function changeScope(scope: SearchScope): void {
  emit('update:scope', scope)
  focusInput()
}

function clearOrClose(): void {
  if (!props.query) {
    emit('close')
    return
  }
  queryModel.value = ''
  focusInput()
}

function selectHighlighted(): void {
  if (!props.open) return
  const result = props.results[highlightedIndex.value]
  if (result) emit('select', result.id)
}

function handleKeydown(event: KeyboardEvent): void {
  if (event.isComposing || event.keyCode === 229) {
    if (event.key === 'Escape') event.stopPropagation()
    return
  }
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    emit('close')
    return
  }
  if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return
  if (event.key === 'Enter' && event.target === input.value) {
    event.preventDefault()
    selectHighlighted()
  } else if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && props.results.length) {
    const onResult = (event.target as Element | null)?.closest('[data-search-result]')
    if (event.target !== input.value && !onResult) return
    event.preventDefault()
    highlightedIndex.value = adjacentSearchIndex(highlightedIndex.value, props.results.length, event.key === 'ArrowDown' ? 1 : -1)
    if (onResult) resultsList.value?.querySelectorAll<HTMLElement>('[data-search-result]')[highlightedIndex.value]?.focus({ preventScroll: true })
    revealHighlighted()
  }
}
</script>

<template>
  <Teleport to="body">
    <Transition name="workspace-search" @after-leave="emit('closed')">
      <dialog v-if="open" v-app-overlay="'modal'" id="workspace-search-dialog" ref="dialog" class="search-backdrop"
        data-search-dialog aria-modal="true" aria-label="搜索" @click.self="emit('close')"
        @cancel.prevent="emit('close')" @keydown="handleKeydown">
        <section class="search-card">
          <div class="search-field" role="search">
            <Search :size="17" :stroke-width="1.7" aria-hidden="true" />
            <input ref="input" v-model="queryModel" data-search-input type="search" autocomplete="off" autofocus
              aria-label="搜索内容" :placeholder="scope === 'global' ? '搜索任务…' : '搜索当前会话…'" />
            <button class="icon-button" type="button" :aria-label="query ? '清除搜索' : '关闭搜索'" :title="query ? '清除搜索' : '关闭搜索'"
              @click="clearOrClose"><X :size="16" aria-hidden="true" /></button>
          </div>

          <div class="search-heading">
            <span>{{ scope === 'global' ? (query.trim() ? '任务' : '最近任务') : '会话消息' }}</span>
            <div v-if="scope === 'global'" class="search-filters" role="group" aria-label="归档状态">
              <button v-for="filter in taskFilters" :key="filter.id" type="button" :data-search-filter="filter.id"
                :aria-pressed="taskFilter === filter.id" @click="emit('update:taskFilter', filter.id)">{{ filter.label }}</button>
            </div>
            <span v-if="scope === 'conversation' && query.trim() && !conversationLoading" data-search-count role="status">{{ results.length }} 条结果</span>
          </div>
          <div class="search-body">
            <p v-if="scope === 'global' && restoreError" class="search-empty" role="alert">{{ restoreError }}</p>
            <ul v-if="results.length" ref="resultsList" class="search-results" :aria-label="scope === 'global' ? '任务结果' : '会话消息结果'">
              <li v-for="(result, index) in results" :key="result.id" class="search-result-row">
                <button type="button" class="search-result" :class="{ 'is-highlighted': highlightedIndex === index }"
                  data-search-result :data-search-hit="scope === 'conversation' ? result.id : undefined"
                  :aria-current="scope === 'conversation' && result.id === selectedHitId ? 'true' : undefined"
                  :title="result.title" :tabindex="index === highlightedIndex ? 0 : -1" @focus="highlightedIndex = index"
                  @click="emit('select', result.id)">
                  <component :is="result.archived ? Archive : MessageSquare" :size="15" :stroke-width="1.7" aria-hidden="true" />
                  <span class="result-title">{{ result.title }}</span>
                  <span v-if="result.detail" class="result-detail">{{ result.detail }}</span>
                  <span v-if="result.archived" class="result-archived">已归档</span>
                </button>
                <button v-if="result.canRestore" type="button" class="icon-button search-restore" data-search-restore
                  :aria-label="`恢复任务 ${result.title}`" title="恢复任务" :aria-disabled="Boolean(restorePending) || undefined"
                  :aria-busy="restorePending === result.id || undefined" @click="!restorePending && emit('restore', result.id)">
                  <ArchiveRestore :size="15" :stroke-width="1.7" aria-hidden="true" />
                </button>
              </li>
            </ul>
            <p v-else class="search-empty" role="status">{{ conversationLoading && scope === 'conversation'
              ? '正在加载会话…' : query.trim() ? '没有匹配的结果' : scope === 'conversation' ? '输入关键词搜索消息'
                : taskFilter === 'archived' ? '暂无已归档任务' : '暂无任务' }}</p>
          </div>

          <footer class="search-scopes" role="group" aria-label="搜索范围">
            <button type="button" data-search-scope="global" :aria-pressed="scope === 'global'" @click="changeScope('global')">全部任务</button>
            <button type="button" data-search-scope="conversation" :aria-pressed="scope === 'conversation'" :disabled="!canSearchConversation"
              @click="changeScope('conversation')">当前会话</button>
          </footer>
        </section>
      </dialog>
    </Transition>
  </Teleport>
</template>

<style scoped>
.search-backdrop {
  position: fixed;
  inset: 0;
  width: 100%;
  height: 100%;
  max-width: none;
  max-height: none;
  margin: 0;
  padding: 24px;
  overflow: hidden;
  border: 0;
  background: transparent;
  color: var(--text);
  font: inherit;
  -webkit-app-region: no-drag;
}
.search-backdrop[open] {
  display: grid;
  place-items: center;
  background: light-dark(rgb(0 0 0 / 23%), rgb(0 0 0 / 42%));
}
.search-backdrop::backdrop { background: transparent; }
.search-card {
  display: flex;
  flex-direction: column;
  width: min(100%, 680px);
  max-height: min(100%, 480px);
  min-height: 0;
  overflow: hidden;
  border: 1px solid var(--border);
  border-radius: var(--radius-dialog);
  background: var(--surface-raised);
  box-shadow: var(--dialog-shadow);
  font-size: 13px;
}
.search-field {
  display: flex;
  flex: none;
  align-items: center;
  gap: 10px;
  padding: 10px 16px;
  border-bottom: 1px solid var(--border);
  color: var(--text-muted);
}
.search-field input {
  flex: 1;
  min-width: 0;
  min-height: 32px;
  padding: 0;
  border: 0;
  outline: 0;
  background: transparent;
  color: var(--text);
  font: inherit;
  font-size: 15px;
}
.search-field:focus-within { border-color: color-mix(in srgb, var(--accent) 40%, var(--border)); }
.search-field input::placeholder { color: var(--text-muted); }
.search-field input::-webkit-search-cancel-button { display: none; }
.search-body { min-height: 0; overflow: auto; padding: 6px; }
.search-heading {
  display: flex;
  flex: none;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 7px 15px 3px;
  color: var(--text-muted);
  font-size: 12px;
}
.search-results { list-style: none; padding: 0; margin: 0; }
.search-result, :is(.search-filters, .search-scopes) button {
  background: transparent;
  border: 0;
  border-radius: var(--radius-control);
  color: var(--text-secondary);
  font: inherit;
}
.search-result {
  display: flex;
  flex: 1;
  align-items: center;
  gap: 9px;
  min-width: 0;
  min-height: 34px;
  padding: 6px 9px;
  text-align: start;
}
.search-result.is-highlighted, .search-result:hover,
:is(.search-filters, .search-scopes) button:is(:hover, [aria-pressed='true']):not(:disabled) {
  background: var(--surface-hover);
  color: var(--text);
}
.search-result svg { flex: none; }
.result-title, .result-detail { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.result-title { flex: 1; }
.result-detail { max-width: 36%; color: var(--text-muted); font-size: 12px; }
.result-archived { flex: none; color: var(--text-muted); font-size: 12px; }
.search-result-row { display: flex; align-items: center; gap: 4px; }
.search-restore { flex: none; }
.search-restore[aria-disabled='true'] { opacity: .5; cursor: default; }
.search-filters { display: flex; flex-wrap: wrap; gap: 2px; }
.search-filters button { padding: 4px 8px; }
.search-empty { padding: 18px 9px; margin: 0; color: var(--text-muted); overflow-wrap: anywhere; }
.search-scopes { display: flex; flex: none; flex-wrap: wrap; gap: 4px; padding: 6px; border-top: 1px solid var(--border); }
.search-scopes button { padding: 5px 10px; }
.search-scopes button:disabled { opacity: .48; }
.search-result:focus-visible, :is(.search-filters, .search-scopes) button:focus-visible { outline: 1px solid var(--accent); outline-offset: -2px; }
.workspace-search-enter-active, .workspace-search-leave-active { transition: opacity 155ms ease; }
.workspace-search-enter-active .search-card, .workspace-search-leave-active .search-card { transition: transform 155ms ease; }
.workspace-search-enter-from, .workspace-search-leave-to { opacity: 0; }
.workspace-search-enter-from .search-card, .workspace-search-leave-to .search-card { transform: translateY(5px) scale(.985); }
@media (prefers-reduced-motion: reduce) {
  .workspace-search-enter-active, .workspace-search-leave-active,
  .workspace-search-enter-active .search-card, .workspace-search-leave-active .search-card { transition: none; }
  .workspace-search-enter-from .search-card, .workspace-search-leave-to .search-card { transform: none; }
}
</style>
