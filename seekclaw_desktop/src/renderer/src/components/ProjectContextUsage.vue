<script setup lang="ts">
import { ChevronDown, LoaderCircle } from '@lucide/vue'
import { useId } from 'vue'
import { formatCount, useProjectContextUsage } from './project-context-usage'

const props = defineProps<{
  projectId: string
  model?: string
}>()

const idPrefix = useId()
const { usage, status, expanded, budget, bars, breakdowns, usageSummary, retry } = useProjectContextUsage(
  () => props.projectId,
  () => props.model,
  typeof window === 'undefined' ? undefined : (params) => window.seekclaw.daemon.request('project.contextUsage', params)
)
</script>

<template>
  <section class="project-token-usage" :aria-labelledby="`${idPrefix}-heading`" :aria-busy="status === 'loading' || undefined">
    <div class="token-usage-heading">
      <h3 :id="`${idPrefix}-heading`">项目 Token 用量</h3>
      <span class="token-usage-estimate">估算</span>
    </div>
    <div class="token-usage-card">
      <p v-if="status === 'loading'" class="token-usage-state" role="status">
        <LoaderCircle :size="14" class="spin" aria-hidden="true" /> 正在估算项目 Token 用量…
      </p>
      <div v-else-if="status === 'failed'" class="token-usage-state token-usage-failed">
        <span role="status">暂时无法获取 Token 估算。</span>
        <button type="button" class="token-usage-action" @click="retry">重试</button>
      </div>
      <template v-else>
        <p class="token-usage-note">
          规则、Skills 和 MCP 工具的 Token 估算。条形比例按模型的安全输入预算计算。
          <span v-if="usage?.contextWindow">上下文窗口 {{ formatCount(usage.contextWindow) }} Token。</span>
          <span v-if="!budget">安全输入预算暂无。</span>
        </p>
        <div class="token-usage-bars">
          <div v-for="bar in bars" :key="bar.label">
            <div class="token-usage-bar-label">
              <span>{{ bar.label }}</span>
              <span class="token-usage-number">{{ bar.summary }}</span>
            </div>
            <div class="token-usage-track" aria-hidden="true">
              <span v-for="segment in bar.segments" :key="segment.key" :class="`token-color-${segment.key}`"
                :style="{ width: segment.width }" />
            </div>
          </div>
        </div>
        <div v-for="group in breakdowns" :key="group.key" class="token-usage-group">
          <div class="token-usage-group-row">
            <span class="token-usage-category">
              <span class="token-usage-dot" :class="`token-color-${group.key}`" aria-hidden="true" />
              {{ group.label }}
              <span class="token-usage-number">{{ usageSummary(group.tokens) }}</span>
            </span>
            <button v-if="group.entries?.length" type="button" class="token-usage-action"
              :aria-label="`${expanded[group.key] ? '收起' : '展开'}${group.label}明细`" :aria-expanded="!!expanded[group.key]"
              :aria-controls="`${idPrefix}-${group.key}`" @click="expanded[group.key] = !expanded[group.key]">
              {{ expanded[group.key] ? '收起' : `展开 ${formatCount(group.entries.length)} 项` }}
              <ChevronDown :size="13" class="token-usage-chevron" aria-hidden="true" />
            </button>
            <span v-else-if="group.entries" class="token-usage-number">暂无条目</span>
          </div>
          <ul v-if="group.entries?.length" v-show="expanded[group.key]" :id="`${idPrefix}-${group.key}`" class="token-usage-items">
            <li v-for="item in group.entries" :key="item.id">
              <span class="token-usage-item-name" :title="item.label">{{ item.label }}</span>
              <span class="token-usage-item-values">
                <span v-if="item.count !== undefined" class="token-usage-number">
                  {{ formatCount(item.count) }} {{ group.key === 'mcp' ? '个工具' : '项' }}
                </span>
                <span>{{ formatCount(item.tokens) }} Token</span>
              </span>
            </li>
          </ul>
        </div>
      </template>
    </div>
  </section>
</template>

<style scoped>
.project-token-usage {
  --token-rules: light-dark(#438fcd, #6daee3);
  --token-skills: light-dark(#397f40, #70b575);
  --token-mcp: light-dark(#8d56ac, #b888d2);
  --token-action: light-dark(#225b91, #95c6f7);
  font-size: var(--text-sm-plus);
}

.token-usage-heading { display: flex; align-items: center; gap: 7px; margin-bottom: 6px; }
.token-usage-heading h3 { margin: 0; font-size: var(--text-base); font-weight: var(--font-weight-medium); }
.token-usage-estimate { padding: 2px 7px; border-radius: 999px; background: var(--surface-hover); color: var(--text-secondary); font-size: var(--text-xs); }
.token-usage-card { padding: 10px 12px; border: 1px solid var(--border); border-radius: var(--radius-popover); }
.token-usage-note { margin: 0; color: var(--text-muted); line-height: var(--leading-body); }
.token-usage-state { display: flex; align-items: center; gap: 6px; margin: 0; color: var(--text-muted); }
.token-usage-state svg { flex: none; }
.token-usage-failed { justify-content: space-between; flex-wrap: wrap; }
.token-usage-bars { display: grid; gap: 9px; margin: 10px 0 6px; }

.token-usage-bar-label,
.token-usage-group-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 2px 12px;
  min-width: 0;
}

.token-usage-bar-label { margin-bottom: 4px; }
.token-usage-number { color: var(--text-muted); font-variant-numeric: tabular-nums; }
.token-usage-track { display: flex; height: 6px; overflow: hidden; border-radius: 999px; background: var(--surface-hover); }
.token-usage-track span { flex: none; }
.token-color-rules { background: var(--token-rules); }
.token-color-skills { background: var(--token-skills); }
.token-color-mcp { background: var(--token-mcp); }
.token-usage-group-row { min-height: 29px; }
.token-usage-category { display: flex; align-items: center; flex-wrap: wrap; gap: 3px 7px; }
.token-usage-dot { flex: none; width: 7px; height: 7px; border-radius: 50%; }

.token-usage-card .token-usage-action {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  min-height: 26px;
  padding: 2px 4px;
  border: 0;
  border-radius: var(--radius-control);
  background: transparent;
  color: var(--token-action);
  font-size: inherit;
}

.token-usage-action:hover { background: var(--surface-hover); }
.token-usage-action[aria-expanded='true'] .token-usage-chevron { transform: rotate(180deg); }
.token-usage-items { margin: 0 0 4px; padding: 0 0 0 14px; list-style: none; }
.token-usage-items li { display: flex; align-items: baseline; justify-content: space-between; flex-wrap: wrap; gap: 2px 10px; padding: 3px 4px 3px 0; }
.token-usage-item-name { min-width: 0; overflow-wrap: anywhere; color: var(--text-secondary); }
.token-usage-item-values { display: flex; align-items: baseline; flex-wrap: wrap; gap: 4px 10px; margin-left: auto; font-variant-numeric: tabular-nums; }
</style>
