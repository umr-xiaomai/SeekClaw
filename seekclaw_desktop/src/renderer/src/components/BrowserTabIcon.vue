<script setup lang="ts">
import { Globe2 } from '@lucide/vue'
import { ref, watch } from 'vue'

const props = defineProps<{
  agentControlled?: boolean
  faviconUrl?: string
}>()

const faviconFailed = ref(false)
watch(() => props.faviconUrl, () => { faviconFailed.value = false })
</script>

<template>
  <svg v-if="agentControlled" class="browser-tab-icon browser-tab-agent-icon" viewBox="0 0 24 30" aria-hidden="true">
    <path d="M3 2.5 3 24l5.4-5.3 4.4 9 4.6-2.3-4.4-8.6 8.4-1.1Z"
      fill="#151a24" stroke="#f1f5ff" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" />
  </svg>
  <img v-else-if="faviconUrl && !faviconFailed" :key="faviconUrl" :src="faviconUrl"
    class="browser-tab-icon browser-tab-favicon" alt="" draggable="false" referrerpolicy="no-referrer"
    @error="faviconFailed = true">
  <Globe2 v-else class="browser-tab-icon browser-tab-fallback-icon" :size="14" :stroke-width="1.7" aria-hidden="true" />
</template>

<style scoped>
.browser-tab-icon {
  flex: none;
  width: 14px;
  height: 14px;
  object-fit: contain;
}

.browser-tab-agent-icon {
  filter: drop-shadow(0 0 2px #80b9ff) drop-shadow(0 0 3px #b6dcff);
}
</style>
