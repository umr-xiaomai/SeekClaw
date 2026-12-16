<script setup lang="ts">
import { Image, ImageOff, LoaderCircle } from '@lucide/vue'
import { reactive, ref, watch } from 'vue'
import { fileBadgeText, fileExtClass } from '../app-helpers'
import { readHistoryImage } from '../history-details'
import { requestImagePreview } from '../image-preview'
import type { FileAttachment, ImageAttachment } from '../types'

const props = defineProps<{
  files?: FileAttachment[]
  images?: ImageAttachment[]
  imageSources: Record<string, string>
}>()

const pending = reactive(new Set<string>())
const failed = reactive(new Set<string>())
const container = ref<HTMLElement>()
const previews = reactive(new Map<string, string>())
let generation = 0
watch([container, () => props.images], ([element, images], _, onCleanup) => {
  const request = ++generation
  pending.clear()
  failed.clear()
  previews.clear()
  if (!element || !images?.some(image => image.historyData) || typeof IntersectionObserver === 'undefined') return
  const observer = new IntersectionObserver(entries => {
    if (request !== generation) return
    for (const entry of entries) {
      const image = images[Number((entry.target as HTMLElement).dataset.imageIndex)]
      if (!image?.historyData || image.data) continue
      if (entry.isIntersecting) {
        if (!failed.has(image.id)) void loadImage(image)
      } else previews.delete(image.id)
    }
  })
  element.querySelectorAll('[data-image-index]').forEach(button => observer.observe(button))
  onCleanup(() => {
    generation++
    observer.disconnect()
  })
}, { flush: 'post' })

function imageSource(image: ImageAttachment): string | undefined {
  if (image.data) return `data:${image.mediaType};base64,${image.data}`
  if (!image.historyData) return props.imageSources[image.id]
  return previews.get(image.id)
}

async function loadImage(image: ImageAttachment): Promise<string | undefined> {
  const request = generation
  pending.add(image.id)
  failed.delete(image.id)
  try {
    const attachment = await readHistoryImage(image)
    if (request !== generation) return
    const src = `data:${attachment.mediaType};base64,${attachment.data}`
    previews.set(image.id, src)
    return src
  } catch {
    if (request === generation) failed.add(image.id)
  } finally {
    if (request === generation) pending.delete(image.id)
  }
}

async function previewImage(image: ImageAttachment, event: MouseEvent): Promise<void> {
  const trigger = event.currentTarget
  if (!(trigger instanceof HTMLElement) || pending.has(image.id)) return
  const src = imageSource(image) || await loadImage(image)
  if (src && trigger.isConnected) requestImagePreview(src, image.name, trigger)
}

function revealFile(path: string): void {
  void window.seekclaw.showItemInFolder(path)
}
</script>

<template>
  <div v-if="files?.length || images?.length" ref="container" class="message-attachments" aria-label="附件">
    <button v-for="file in files" :key="file.id" type="button" class="user-file-chip"
      :title="`在文件夹中显示: ${file.path}`" @click="revealFile(file.path)">
      <span class="file-ext-badge" :class="fileExtClass(file.extension)" aria-hidden="true">
        {{ fileBadgeText(file.extension) }}
      </span>
      <span class="file-chip-name">{{ file.name }}</span>
    </button>
    <button v-for="(image, index) in images" :key="image.id" :data-image-index="index" type="button" class="image-attachment"
      :title="failed.has(image.id) ? `重新加载 ${image.name}` : image.name"
      :aria-label="`预览 ${image.name}`" :aria-busy="pending.has(image.id) || undefined"
      :disabled="pending.has(image.id) || (!imageSource(image) && !image.historyData)"
      @click="previewImage(image, $event)">
      <img v-if="imageSource(image)" :src="imageSource(image)" alt="" loading="lazy">
      <LoaderCircle v-else-if="pending.has(image.id)" :size="18" aria-hidden="true" />
      <span v-else-if="image.historyData" class="image-placeholder">
        <ImageOff v-if="failed.has(image.id)" :size="18" aria-hidden="true" />
        <Image v-else :size="18" aria-hidden="true" />
        <small>{{ image.name }}</small>
      </span>
      <ImageOff v-else :size="18" aria-hidden="true" />
    </button>
  </div>
</template>

<style scoped>
.message-attachments {
  display: flex;
  width: 100%;
  flex-wrap: wrap;
  align-items: center;
  justify-content: flex-end;
  gap: 6px;
  min-width: 0;
}

.image-attachment {
  display: grid;
  place-items: center;
  width: min(100%, 96px);
  aspect-ratio: 1;
  padding: 0;
  overflow: hidden;
  color: var(--text-muted);
  background: var(--surface);
  border: 1px solid var(--border);
  border-radius: 10px;
}

.image-attachment:hover:not(:disabled) { border-color: var(--border-strong); }

.image-placeholder { display: grid; justify-items: center; gap: 6px; max-width: 100%; padding: 7px; overflow: hidden; }
.image-placeholder small { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }

.image-attachment img {
  display: block;
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  object-fit: cover;
}
</style>
