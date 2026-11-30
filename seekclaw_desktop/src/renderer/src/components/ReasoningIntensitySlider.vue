<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ReasoningLevel } from '../types'

const props = defineProps<{
  count: number
  index: number
  level: ReasoningLevel
  previewLevel?: ReasoningLevel
  label: string
  hasUltra: boolean
  active: boolean
  disabled?: boolean
}>()

const emit = defineEmits<{
  change: [index: number]
  preview: [index: number | null]
}>()

const track = ref<HTMLElement | null>(null)
const range = ref<HTMLInputElement | null>(null)
const thumb = ref<HTMLElement | null>(null)
const intersecting = ref(false)
const documentVisible = ref(false)
const draggingPosition = ref<number | null>(null)
const hoveredThumb = ref(false)
let observer: IntersectionObserver | undefined
let drag: { pointer: number; first: number; travel: number; offset: number; index: number } | undefined

const visualLevel = computed(() => props.previewLevel ?? props.level)
const ultra = computed(() => props.hasUltra && visualLevel.value === ReasoningLevel.Ultra)
const ultraLayerMounted = ref(ultra.value)
const entryKey = ref(0)
const entering = ref(false)
const running = computed(() => props.active && intersecting.value && documentVisible.value)
const visibleIndex = computed(() => draggingPosition.value === null ? props.index : indexAt(draggingPosition.value))
const position = computed(() => draggingPosition.value ?? detent(props.index))

function detent(index: number): number {
  return props.count > 1 ? index / (props.count - 1) : 0.5
}

function indexAt(position: number): number {
  return Math.round(position * Math.max(0, props.count - 1))
}

function updateVisibility(): void {
  documentVisible.value = !document.hidden
  if (document.hidden) stopDragging()
}

onMounted(() => {
  updateVisibility()
  document.addEventListener('visibilitychange', updateVisibility)
  window.addEventListener('blur', stopDragging)
  if (typeof IntersectionObserver === 'undefined') {
    intersecting.value = true
  } else if (track.value) {
    observer = new IntersectionObserver(([entry]) => { intersecting.value = entry?.isIntersecting ?? false })
    observer.observe(track.value)
  }
})

onBeforeUnmount(() => {
  stopDragging()
  observer?.disconnect()
  document.removeEventListener('visibilitychange', updateVisibility)
  window.removeEventListener('blur', stopDragging)
})

watch(ultra, (isUltra) => {
  if (isUltra) ultraLayerMounted.value = true
  entering.value = isUltra && props.active && !document.hidden && !window.matchMedia('(prefers-reduced-motion: reduce)').matches
  if (entering.value) entryKey.value++
})
watch(() => [props.active, props.disabled, props.count, props.index], () => {
  stopDragging()
  if (!props.active) entering.value = false
})

function onInput(event: Event): void {
  if (drag || props.disabled) return
  const next = (event.currentTarget as HTMLInputElement).valueAsNumber
  if (next !== props.index && next >= 0 && next < props.count) emit('change', next)
}

function startDragging(event: PointerEvent): void {
  if (props.disabled || !event.isPrimary || event.button !== 0 || props.count < 2 || !range.value || !thumb.value) return
  const bounds = range.value.getBoundingClientRect()
  const diameter = track.value ? Number.parseFloat(getComputedStyle(track.value).getPropertyValue('--thumb-size')) : 28
  if (bounds.width <= diameter) return
  event.preventDefault()
  range.value.focus({ preventScroll: true })
  const first = bounds.left + diameter / 2
  const travel = bounds.width - diameter
  const center = first + detent(props.index) * travel
  const offset = Math.abs(event.clientX - center) <= diameter / 2 ? event.clientX - center : 0
  drag = { pointer: event.pointerId, first, travel, offset, index: props.index }
  range.value.setPointerCapture(event.pointerId)
  moveDragging(event)
}

function updateHover(event: PointerEvent): void {
  if (event.pointerType !== 'mouse' && event.pointerType !== 'pen') return
  const bounds = thumb.value?.getBoundingClientRect()
  hoveredThumb.value = !!bounds && event.clientX >= bounds.left && event.clientX <= bounds.right
    && event.clientY >= bounds.top && event.clientY <= bounds.bottom
}

function moveDragging(event: PointerEvent): void {
  if (event.pointerId !== drag?.pointer) {
    updateHover(event)
    return
  }
  const next = Math.max(0, Math.min(1, (event.clientX - drag.offset - drag.first) / drag.travel))
  draggingPosition.value = next
  const index = indexAt(next)
  if (index !== drag.index) {
    drag.index = index
    emit('preview', index)
  }
}

function stopDragging(event?: Event, commit = false): void {
  if (!drag || (event && 'pointerId' in event && event.pointerId !== drag.pointer)) return
  const { pointer, index } = drag
  drag = undefined
  draggingPosition.value = null
  if (commit && index !== props.index) emit('change', index)
  emit('preview', null)
  if (range.value?.hasPointerCapture(pointer)) range.value.releasePointerCapture(pointer)
  if (event instanceof PointerEvent && commit) updateHover(event)
  else hoveredThumb.value = false
}

function releaseDrag(event: PointerEvent): void {
  if (event.pointerId !== drag?.pointer) return
  moveDragging(event)
  stopDragging(event, true)
}

const stars = [
  [8, 64], [12, 34], [19, 52], [28, 37], [36, 59], [42, 47], [47, 25],
  [51, 67], [58, 39], [65, 56], [73, 31], [80, 60], [88, 38]
]

const burstDots = Array.from({ length: 10 }, (_, index) => {
  const angle = (index * 36 - 90) * Math.PI / 180
  const radius = 21 + (index % 3) * 4
  return { '--x': `${Math.cos(angle) * radius}px`, '--y': `${Math.sin(angle) * radius}px` }
})
</script>

<template>
  <div
    ref="track"
    class="slider-bar-track"
    :class="{
      'slider--ultra-capable': hasUltra,
      'slider--ultra': ultra,
      'slider--ultra-entering': entering,
      'slider--running': running,
      'slider--dragging': draggingPosition !== null,
      'slider--thumb-hover': hoveredThumb && !disabled
    }"
    :data-level="visualLevel"
    :style="{ '--position': position }"
  >
    <div class="slider-rail" aria-hidden="true">
      <div class="slider-fill">
        <div v-if="ultraLayerMounted" class="slider-ultra-layer">
          <div class="slider-aurora slider-effect" />
          <div class="slider-stars slider-effect">
            <i
              v-for="([x, y], i) in stars"
              :key="i"
              :style="{
                '--x': `${x}%`, '--y': `${y}%`, '--delay': `${-((i * 577) % 2500)}ms`,
                '--duration': `${1800 + (i * 271) % 1400}ms`, '--size': `${i % 6 === 0 ? 2.7 : i % 2 === 0 ? 2 : 1.5}px`
              }"
            />
          </div>
        </div>
        <div v-if="entering" :key="entryKey" class="slider-entry-sweep" @animationend="entering = false" />
      </div>
    </div>
    <div class="slider-travel" aria-hidden="true">
      <i v-for="n in count" :key="n" class="slider-step-dot" :class="{ active: n - 1 <= visibleIndex }" :style="{ left: `${detent(n - 1) * 100}%` }" />
      <div class="slider-cursor">
        <div v-if="entering" :key="entryKey" class="slider-burst">
          <i v-for="(direction, i) in burstDots" :key="i" :style="direction" />
        </div>
        <div ref="thumb" class="slider-bar-thumb" />
      </div>
    </div>
    <input
      ref="range"
      class="slider-range"
      type="range"
      min="0"
      :max="Math.max(0, count - 1)"
      step="1"
      :value="visibleIndex"
      aria-label="思考强度"
      :aria-valuetext="label"
      :disabled="disabled"
      @input="onInput"
      @pointerenter="updateHover"
      @pointerdown="startDragging"
      @pointermove="moveDragging"
      @pointerleave="hoveredThumb = false"
      @pointerup="releaseDrag"
      @pointercancel="stopDragging($event)"
      @lostpointercapture="stopDragging($event)"
      @keydown.esc="stopDragging()"
    />
  </div>
</template>

<style scoped>
.slider-bar-track {
  --thumb-size: 28px;
  --half-thumb: 14px;
  --travel-time: 140ms;
  --thumb-ease: cubic-bezier(.2, .8, .2, 1);
  --reasoning-slider-progress: var(--position, 0);
  transition: --reasoning-slider-progress var(--travel-time) var(--thumb-ease);
  --fill-start: #248eff;
  --fill-end: #5cb6ff;
  position: relative;
  isolation: isolate;
  width: 100%;
  height: 28px;
  direction: ltr;
}
.slider-bar-track[data-level='none'] { --fill-start: #aab3c0; --fill-end: #c4cbd5; }
.slider-bar-track[data-level='low'] { --fill-start: #799ec4; --fill-end: #a6c7e8; }
.slider-bar-track[data-level='medium'] { --fill-start: #438cdc; --fill-end: #75b5f8; }
.slider--dragging { --travel-time: 0ms; }
@property --reasoning-slider-progress { syntax: '<number>'; initial-value: 0; inherits: true; }

.slider-rail {
  position: absolute;
  inset: 0;
  border-radius: 9999px;
  background: light-dark(#e6e8ec, #393c46);
  transition: box-shadow 200ms ease-out;
}
.slider--ultra .slider-rail { box-shadow: 0 0 14px rgb(108 92 231 / 28%), 0 2px 8px rgb(79 70 229 / 18%); }
.slider-fill {
  position: absolute;
  inset: 0;
  overflow: hidden;
  border-radius: inherit;
  background: linear-gradient(90deg, var(--fill-start), var(--fill-end));
  clip-path: inset(0 calc(var(--half-thumb) + (100% - var(--thumb-size)) * (1 - var(--reasoning-slider-progress))) 0 0);
  transition: --fill-start 200ms ease-out, --fill-end 200ms ease-out;
}
@property --fill-start { syntax: '<color>'; initial-value: #248eff; inherits: true; }
@property --fill-end { syntax: '<color>'; initial-value: #5cb6ff; inherits: true; }

.slider-ultra-layer {
  position: absolute;
  inset: 0;
  opacity: 0;
  background: linear-gradient(90deg, #1e4ce8 0%, #5e5cf5 50%, #b6a6fc 100%);
  transition: opacity 200ms ease-out;
}
.slider--ultra .slider-ultra-layer { opacity: 1; }
.slider-aurora, .slider-stars, .slider-entry-sweep { position: absolute; inset: 0; }
.slider-aurora {
  background: linear-gradient(100deg, transparent 18%, #e9d9ff 48%, transparent 72%);
  animation: slider-ambient-sweep 3.4s linear infinite;
}
.slider-stars i {
  position: absolute;
  left: var(--x);
  top: var(--y);
  width: var(--size);
  height: var(--size);
  border-radius: 50%;
  background: #f4f6ff;
  box-shadow: 0 0 3px #d4ddff;
  animation: slider-twinkle var(--duration) ease-in-out var(--delay) infinite;
}
.slider-entry-sweep {
  background: linear-gradient(100deg, transparent 23%, #d8d8ffb3 50%, transparent 77%);
  animation: slider-entry-sweep 460ms cubic-bezier(.22, 1, .36, 1) both;
}
.slider-burst { position: absolute; z-index: 1; }
.slider-burst i {
  position: absolute;
  width: 2.5px;
  height: 2.5px;
  margin: -1px;
  border-radius: 50%;
  background: #ad8aff;
  animation: slider-entry-pulse 460ms cubic-bezier(.22, 1, .36, 1) both;
}
@keyframes slider-ambient-sweep {
  from { transform: translateX(-85%); opacity: .14; }
  50% { opacity: .22; }
  to { transform: translateX(85%); opacity: .14; }
}
@keyframes slider-twinkle {
  0%, 100% { transform: translate(-1.5px, 1px); opacity: .15; }
  52% { transform: translate(2px, -1.25px); opacity: .95; }
}
@keyframes slider-entry-sweep {
  from { opacity: 0; transform: translateX(-72%); }
  20% { opacity: .8; }
  to { opacity: 0; transform: translateX(72%); }
}
@keyframes slider-entry-pulse {
  0% { opacity: 0; transform: translate(calc(var(--x) * .46), calc(var(--y) * .46)); }
  24% { opacity: .85; }
  100% { opacity: 0; transform: translate(var(--x), var(--y)) scale(.66); }
}
.slider-travel { position: absolute; inset: 0 var(--half-thumb); pointer-events: none; }
.slider-step-dot {
  position: absolute;
  top: 50%;
  width: 4.5px;
  height: 4.5px;
  border-radius: 50%;
  transform: translate(-50%, -50%);
  background: light-dark(rgb(0 0 0 / 14%), rgb(255 255 255 / 25%));
  transition: background-color 200ms ease-out, opacity 200ms ease-out;
}
.slider-step-dot.active { background: rgb(255 255 255 / 32%); }
.slider--ultra .slider-step-dot { opacity: 0; }
.slider-cursor {
  position: absolute;
  top: 50%;
  left: calc(var(--reasoning-slider-progress) * 100%);
}
.slider-bar-thumb {
  position: absolute;
  box-sizing: border-box;
  width: var(--thumb-size);
  height: var(--thumb-size);
  border: 1px solid rgb(0 0 0 / 6%);
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 4px rgb(0 0 0 / 14%);
  transform: translate(-50%, -50%);
  transition: transform 140ms var(--thumb-ease), box-shadow 140ms var(--thumb-ease);
}
.slider--thumb-hover .slider-bar-thumb, .slider--dragging .slider-bar-thumb {
  box-shadow: 0 3px 10px rgb(0 0 0 / 18%);
  transform: translate(-50%, -50%) scale(1.2);
}
.slider-range {
  position: absolute;
  top: 50%;
  inset-inline: 0;
  width: 100%;
  height: 36px;
  margin: 0;
  padding: 0;
  border: 0;
  outline: none;
  appearance: none;
  opacity: 0;
  transform: translateY(-50%);
  cursor: pointer;
  touch-action: none;
}
.slider--thumb-hover .slider-range { cursor: grab; }
.slider--dragging .slider-range { cursor: grabbing; }
.slider-range:disabled { cursor: default; }
.slider-range::-webkit-slider-thumb { appearance: none; width: var(--thumb-size); height: var(--thumb-size); }
.slider-bar-track:has(.slider-range:focus-visible) { outline: 2px solid light-dark(#3778b5, #8dbcf0); outline-offset: 3px; border-radius: 9999px; }
.slider-bar-track:not(.slider--running.slider--ultra) .slider-effect,
.slider-bar-track:not(.slider--running.slider--ultra) .slider-effect i { animation-play-state: paused; }

@media (prefers-reduced-motion: reduce) {
  .slider-aurora, .slider-entry-sweep, .slider-burst { display: none; animation: none; }
  .slider-stars i { opacity: .55; animation: none; }
  .slider-bar-track, .slider-rail, .slider-fill, .slider-ultra-layer, .slider-step-dot, .slider-bar-thumb { transition: none; }
}
@media (forced-colors: active) {
  .slider-rail, .slider-travel { visibility: hidden; }
  .slider-range { appearance: auto; opacity: 1; }
  .slider-range::-webkit-slider-thumb { appearance: auto; }
}
</style>
