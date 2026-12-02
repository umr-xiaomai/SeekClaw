<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import { groupConversationTimeline, type ConversationTurn } from './conversation-turns'
import { vAppOverlay } from '../app-overlay'

const props = defineProps<{
  turns: ConversationTurn[]
  activeTurnId?: string
}>()

const emit = defineEmits<{
  selectTurn: [turn: ConversationTurn]
}>()

const timeline = ref<HTMLElement | null>(null)
const track = ref<HTMLElement | null>(null)
const card = ref<HTMLElement | null>(null)
const cardId = useId()
const openId = ref<string | null>(null)
const focusedId = ref<string | null>(null)
const markers = computed(() => groupConversationTimeline(props.turns))
const activeMarker = computed(() => markers.value.find((marker) =>
  marker.turns.some((turn) => turn.id === props.activeTurnId)))
const openMarker = computed(() => markers.value.find((marker) => marker.id === openId.value))
const tabStop = computed(() => focusedId.value ?? activeMarker.value?.id ?? markers.value[0]?.id)

const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
const day = new Intl.DateTimeFormat('zh-CN', { month: 'numeric', day: 'numeric' })
const fullDate = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'medium' })

function dateFor(turn: ConversationTurn): Date | undefined {
  const date = new Date(turn.timestamp ?? NaN)
  return Number.isFinite(date.getTime()) ? date : undefined
}

const cardRows = computed(() => openMarker.value?.turns.map((turn) => ({
  turn,
  date: dateFor(turn),
  excerpt: turn.userText.trim().replace(/\s+/g, ' ')
})) ?? [])

const cardDates = computed(() => {
  const first = cardRows.value[0]?.date
  const last = cardRows.value.at(-1)?.date
  if (!first && !last) return ''
  if (cardRows.value.length === 1) return `${day.format(first)} ${clock.format(first)}`
  const start = first ? `${day.format(first)} ${clock.format(first)}` : '—'
  const end = last ? `${first && first.toDateString() === last.toDateString() ? '' : `${day.format(last)} `}${clock.format(last)}` : '—'
  return `${start} – ${end}`
})

let leaveTimer: ReturnType<typeof setTimeout> | undefined
let anchor: HTMLButtonElement | null = null
let pinned = false
let restoringFocus = false
let resizeObserver: ResizeObserver | undefined

function markerButton(id: string | undefined): HTMLButtonElement | null {
  const index = markers.value.findIndex((marker) => marker.id === id)
  return (track.value?.children.item(index) as HTMLButtonElement | null) ?? null
}

function revealMarker(button: HTMLButtonElement | null): void {
  if (!button || !track.value) return
  const rail = track.value.getBoundingClientRect()
  const marker = button.getBoundingClientRect()
  if (marker.top < rail.top) track.value.scrollTop += marker.top - rail.top
  else if (marker.bottom > rail.bottom) track.value.scrollTop += marker.bottom - rail.bottom
}

function positionCard(): void {
  if (!anchor || !card.value || !track.value) return
  const marker = anchor.getBoundingClientRect()
  const rail = track.value.getBoundingClientRect()
  if (marker.bottom <= rail.top || marker.top >= rail.bottom) {
    closeCard(card.value.contains(document.activeElement))
    return
  }
  const { clientWidth, clientHeight } = document.documentElement
  const margin = 12
  const gap = 8
  const right = marker.right + gap
  const rightSpace = clientWidth - margin - right
  const leftSpace = marker.left - gap - margin
  const openRight = rightSpace >= leftSpace
  // Leave the opener clickable on narrow panes, including when a dot previews on hover.
  const availableWidth = openRight ? rightSpace : leftSpace
  card.value.style.maxWidth = `${Math.max(availableWidth, Math.min(140, clientWidth - 2 * margin))}px`
  const { offsetWidth: width, offsetHeight: height } = card.value
  const left = openRight ? right : marker.left - gap - width
  const top = marker.top + (marker.height - height) / 2
  card.value.style.left = `${Math.max(margin, Math.min(left, clientWidth - width - margin))}px`
  card.value.style.top = `${Math.max(margin, Math.min(top, clientHeight - height - margin))}px`
}

function focusMarker(button: HTMLButtonElement | null): void {
  if (!button?.isConnected) return
  restoringFocus = true
  button.focus({ preventScroll: true })
  restoringFocus = false
}

function closeCard(restoreFocus = false): void {
  clearTimeout(leaveTimer)
  const button = anchor
  openId.value = null
  anchor = null
  pinned = false
  if (card.value?.matches(':popover-open')) card.value.hidePopover()
  if (restoreFocus) focusMarker(button)
}

async function openCard(id: string, button: HTMLButtonElement, pin: boolean, focusRow = false): Promise<void> {
  clearTimeout(leaveTimer)
  const changed = openId.value !== id
  anchor = button
  pinned = pin
  openId.value = id
  await nextTick()
  if (openId.value !== id || !card.value) return
  if (!card.value.matches(':popover-open')) card.value.showPopover()
  if (changed) {
    const list = card.value.querySelector<HTMLElement>('.timeline-popover-list')
    if (list) list.scrollTop = 0
  }
  positionCard()
  if (focusRow) {
    const row = card.value.querySelector<HTMLButtonElement>('.timeline-popover-row[aria-current="location"]')
      ?? card.value.querySelector<HTMLButtonElement>('.timeline-popover-row')
    row?.focus()
  }
}

function onMarkerHover(id: string, event: PointerEvent): void {
  if (event.pointerType === 'touch' || pinned) return
  void openCard(id, event.currentTarget as HTMLButtonElement, false)
}

function cancelPointerLeave(): void {
  clearTimeout(leaveTimer)
}

function onPointerLeave(): void {
  clearTimeout(leaveTimer)
  if (!pinned) leaveTimer = setTimeout(() => closeCard(), 200)
}

function onMarkerFocus(id: string, event: FocusEvent): void {
  const button = event.currentTarget as HTMLButtonElement
  focusedId.value = id
  if (!restoringFocus && button.matches(':focus-visible')) {
    revealMarker(button)
    void openCard(id, button, true)
  }
}

function onMarkerClick(index: number, event: MouseEvent): void {
  const marker = markers.value[index]
  if (!marker) return
  const button = event.currentTarget as HTMLButtonElement
  if (!marker.grouped) {
    selectTurn(marker.turns[0]!, button)
    return
  }
  if (openId.value === marker.id && pinned && event.detail > 0) {
    closeCard()
    return
  }
  void openCard(marker.id, button, true, true)
}

function onMarkerKeydown(index: number, event: KeyboardEvent): void {
  let next: number
  switch (event.key) {
    case 'ArrowUp': next = index - 1; break
    case 'ArrowDown': next = index + 1; break
    case 'Home': next = 0; break
    case 'End': next = markers.value.length - 1; break
    default: return
  }
  event.preventDefault()
  const button = markerButton(markers.value[next]?.id)
  revealMarker(button)
  button?.focus({ preventScroll: true })
}

function onRowKeydown(event: KeyboardEvent): void {
  const rows = [...(card.value?.querySelectorAll<HTMLButtonElement>('.timeline-popover-row') ?? [])]
  const current = rows.indexOf(event.target as HTMLButtonElement)
  if (current < 0) return
  let next: number
  switch (event.key) {
    case 'ArrowUp': next = Math.max(0, current - 1); break
    case 'ArrowDown': next = Math.min(rows.length - 1, current + 1); break
    case 'Home': next = 0; break
    case 'End': next = rows.length - 1; break
    default: return
  }
  event.preventDefault()
  rows[next]?.focus()
}

function onFocusOut(event: FocusEvent): void {
  if (timeline.value?.contains(event.relatedTarget as Node | null)) return
  focusedId.value = null
  if (pinned) closeCard()
}

function onOutsidePointerDown(event: PointerEvent): void {
  if (openId.value && !timeline.value?.contains(event.target as Node)) closeCard()
}

function onEscape(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || !openId.value || event.defaultPrevented) return
  event.preventDefault()
  closeCard(card.value?.contains(document.activeElement))
}

function selectTurn(turn: ConversationTurn, button = anchor): void {
  closeCard()
  focusMarker(button)
  emit('selectTurn', turn)
}

watch(activeMarker, async (marker, previous) => {
  if (marker?.id === previous?.id) return
  await nextTick()
  if (!timeline.value?.contains(document.activeElement) && !openId.value) {
    revealMarker(markerButton(marker?.id))
  }
}, { immediate: true })

watch(markers, (next) => {
  if (focusedId.value && !next.some((marker) => marker.id === focusedId.value)) focusedId.value = null
  if (openId.value && !openMarker.value) closeCard()
})

onMounted(() => {
  window.addEventListener('resize', positionCard)
  document.addEventListener('pointerdown', onOutsidePointerDown)
  document.addEventListener('keydown', onEscape)
  if (timeline.value && typeof ResizeObserver !== 'undefined') {
    resizeObserver = new ResizeObserver(positionCard)
    resizeObserver.observe(timeline.value)
  }
})

watch(card, (element, previous) => {
  if (previous) resizeObserver?.unobserve(previous)
  if (element) resizeObserver?.observe(element)
})

onBeforeUnmount(() => {
  clearTimeout(leaveTimer)
  resizeObserver?.disconnect()
  window.removeEventListener('resize', positionCard)
  document.removeEventListener('pointerdown', onOutsidePointerDown)
  document.removeEventListener('keydown', onEscape)
})
</script>

<template>
  <nav
    v-if="markers.length"
    ref="timeline"
    class="conversation-timeline-wrapper"
    aria-label="对话回溯进度"
    @focusout="onFocusOut"
  >
    <div ref="track" class="timeline-track" @scroll.passive="positionCard">
      <button
        v-for="(marker, index) in markers"
        :key="marker.id"
        type="button"
        class="timeline-node-btn"
        :data-kind="marker.grouped ? 'group' : 'turn'"
        :data-turn-id="marker.id"
        :tabindex="tabStop === marker.id ? 0 : -1"
        :aria-label="marker.heading === marker.range ? marker.range : `${marker.range}：${marker.heading}`"
        :aria-current="activeMarker?.id === marker.id ? 'location' : undefined"
        :data-preview="openId === marker.id || undefined"
        :aria-expanded="marker.grouped ? openId === marker.id : undefined"
        :aria-controls="marker.grouped && openId === marker.id ? cardId : undefined"
        @pointerenter="onMarkerHover(marker.id, $event)"
        @pointerleave="onPointerLeave"
        @focus="onMarkerFocus(marker.id, $event)"
        @keydown="onMarkerKeydown(index, $event)"
        @click.stop="onMarkerClick(index, $event)"
      >
        <span class="timeline-marker" aria-hidden="true" />
      </button>
    </div>

    <div
      v-if="openMarker"
      v-app-overlay="'floating'"
      :id="cardId"
      ref="card"
      popover="manual"
      role="group"
      :aria-labelledby="`${cardId}-heading`"
      class="timeline-popover-card"
      @pointerenter="cancelPointerLeave"
      @pointerleave="onPointerLeave"
    >
      <header class="timeline-popover-header">
        <h2 :id="`${cardId}-heading`" class="timeline-popover-title">{{ openMarker.heading }}</h2>
        <p class="timeline-popover-meta">
          <template v-if="cardDates">{{ cardDates }} · </template>{{ openMarker.range }}<template v-if="openMarker.grouped"> · {{ openMarker.turns.length }} 轮</template>
        </p>
      </header>
      <div class="timeline-popover-list" @keydown="onRowKeydown">
        <button
          v-for="{ turn, date, excerpt } in cardRows"
          :key="turn.id"
          type="button"
          class="timeline-popover-row"
          :data-turn-id="turn.id"
          :tabindex="openMarker.grouped ? undefined : -1"
          :aria-current="turn.id === activeTurnId ? 'location' : undefined"
          :title="excerpt"
          @click.stop="selectTurn(turn)"
        >
          <time v-if="date" :datetime="date.toISOString()" :title="fullDate.format(date)">{{ clock.format(date) }}</time>
          <span v-else aria-label="时间未知">—</span>
          <span class="timeline-popover-excerpt">{{ excerpt }}</span>
        </button>
      </div>
    </div>
  </nav>
</template>
