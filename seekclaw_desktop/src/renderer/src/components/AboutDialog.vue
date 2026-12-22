<script setup lang="ts">
import { ExternalLink, X } from '@lucide/vue'
import { ref, watch } from 'vue'
import type { AppInfo } from '../../../shared/ipc'
import logoUrl from '../../../../resources/logo.png?url'
import fontLicenseSource from '../assets/fonts/noto-sans-sc/OFL.txt?raw'
import { vAppOverlay } from '../app-overlay'
import AppOverlay from './AppOverlay.vue'

const props = defineProps<{
  open: boolean
  appInfo: AppInfo | null
}>()
const emit = defineEmits<{
  close: []
}>()

// Strip any trailing NUL padding so the license dialog renders cleanly.
const fontLicense = fontLicenseSource.replace(/\0+$/, '')
const fontLicenseDialog = ref<HTMLDialogElement | null>(null)
const fontLicenseTrigger = ref<HTMLButtonElement | null>(null)
const fontLicenseBody = ref<HTMLElement | null>(null)

function openFontLicense(): void {
  fontLicenseDialog.value?.showModal()
  fontLicenseBody.value?.scrollTo(0, 0)
}

function closeFontLicense(): void {
  fontLicenseDialog.value?.close()
  fontLicenseTrigger.value?.focus({ preventScroll: true })
}

watch(() => props.open, (open) => {
  if (!open) fontLicenseDialog.value?.close()
})

const platformNames: Record<string, string> = {
  win32: 'Windows',
  darwin: 'macOS',
  linux: 'Linux'
}

function platformLabel(): string {
  const raw = props.appInfo?.platform
  return (raw && platformNames[raw]) || raw || '未知'
}
</script>

<template>
  <Transition name="modal-fade">
    <AppOverlay
      kind="modal"
      v-if="open"
      class="modal-backdrop about-backdrop"
      @mousedown.self="emit('close')"
    >
      <section class="about-dialog" role="dialog" aria-modal="true" aria-labelledby="about-title">
        <header class="about-header">
          <div class="brand-lockup about-lockup">
            <img :src="logoUrl" alt="" />
            <div>
              <h2 id="about-title">SeekClaw</h2>
              <p>AI Agent 运行时</p>
            </div>
          </div>
          <button class="icon-button" title="关闭" aria-label="关闭" @click="emit('close')"><X :size="18" /></button>
        </header>

        <dl class="about-meta">
          <div class="about-row">
            <dt>版本</dt>
            <dd>v{{ appInfo?.version ?? '—' }}</dd>
          </div>
          <div class="about-row">
            <dt>平台</dt>
            <dd>{{ platformLabel() }}</dd>
          </div>
        </dl>

        <p class="about-description">
          基于 .NET 构建的现代化、高性能 AI Agent 运行时，为 AI 驱动的编码助手提供完整平台。
        </p>

        <p class="about-font-notice">
          界面使用 Noto Sans SC 字体（© 2014-2021 Adobe，SIL Open Font License 1.1）。
          <button ref="fontLicenseTrigger" type="button" class="about-license-trigger" aria-haspopup="dialog"
            @click="openFontLicense">字体许可</button>
        </p>

        <nav class="about-links" aria-label="SeekClaw 相关链接">
          <a href="https://seekclaw.hoilai.com" target="_blank" rel="noreferrer">
            官网 <ExternalLink :size="13" />
          </a>
          <a href="https://seekclaw.hoilai.com/doc/" target="_blank" rel="noreferrer">
            文档 <ExternalLink :size="13" />
          </a>
          <a href="https://github.com/umr-xiaomai/SeekClaw" target="_blank" rel="noreferrer">
            GitHub <ExternalLink :size="13" />
          </a>
        </nav>

        <footer class="about-footer">MIT License · © 2026 SeekClaw</footer>
      </section>

      <dialog v-app-overlay="'modal'" ref="fontLicenseDialog" class="about-license-dialog" aria-modal="true"
        aria-labelledby="about-license-title" @cancel.prevent="closeFontLicense">
        <header class="about-header about-license-header">
          <h2 id="about-license-title">Noto Sans SC 字体许可</h2>
          <button type="button" class="icon-button" title="关闭" aria-label="关闭字体许可" autofocus
            @click="closeFontLicense"><X :size="18" aria-hidden="true" /></button>
        </header>
        <div ref="fontLicenseBody" class="about-license-body" role="region" aria-label="许可原文" tabindex="0">
          <pre v-text="fontLicense" />
        </div>
      </dialog>
    </AppOverlay>
  </Transition>
</template>

<style scoped>
.about-license-trigger {
  padding: 0;
  background: transparent;
  text-decoration: underline;
  text-underline-offset: 0.15em;
}

.about-license-dialog {
  width: min(680px, calc(100% - 44px));
  max-height: min(720px, calc(100dvh - 44px));
  margin: auto;
  padding: 0;
  overflow: hidden;
  color: var(--text);
  background: var(--surface-raised);
  border: 1px solid var(--border);
  border-radius: var(--radius-dialog);
  box-shadow: var(--dialog-shadow);
}

.about-license-dialog[open] {
  display: flex;
  flex-direction: column;
}

.about-license-dialog::backdrop {
  background: light-dark(rgb(0 0 0 / 28%), rgb(0 0 0 / 48%));
}

.about-license-header {
  flex: none;
  gap: 12px;
}

.about-license-header h2 {
  margin: 0;
  font-size: var(--text-base-plus);
  font-weight: var(--font-weight-medium);
}

.about-license-body {
  min-height: 0;
  overflow: auto;
  padding: 16px 21px;
  border-top: 1px solid var(--border);
  user-select: text;
}

.about-license-body:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -4px;
}

.about-license-body pre {
  margin: 0;
  font: inherit;
  font-size: var(--text-sm-plus);
  line-height: var(--leading-body);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
</style>
