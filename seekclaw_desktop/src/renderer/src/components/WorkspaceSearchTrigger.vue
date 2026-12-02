<script setup lang="ts">
import { Search } from '@lucide/vue'

defineProps<{ expanded: boolean }>()
const emit = defineEmits<{ open: [event: MouseEvent] }>()
</script>

<template>
  <button class="icon-button" data-search-trigger type="button" title="搜索" aria-label="搜索"
    aria-haspopup="dialog" :aria-expanded="expanded" :aria-controls="expanded ? 'workspace-search-dialog' : undefined"
    @click="emit('open', $event)">
    <Search :size="16" :stroke-width="1.7" aria-hidden="true" />
  </button>
</template>
