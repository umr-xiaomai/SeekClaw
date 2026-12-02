<script setup lang="ts">
import { MAX_ACP_HISTORY_SELECTION, type AcpHistoryOption } from '../../../shared/acp'

defineProps<{
  descriptionId: string
  options: AcpHistoryOption[]
  selected: number[]
  text?: string
  loading: boolean
  error: string
}>()

defineEmits<{ toggle: [messageId: number]; retry: [] }>()
</script>

<template>
  <div class="acp-history-review">
    <fieldset v-if="options.length" class="acp-history-options" :disabled="loading">
      <legend>补充旧轮次 · {{ selected.length }}/{{ MAX_ACP_HISTORY_SELECTION }}</legend>
      <div class="acp-history-choices">
        <label v-for="option in options" :key="option.messageId" class="acp-history-choice">
          <input type="checkbox" :checked="selected.includes(option.messageId)"
            :disabled="selected.length >= MAX_ACP_HISTORY_SELECTION && !selected.includes(option.messageId)"
            @change="$emit('toggle', option.messageId)" />
          <span>{{ option.preview }}</span>
        </label>
      </div>
    </fieldset>
    <p v-if="loading" :id="descriptionId" role="status">正在更新历史预览…</p>
    <div v-else-if="error" :id="descriptionId">
      <p role="alert">{{ error }}</p>
      <button class="secondary-button acp-history-retry" @click="$emit('retry')">重试预览</button>
    </div>
    <p v-else :id="descriptionId" class="acp-history-text" tabindex="0">{{ text }}</p>
  </div>
</template>

<style scoped>
.acp-history-options {
  min-width: 0;
  margin: 12px 0 8px;
  padding: 0;
  border: 0;
}

.acp-history-options legend {
  margin-bottom: 5px;
  color: var(--text-secondary);
  font-size: var(--text-sm, 13px);
}

.acp-history-choices {
  max-height: min(24dvh, 180px);
  overflow: auto;
  overscroll-behavior: contain;
}

.acp-history-choice {
  display: flex;
  align-items: baseline;
  gap: 8px;
  padding: 5px 6px;
  border-radius: var(--radius-sm, 6px);
  font-size: var(--text-sm, 13px);
  overflow-wrap: anywhere;
}

.acp-history-choice:hover { background: var(--surface-subtle); }
.acp-history-choice input { margin: 0; flex: none; accent-color: var(--accent); }
.acp-history-choice:has(input:disabled) { color: var(--text-secondary); }

.acp-history-text {
  max-height: min(40dvh, 340px);
  overflow: auto;
  overscroll-behavior: contain;
  padding: 8px 10px;
  border-radius: var(--radius-sm, 6px);
  background: var(--surface-subtle);
  overflow-wrap: anywhere;
}

.acp-history-retry { margin-top: 8px; }
</style>
