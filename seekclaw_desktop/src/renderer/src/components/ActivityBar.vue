<script setup lang="ts">
import { Settings } from '@lucide/vue'
import { computed } from 'vue'

const props = defineProps<{ version?: string }>()
const emit = defineEmits<{ openSettings: [] }>()

const version = computed(() => props.version?.trim())
</script>

<template>
  <nav class="sidebar-settings-footer" aria-label="工作区导航">
    <button class="footer-settings" type="button" aria-label="设置" @click="emit('openSettings')">
      <Settings :size="15" :stroke-width="1.7" aria-hidden="true" />
      <span>设置</span>
    </button>
    <span v-if="version" class="footer-version" :title="`v${version}`">v{{ version }}</span>
  </nav>
</template>

<style scoped>
.sidebar-settings-footer {
  display: flex;
  flex: 0 0 auto;
  align-items: center;
  gap: 8px;
  min-height: 40px;
  padding: 7px 10px 2px;
  user-select: none;
}

.footer-settings {
  display: inline-flex;
  flex: 0 0 auto;
  align-items: center;
  gap: 8px;
  height: 32px;
  padding: 0 10px 0 8px;
  border-radius: 8px;
  background: transparent;
  color: var(--text-secondary);
  font-size: var(--text-md);
  line-height: 1;
  transition: background-color 140ms ease, color 140ms ease;
}

.footer-settings:hover {
  background: var(--surface-hover);
  color: var(--text);
}

.footer-version {
  min-width: 0;
  margin-left: auto;
  padding: 5px 8px;
  overflow: hidden;
  color: var(--text-muted);
  font-size: var(--text-sm);
  font-variant-numeric: tabular-nums;
  line-height: 1;
  text-overflow: ellipsis;
  white-space: nowrap;
}
</style>
