<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import { decodeAcpStatus, type AcpStatus } from '../../../shared/acp'
import type { AcpSettingsProps } from '../optional-acp'
import { confirmAction } from '../confirmation'

const props = defineProps<AcpSettingsProps>()
const emit = defineEmits<{ change: [status: AcpStatus] }>()
const desktop = window.seekclaw.acp!
const pathId = useId()
const pathDescriptionId = `${pathId}-description`
const path = ref(props.status?.executablePath ?? '')
const operation = ref('')
const feedback = ref('')
const restartScheduled = ref(false)
const draftProbe = ref<AcpStatus>()
const detected = computed(() => draftProbe.value ?? props.status)
const disabled = computed(() => !props.connected || !!operation.value || props.status?.switching === true)
watch(() => props.status?.executablePath, (value) => { path.value = value ?? '' })
watch(path, () => { draftProbe.value = undefined })

async function request(method: 'acp.probe' | 'acp.update', params?: Record<string, unknown>): Promise<AcpStatus> {
  const response = await window.seekclaw.daemon.request(method, params, { timeoutMs: method === 'acp.update' ? 300_000 : 15_000 })
  const status = decodeAcpStatus(response.details) ?? decodeAcpStatus(JSON.parse(response.data))
  if (!status) throw new Error('Runtime 返回了无效的 ACP 状态。')
  return status
}

async function run(label: string, action: () => Promise<void>): Promise<void> {
  if (disabled.value) return
  operation.value = label
  feedback.value = ''
  try { await action() }
  catch (error) { feedback.value = error instanceof Error ? error.message : String(error) }
  finally { if (!restartScheduled.value) operation.value = '' }
}

function toggle(event: Event): void {
  const input = event.target as HTMLInputElement
  const enabled = input.checked
  input.checked = props.status?.enabled === true
  if (enabled === input.checked) return
  const label = enabled ? '启用' : '关闭'
  void run('等待重启确认…', async () => {
    if (!await confirmAction({
      title: `${label} Antigravity ACP？`,
      message: `SeekClaw 需要重启以${label} Antigravity ACP。正在运行的任务可能受影响。`,
      confirmLabel: `重启并${label}`
    })) return
    operation.value = '正在等待现有任务结束并保存设置，随后将自动重启…'
    await desktop.setEnabledAndRestart(enabled)
    restartScheduled.value = true
  })
}

async function updatePath(): Promise<void> {
  emit('change', await request('acp.update', { executablePath: path.value.trim() }))
  await probeSavedPath()
}

function selectPath(kind: 'file' | 'directory'): void {
  void run('正在选择路径…', async () => {
    const selected = await desktop.selectPath(kind)
    if (!selected) return
    path.value = selected
    await updatePath()
  })
}

async function probeSavedPath(): Promise<void> {
  emit('change', await request('acp.probe'))
}

async function probeDraft(): Promise<void> {
  const candidate = path.value.trim()
  if (candidate === (props.status?.executablePath ?? '')) {
    await probeSavedPath()
    return
  }
  draftProbe.value = await request('acp.probe', { executablePath: candidate })
}

function install(): void {
  void run('正在准备安装…', async () => {
    if (!await confirmAction({
      title: '安装 Antigravity CLI',
      message: 'SeekClaw 将从 antigravity.google 下载并运行官方安装脚本，安装到官方默认目录。',
      confirmLabel: '安装'
    })) return
    operation.value = '正在运行官方安装程序…'
    try { await desktop.install() }
    finally { await probeSavedPath().catch(() => undefined) }
  })
}

async function openOfficialPage(page: 'login' | 'download'): Promise<void> {
  try { await desktop.openOfficialPage(page) }
  catch { feedback.value = '无法打开 Antigravity 官方页面。' }
}
</script>

<template>
  <section class="settings-group" aria-label="Antigravity ACP">
    <label class="provider-enabled-row">
      <span><strong>Antigravity ACP</strong><small>开启或关闭后需要重启。启用时，本机所有会话统一使用 Antigravity CLI。</small></span>
      <input class="sr-only" type="checkbox" :checked="status?.enabled === true"
        :disabled="disabled || !status" @change="toggle" />
      <span class="toggle-switch" aria-hidden="true"><span /></span>
    </label>
    <div class="settings-row">
      <div>
        <strong>{{ detected?.available ? '已检测到 Antigravity CLI' : detected?.detail ? 'Antigravity CLI 不可用' : status ? '尚未检测 Antigravity CLI' : '等待运行时状态' }}</strong>
        <small v-if="detected?.version">版本 {{ detected.version }}</small>
        <small v-if="detected?.resolvedExecutablePath" class="acp-path">{{ detected.resolvedExecutablePath }}</small>
        <small v-if="draftProbe">检测结果来自当前输入路径。点击保存后生效。</small>
        <small v-if="detected?.detail" role="status">{{ detected.detail }}</small>
        <small v-if="operation || feedback" role="status">{{ operation || feedback }}</small>
      </div>
      <div class="row-actions acp-actions">
        <button class="secondary-button compact-button" type="button" :disabled="disabled"
          @click="run('正在检测 Antigravity CLI…', probeDraft)">重新检测</button>
        <button class="secondary-button compact-button" type="button" :disabled="disabled" @click="install">一键安装</button>
        <button class="secondary-button compact-button" type="button" @click="openOfficialPage('download')">官方安装指南</button>
      </div>
    </div>
    <div class="settings-row">
      <div>
        <label :for="pathId"><strong>CLI 路径</strong></label>
        <small :id="pathDescriptionId">可执行文件或安装目录。留空时自动检测。</small>
        <input :id="pathId" v-model="path" class="acp-path-input" type="text" autocomplete="off" spellcheck="false"
          :aria-describedby="pathDescriptionId" :disabled="disabled" placeholder="自动检测"
          @keydown.enter.prevent="run('正在保存路径并检测…', updatePath)" />
      </div>
      <div class="row-actions acp-actions">
        <button class="secondary-button compact-button" type="button" :disabled="disabled" @click="selectPath('file')">选择文件</button>
        <button class="secondary-button compact-button" type="button" :disabled="disabled" @click="selectPath('directory')">选择目录</button>
        <button class="secondary-button compact-button" type="button" :disabled="disabled || path.trim() === (status?.executablePath ?? '')"
          @click="run('正在保存路径并检测…', updatePath)">保存</button>
      </div>
    </div>
    <div class="settings-row">
      <div>
        <strong>Google 登录</strong>
        <small>在本机终端运行 <code class="acp-login-command">agy acp --login</code>，按 Google 的提示完成登录。</small>
        <small v-if="status?.executablePath">使用自定义路径时，在终端调用该目录中的 agy 可执行文件。</small>
      </div>
      <button class="secondary-button compact-button" type="button" @click="openOfficialPage('login')">打开登录指引</button>
    </div>
  </section>
</template>

<style scoped>
.acp-actions { flex-wrap: wrap; }
.acp-path { overflow-wrap: anywhere; }
.acp-path-input {
  display: block;
  width: min(100%, 28rem);
  margin-top: 6px;
  padding: 6px 9px;
  border: 1px solid var(--border);
  border-radius: var(--radius-control);
  background: var(--workspace-field, var(--surface-subtle));
  color: inherit;
  font: inherit;
}
.acp-path-input:focus {
  outline: none;
  border-color: color-mix(in srgb, var(--accent) 55%, var(--border));
}
@media (forced-colors: active) {
  .acp-path-input:focus-visible {
    outline: 1px solid Highlight;
    outline-offset: 1px;
  }
}
.acp-login-command {
  font: inherit;
  user-select: text;
}
</style>
