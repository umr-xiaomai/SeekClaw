<script setup lang="ts">
import { PanelRightClose, X } from '@lucide/vue'
import { ref } from 'vue'

withDefaults(defineProps<{
  mode?: 'dock' | 'dialog'
  title?: string
  closeLabel?: string
  collapseLabel?: string
  resizeLabel?: string
}>(), { mode: 'dock' })

const emit = defineEmits<{
  close: []
  collapse: []
  resizeStart: [event: PointerEvent]
  resizeReset: []
}>()
const element = ref<HTMLElement | null>(null)
defineExpose({ element })
</script>

<template>
  <component :is="mode === 'dock' ? 'aside' : 'section'" ref="element" class="workspace-side-panel"
    :class="{ 'workspace-dock': mode === 'dock' }">
    <slot name="resize">
      <div v-if="resizeLabel" class="workspace-side-panel-resize" role="separator"
        :aria-label="resizeLabel" aria-orientation="vertical"
        @pointerdown="emit('resizeStart', $event)" @dblclick="emit('resizeReset')" />
    </slot>
    <header class="workspace-side-panel-header">
      <div class="workspace-side-panel-heading">
        <slot name="header"><h2 v-if="title" :title="title">{{ title }}</h2></slot>
      </div>
      <div v-if="$slots.actions || closeLabel || collapseLabel" class="workspace-side-panel-actions">
        <slot name="actions" />
        <button v-if="collapseLabel" type="button" class="workspace-side-panel-dismiss"
          :title="collapseLabel" :aria-label="collapseLabel" @click="emit('collapse')">
          <PanelRightClose :size="16" aria-hidden="true" />
        </button>
        <button v-if="closeLabel" type="button" class="workspace-side-panel-dismiss"
          :title="closeLabel" :aria-label="closeLabel" @click="emit('close')">
          <X :size="16" aria-hidden="true" />
        </button>
      </div>
    </header>
    <slot />
  </component>
</template>

<style scoped>
.workspace-side-panel {
  position: relative;
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow: hidden;
  color: var(--text);
  background: var(--workspace-dock, var(--surface));
  container-type: inline-size;
}

.workspace-side-panel.workspace-dock {
  z-index: 6;
  flex: 0 0 auto;
  width: min(var(--workspace-panel-width, 520px), 100%);
  height: 100%;
  border-inline-start: 1px solid var(--workspace-divider, var(--border));
}

.workspace-side-panel-header {
  display: flex;
  align-items: center;
  flex: none;
  gap: 6px;
  min-height: var(--workspace-dock-header, 40px);
  padding: 4px 8px 4px 12px;
  border-bottom: 1px solid var(--workspace-divider, var(--border));
  background: var(--workspace-canvas, var(--surface));
}

.workspace-side-panel-heading,
.workspace-side-panel-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  -webkit-app-region: no-drag;
}

.workspace-side-panel-heading { flex: 1; min-width: 0; }
.workspace-side-panel-heading h2,
.workspace-side-panel-heading :slotted(h2) {
  min-width: 0;
  margin: 0;
  overflow: hidden;
  font-size: 13px;
  font-weight: var(--font-weight-medium, 550);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.workspace-side-panel-actions { flex: none; gap: 4px; }

.workspace-side-panel-dismiss {
  display: grid;
  place-items: center;
  flex: none;
  width: 28px;
  height: 28px;
  padding: 0;
  border: 0;
  border-radius: 7px;
  color: var(--text-secondary);
  background: transparent;
  cursor: pointer;
}
.workspace-side-panel-dismiss:hover { color: var(--text); background: var(--surface-hover); }
.workspace-side-panel-dismiss:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }

.workspace-side-panel-resize {
  position: absolute;
  z-index: 10;
  inset: 0 auto 0 0;
  width: 8px;
  touch-action: none;
  cursor: col-resize;
  -webkit-app-region: no-drag;
}
.workspace-side-panel-resize::after {
  position: absolute;
  inset: 50% auto auto 2px;
  width: 2px;
  height: 34px;
  border-radius: 2px;
  background: var(--accent);
  content: '';
  opacity: 0;
  transform: translateY(-50%);
  transition: opacity 140ms ease;
}
.workspace-side-panel-resize:is(:hover, :active)::after,
.workspace-side-panel.is-resizing .workspace-side-panel-resize::after { opacity: 1; }

@media (prefers-reduced-motion: reduce) {
  .workspace-side-panel-resize::after { transition: none; }
}
</style>
