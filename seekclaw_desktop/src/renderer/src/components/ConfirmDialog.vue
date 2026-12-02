<script setup lang="ts">
import { CircleAlert, X } from '@lucide/vue'
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { confirmationState, settleConfirmation, type ConfirmationOptions } from '../confirmation'
import AppOverlay from './AppOverlay.vue'

const props = defineProps<{ options?: ConfirmationOptions; confirmDisabled?: boolean }>()
const emit = defineEmits<{ decide: [confirmed: boolean] }>()
const open = computed(() => Boolean(props.options) || confirmationState.open)
const content = computed(() => props.options ?? confirmationState)
const cancelButton = ref<HTMLButtonElement>()

function decide(confirmed: boolean): void {
  if (confirmed && props.confirmDisabled) return
  if (props.options) emit('decide', confirmed)
  else settleConfirmation(confirmed)
}

watch(() => Boolean(props.options), (controlled) => {
  if (controlled) void nextTick(() => cancelButton.value?.focus({ preventScroll: true }))
})

function cancelOnEscape(event: KeyboardEvent): void {
  if (!open.value || event.key !== 'Escape' || event.isComposing) return
  event.preventDefault()
  event.stopImmediatePropagation()
  decide(false)
}

onMounted(() => window.addEventListener('keydown', cancelOnEscape, true))
onUnmounted(() => window.removeEventListener('keydown', cancelOnEscape, true))
</script>

<template>
  <Transition name="modal-fade">
    <AppOverlay kind="modal" v-if="open" class="modal-backdrop confirmation-backdrop" @mousedown.self="decide(false)">
      <section class="confirmation-dialog" role="alertdialog" aria-modal="true" aria-labelledby="confirmation-title" aria-describedby="confirmation-description">
        <header>
          <span class="confirmation-icon" :class="{ danger: content.danger }"><CircleAlert :size="21" /></span>
          <div>
            <h2 id="confirmation-title">{{ content.title }}</h2>
            <slot v-if="options" name="message" description-id="confirmation-description">
              <p id="confirmation-description">{{ content.message }}</p>
            </slot>
            <p v-else id="confirmation-description">{{ content.message }}</p>
          </div>
          <button class="icon-button" title="关闭" aria-label="关闭" @click="decide(false)"><X :size="18" /></button>
        </header>
        <footer>
          <button ref="cancelButton" class="secondary-button" @click="decide(false)">取消</button>
          <button
            class="secondary-button primary-action"
            :class="{ 'confirm-danger': content.danger }"
            :disabled="confirmDisabled"
            @click="decide(true)"
          >{{ content.confirmLabel ?? '确认' }}</button>
        </footer>
      </section>
    </AppOverlay>
  </Transition>
</template>
