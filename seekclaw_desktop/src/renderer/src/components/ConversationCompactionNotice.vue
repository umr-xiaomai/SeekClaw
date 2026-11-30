<script setup lang="ts">
import { ScrollText } from '@lucide/vue'

defineProps<{
  message: string
  pending?: boolean
  detail?: string
}>()
</script>

<template>
  <div class="conversation-compaction-notice" role="status" aria-atomic="true"
    :data-pending="pending ? 'true' : undefined" :title="detail">
    <ScrollText :size="14" aria-hidden="true" />
    <span :class="{ 'thinking-shimmer': pending }">{{ message }}</span>
    <span v-if="detail" class="compaction-detail">{{ detail }}</span>
  </div>
</template>

<style scoped>
.conversation-compaction-notice {
  display: flex;
  align-items: baseline;
  gap: 7px;
  min-height: 27px;
  padding-block: 4px;
  color: var(--text-muted);
  font-size: 13px;
  line-height: 1.45;
}

.conversation-compaction-notice svg { flex: none; align-self: center; }
.conversation-compaction-notice > span { min-width: 0; overflow-wrap: anywhere; }
.compaction-detail { flex: 0 1 auto; opacity: .85; }
</style>
