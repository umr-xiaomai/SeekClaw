<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import type { ConversationBrowserState } from '../../shared/browser'
import ConversationBrowserPanel from './components/ConversationBrowserPanel.vue'

const api = window.seekclawBrowserWindow!
const state = ref<ConversationBrowserState>()
const theme = window.matchMedia('(prefers-color-scheme: dark)')
let unsubscribe: (() => void) | undefined

function syncTheme() {
  document.documentElement.dataset.theme = theme.matches ? 'dark' : 'light'
}

onMounted(() => {
  syncTheme()
  theme.addEventListener('change', syncTheme)
  unsubscribe = api.onChanged(next => { state.value = next })
  void api.state().then(initial => { state.value ??= initial }).catch(() => undefined)
})

onBeforeUnmount(() => {
  unsubscribe?.()
  theme.removeEventListener('change', syncTheme)
})
</script>

<template>
  <ConversationBrowserPanel v-if="state" :state="state" :browser="api" :open-link="api.openLink"
    standalone @changed="state = $event" />
</template>
