<script setup lang="ts">
import { ImageOff } from '@lucide/vue'
import { fileBadgeText, fileExtClass } from '../app-helpers'
import { requestImagePreview } from '../image-preview'
import type { FileAttachment, ImageAttachment } from '../types'

defineProps<{
  files?: FileAttachment[]
  images?: ImageAttachment[]
  imageSources: Record<string, string>
}>()

function revealFile(path: string): void {
  void window.seekclaw.showItemInFolder(path)
}
</script>

<template>
  <div v-if="files?.length || images?.length" class="message-attachments" aria-label="附件">
    <button v-for="file in files" :key="file.id" type="button" class="user-file-chip"
      :title="`在文件夹中显示: ${file.path}`" @click="revealFile(file.path)">
      <span class="file-ext-badge" :class="fileExtClass(file.extension)" aria-hidden="true">
        {{ fileBadgeText(file.extension) }}
      </span>
      <span class="file-chip-name">{{ file.name }}</span>
    </button>
    <button v-for="image in images" :key="image.id" type="button" class="image-attachment"
      :title="imageSources[image.id] ? '预览图片' : '图片预览不可用'"
      :aria-label="imageSources[image.id] ? `预览 ${image.name}` : `图片预览不可用：${image.name}`"
      :disabled="!imageSources[image.id]" @click="requestImagePreview(imageSources[image.id], image.name, $event)">
      <img v-if="imageSources[image.id]" :src="imageSources[image.id]" alt="" loading="lazy">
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

.image-attachment img {
  display: block;
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  object-fit: cover;
}
</style>
