import { computed, ref, watch } from 'vue'

interface ContextUsageItem {
  id: string
  label: string
  tokens: number
  count?: number
}

type Category = 'rules' | 'skills' | 'mcp'

interface ContextUsage {
  contextWindow: number | null
  safeInputBudget: number | null
  rules: ContextUsageItem[] | null
  skills: ContextUsageItem[] | null
  mcp: ContextUsageItem[] | null
}

const categories = [
  { key: 'rules', label: '规则' },
  { key: 'skills', label: 'Skills' },
  { key: 'mcp', label: 'MCP 工具' }
] as const
const numberFormat = new Intl.NumberFormat('zh-CN')
const percentFormat = new Intl.NumberFormat('zh-CN', { style: 'percent', maximumFractionDigits: 1 })

function isCount(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
}

function readEntries(value: unknown): ContextUsageItem[] | null {
  if (!Array.isArray(value)) return null
  const entries: ContextUsageItem[] = []
  for (const item of value) {
    if (!item || typeof item.id !== 'string' || typeof item.label !== 'string' || !isCount(item.tokens)) return null
    const entry: ContextUsageItem = { id: item.id, label: item.label, tokens: item.tokens }
    if (isCount(item.count)) entry.count = item.count
    entries.push(entry)
  }
  return entries
}

function parseUsage(data: string): ContextUsage {
  const value: unknown = JSON.parse(data)
  if (!value || typeof value !== 'object' || !('rules' in value) || !('skills' in value) || !('mcp' in value)) {
    throw new Error('Invalid project context usage response')
  }
  return {
    contextWindow: 'contextWindow' in value && isCount(value.contextWindow) ? value.contextWindow : null,
    safeInputBudget: 'safeInputBudget' in value && isCount(value.safeInputBudget) ? value.safeInputBudget : null,
    rules: readEntries(value.rules),
    skills: readEntries(value.skills),
    mcp: readEntries(value.mcp)
  }
}

export function formatCount(value: number): string {
  return numberFormat.format(value)
}

type UsageRequest = (params: { id: string; model?: string }) => Promise<{ data: string }>

export function useProjectContextUsage(projectId: () => string, model: () => string | undefined, request?: UsageRequest) {
  const usage = ref<ContextUsage | null>(null)
  const status = ref<'loading' | 'ready' | 'failed'>('loading')
  const refresh = ref(0)
  const expanded = ref<Partial<Record<Category, boolean>>>({})
  const selectedModel = computed(() => model()?.trim() || undefined)

  watch([projectId, selectedModel, refresh], async ([id, model], _previous, onCleanup) => {
    if (!request) return
    let current = true
    onCleanup(() => { current = false })
    usage.value = null
    expanded.value = {}
    status.value = 'loading'
    try {
      const response = await request(model ? { id, model } : { id })
      if (!current) return
      usage.value = parseUsage(response.data)
      status.value = 'ready'
    } catch {
      if (current) status.value = 'failed'
    }
  }, { immediate: true })

  const budget = computed(() => {
    const value = usage.value?.safeInputBudget
    return value && value > 0 ? value : null
  })
  const breakdowns = computed(() => categories.map((category) => {
    const entries = usage.value?.[category.key] ?? null
    return {
      ...category,
      entries,
      tokens: entries === null ? null : entries.reduce((sum, item) => sum + item.tokens, 0)
    }
  }))

  function usageSummary(tokens: number | null): string {
    if (tokens === null) return '暂无估算'
    const count = `${formatCount(tokens)} Token`
    return budget.value ? `${count} · ${percentFormat.format(tokens / budget.value)}` : count
  }

  const bars = computed(() => [
    { label: '规则', categories: breakdowns.value.slice(0, 1) },
    { label: 'Skills + MCP', categories: breakdowns.value.slice(1) }
  ].map((group) => {
    const known = group.categories.filter((category) => category.tokens !== null)
    const total = known.reduce((sum, category) => sum + (category.tokens ?? 0), 0)
    const limit = budget.value
    let summary = '暂无估算'
    if (known.length) {
      summary = limit
        ? `${formatCount(total)} / ${formatCount(limit)} Token（${percentFormat.format(total / limit)}）`
        : `${formatCount(total)} Token · 预算暂无`
      if (known.length < group.categories.length) summary = `已知 ${summary} · 部分暂无`
    }
    // Keep both segments visible when the combined estimate exceeds the display scale.
    const scale = limit ? Math.max(limit, total) : 0
    const segments = scale ? known.map(({ key, tokens }) => ({ key, width: `${(tokens ?? 0) / scale * 100}%` })) : []
    return { label: group.label, summary, segments }
  }))

  return { usage, status, expanded, budget, bars, breakdowns, usageSummary, retry: () => { refresh.value++ } }
}
