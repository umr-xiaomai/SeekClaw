<script setup lang="ts">
import WorkspaceSidePanel from './WorkspaceSidePanel.vue'
import { ChevronDown, ChevronLeft, ChevronRight, ListFilter } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, useId, watch, type ObjectDirective } from 'vue'
import type { UsageDashboardQuery, UsageDailyAggregate, UsageModelAggregate, UsageRequestRecord } from '@shared/usage-dashboard'
import { vAppOverlay } from '../app-overlay'
import {
  addUsage, aggregateUsage, blankUsage, buildDailyUsage, cacheHitRate, groupUsage,
  heatBlockCount, heatDayDate, heatScale, localDay, makeHeatBlock, recordUsage,
  type UsageGroup, type UsageHeatDay, type UsageMetric, type UsageTotals
} from './usage-dashboard-utils'

const props = withDefaults(defineProps<{
  records?: readonly UsageRequestRecord[]
  aggregates?: readonly UsageModelAggregate[]
  days?: readonly UsageDailyAggregate[]
  loading?: boolean
  error?: string | null
  requestCount?: number
  query?: UsageDashboardQuery
  requestLogsAvailable?: boolean
}>(), { records: () => [], requestLogsAvailable: true })

const emit = defineEmits<{ 'change-query': [query: UsageDashboardQuery] }>()

type Tab = 'requests' | 'providers' | 'models'
type Detail = { type: 'request'; record: UsageRequestRecord } | { type: 'providers' | 'models'; group: UsageGroup }

const uid = useId()
const metric = ref<UsageMetric>('tokens')
const expanded = ref(false)
const olderBlocks = ref(0)
const rovingDays = ref<Record<number, number>>({})
const today = computed(() => {
  // Refresh the local day when new data arrives in a dashboard left open overnight.
  void props.days
  void props.records
  return localDay()
})
const daily = computed(() => buildDailyUsage(props.days, props.records))
const hasDailyActivity = computed(() => Array.from(daily.value).some(([day, item]) =>
  day <= today.value && (item.calls || item.tokens)))
const sources = computed(() => props.aggregates ?? props.records.map(record => ({
  ...record,
  calls: 1,
  failures: record.success ? 0 : 1,
  avgLatencyMs: record.elapsedMs
})))
const totals = computed(() => {
  const summary = blankUsage()
  if (props.aggregates) {
    for (const item of props.aggregates) addUsage(summary, aggregateUsage(item))
  } else if (props.days) {
    for (const [day, item] of daily.value) if (day <= today.value) addUsage(summary, item)
  } else {
    for (const record of props.records) addUsage(summary, recordUsage(record))
  }
  return summary
})
const providers = computed(() => groupUsage(sources.value, 'provider'))
const models = computed(() => groupUsage(sources.value, 'model'))
const blocksAvailable = computed(() => heatBlockCount(daily.value, today.value))
const visibleHeatBlocks = computed(() => {
  const max = heatScale(daily.value, today.value, metric.value)
  const count = Math.min(blocksAvailable.value, olderBlocks.value + 1)
  return Array.from({ length: count }, (_, index) => makeHeatBlock(daily.value, today.value, index, metric.value, max))
})

const integer = new Intl.NumberFormat('zh-CN')
const compact = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 2 })
const percent = new Intl.NumberFormat('zh-CN', { style: 'percent', maximumFractionDigits: 1 })
const dateFormat = new Intl.DateTimeFormat('zh-CN', { timeZone: 'UTC', year: 'numeric', month: 'long', day: 'numeric' })
const tooltipDateFormat = new Intl.DateTimeFormat('zh-CN', { timeZone: 'UTC', dateStyle: 'full' })
const timestampFormat = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'short', timeStyle: 'medium', hour12: false })
const seconds = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 2 })

const hasData = computed(() => Boolean(props.records.length || props.aggregates?.length || hasDailyActivity.value))
const isInitialLoading = computed(() => props.loading && !hasData.value)
const showTotals = computed(() => hasData.value || (!props.loading && !props.error))
const kpis = computed(() => [
  { id: 'requests' as const, label: '总请求数', value: integer.format(totals.value.calls), exact: '' },
  { id: 'tokens' as const, label: '总 Tokens', value: compact.format(totals.value.tokens), exact: integer.format(totals.value.tokens) },
  { id: 'cache' as const, label: '缓存命中率', value: formatHitRate(totals.value), exact: '缓存读取 Tokens 占总输入 Tokens 的比例' }
])

function formatHitRate(value: UsageTotals) {
  const rate = cacheHitRate(value)
  return rate == null ? '—' : percent.format(rate)
}

function formatTimestamp(value: string) {
  const date = new Date(value)
  return Number.isFinite(date.getTime()) ? timestampFormat.format(date) : '—'
}

function formatElapsed(ms: number | undefined) {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return '—'
  return ms < 1000 ? `${integer.format(Math.round(ms))} ms` : `${seconds.format(ms / 1000)} s`
}

function tokenBreakdown(value: UsageTotals) {
  return [
    { label: '新增输入', value: value.input },
    { label: '输出', value: value.output },
    { label: '缓存写入', value: value.cacheWrite },
    { label: '缓存读取', value: value.cached }
  ]
}

const page = computed(() => props.query?.page ?? 1)
const requestCount = computed(() => props.requestCount ?? props.records.length)
const pageCount = computed(() => Math.max(1, Math.ceil(requestCount.value / (props.query?.pageSize ?? 50))))
const status = computed(() => props.query?.status ?? 'all')
const tab = ref<Tab>(props.requestLogsAvailable ? 'requests' : 'providers')
const tabs = computed(() => [
  ...(props.requestLogsAvailable ? [{ id: 'requests' as const, label: '请求日志', count: requestCount.value }] : []),
  { id: 'providers' as const, label: '供应商', count: providers.value.length },
  { id: 'models' as const, label: '模型', count: models.value.length }
])
const groups = computed(() => tab.value === 'providers' ? providers.value : models.value)

watch(() => props.requestLogsAvailable, available => {
  if (!available && tab.value === 'requests') tab.value = 'providers'
})

function changeQuery(update: UsageDashboardQuery) {
  emit('change-query', { ...props.query, ...update })
}

function changeStatus(event: Event) {
  const value = (event.currentTarget as HTMLSelectElement).value as NonNullable<UsageDashboardQuery['status']>
  changeQuery({ status: value, page: 1 })
}

function navigateTabs(event: KeyboardEvent, current: Tab) {
  const ids = tabs.value.map(item => item.id)
  const index = ids.indexOf(current)
  let next: Tab | undefined
  if (event.key === 'Home') next = ids[0]
  else if (event.key === 'End') next = ids.at(-1)
  else if (event.key === 'ArrowLeft') next = ids[(index + ids.length - 1) % ids.length]
  else if (event.key === 'ArrowRight') next = ids[(index + 1) % ids.length]
  if (!next) return
  event.preventDefault()
  tab.value = next
  document.getElementById(`${uid}-tab-${next}`)?.focus()
}

const heatmap = ref<HTMLElement>()
const tooltip = shallowRef<{ cell: UsageHeatDay; x: number; y: number; below: boolean }>()
let tooltipAnchor: HTMLButtonElement | undefined
let pendingTooltip: ReturnType<typeof setTimeout> | undefined

const heatResizeObservers = new WeakMap<HTMLElement, ResizeObserver>()
const vAlignRecent: ObjectDirective<HTMLElement> = {
  mounted(element) {
    let previousEnd = element.scrollWidth - element.clientWidth
    element.scrollLeft = previousEnd
    const observer = new ResizeObserver(() => {
      const end = element.scrollWidth - element.clientWidth
      if (element.scrollLeft >= Math.min(previousEnd, end) - 2) element.scrollLeft = end
      previousEnd = end
    })
    observer.observe(element)
    heatResizeObservers.set(element, observer)
  },
  unmounted(element) {
    heatResizeObservers.get(element)?.disconnect()
  }
}

function tabStopDay(index: number, start: number, end: number) {
  const day = rovingDays.value[index]
  return day != null && day >= start && day <= end ? day : end
}

function keepTooltip() {
  clearTimeout(pendingTooltip)
}

function hideTooltip() {
  keepTooltip()
  tooltip.value = undefined
  tooltipAnchor = undefined
}

function leaveTooltip() {
  keepTooltip()
  pendingTooltip = setTimeout(() => {
    if (document.activeElement !== tooltipAnchor) hideTooltip()
  }, 110)
}

function placeTooltip(cell: UsageHeatDay, target: HTMLButtonElement) {
  const heatBounds = heatmap.value?.getBoundingClientRect()
  const scrollBounds = target.closest('.usage-heat-scroll')?.getBoundingClientRect()
  if (!heatBounds || !scrollBounds) return
  const bounds = target.getBoundingClientRect()
  if (bounds.right <= scrollBounds.left + 35 || bounds.left >= scrollBounds.right) {
    hideTooltip()
    return
  }
  keepTooltip()
  tooltipAnchor = target
  const routeTop = heatmap.value?.closest('.settings-content')?.getBoundingClientRect().top ?? 0
  const below = bounds.top - Math.max(0, routeTop) < 146
  const width = Math.min(204, heatBounds.width)
  const center = bounds.left - heatBounds.left + bounds.width / 2
  tooltip.value = {
    cell,
    x: Math.max(0, Math.min(heatBounds.width - width, center - width / 2)),
    y: (below ? bounds.bottom + 4 : bounds.top - 4) - heatBounds.top,
    below
  }
}

function showDay(event: Event, cell: UsageHeatDay, block: number) {
  if (event.type === 'pointerenter' && (event as PointerEvent).pointerType === 'touch') return
  if (event.type === 'focus') rovingDays.value[block] = cell.day
  placeTooltip(cell, event.currentTarget as HTMLButtonElement)
}

function onHeatScroll(event: Event) {
  if (tooltip.value && tooltipAnchor && (event.currentTarget as HTMLElement).contains(tooltipAnchor)) {
    // A pointer-open tooltip should be tied to the day under the pointer.
    if (document.activeElement === tooltipAnchor) placeTooltip(tooltip.value.cell, tooltipAnchor)
    else hideTooltip()
  }
}

function navigateHeatmap(event: KeyboardEvent, cell: UsageHeatDay, start: number, end: number) {
  if (event.key === 'Escape' && tooltip.value) {
    event.preventDefault()
    event.stopPropagation()
    hideTooltip()
    return
  }
  const move: Record<string, number> = {
    ArrowLeft: cell.day - 7, ArrowRight: cell.day + 7,
    ArrowUp: cell.day - 1, ArrowDown: cell.day + 1,
    Home: start, End: end
  }
  const next = move[event.key]
  if (next == null) return
  event.preventDefault()
  const target = event.currentTarget as HTMLButtonElement
  const grid = target.closest('.usage-heat-cells')
  const neighbor = grid?.querySelector<HTMLButtonElement>(`[data-day="${Math.min(end, Math.max(start, next))}"]`)
  const scroll = target.closest<HTMLElement>('.usage-heat-scroll')
  if (!neighbor || !scroll) return
  const bounds = neighbor.getBoundingClientRect()
  const viewport = scroll.getBoundingClientRect()
  if (bounds.left < viewport.left + 36) scroll.scrollLeft -= viewport.left + 36 - bounds.left
  else if (bounds.right > viewport.right) scroll.scrollLeft += bounds.right - viewport.right
  neighbor.focus({ preventScroll: true })
}

watch([visibleHeatBlocks, metric], hideTooltip)
onBeforeUnmount(hideTooltip)

const drawer = ref<HTMLDialogElement>()
const detail = shallowRef<Detail>()
let drawerTrigger: HTMLElement | undefined
const detailTitle = computed(() => detail.value?.type === 'request' ? '请求详情' : detail.value?.type === 'providers' ? '供应商详情' : '模型详情')
const detailTotals = computed(() => {
  const item = detail.value
  return item?.type === 'request' ? recordUsage(item.record) : item?.group ?? blankUsage()
})

async function openDetail(item: Detail, event: Event) {
  const target = event.currentTarget as HTMLElement
  const row = target.closest('tr')
  drawerTrigger = row?.querySelector('button') ?? target
  detail.value = item
  await nextTick()
  if (drawer.value && !drawer.value.open) drawer.value.showModal()
}

function closeDetail() {
  const dialog = drawer.value
  if (!dialog?.open) return
  const trigger = drawerTrigger
  drawerTrigger = undefined
  // Keep the current detail rendered while the exit transition runs in the top layer.
  dialog.close()
  if (trigger?.isConnected) trigger.focus({ preventScroll: true })
}

function backdropClick(event: MouseEvent) {
  if (event.target === drawer.value) closeDetail()
}
</script>

<template>
  <section class="usage-dashboard" aria-label="用量" :aria-busy="loading || undefined">
    <p v-if="error" class="usage-error" role="alert">用量加载失败：{{ error }}</p>
    <p v-else-if="loading && hasData" class="usage-refreshing" role="status">正在刷新用量…</p>
    <section class="usage-card" aria-label="用量总览">
      <div class="usage-kpis" role="group" aria-label="热力图指标">
        <button v-for="kpi in kpis" :key="kpi.id" type="button" class="usage-kpi"
          :aria-pressed="metric === kpi.id" :title="kpi.exact || undefined" @click="metric = kpi.id">
          <span>{{ kpi.label }}</span>
          <strong>{{ showTotals ? kpi.value : '—' }}</strong>
        </button>
      </div>
      <div v-show="expanded" :id="`${uid}-breakdown`" class="usage-breakdown">
        <div v-for="item in tokenBreakdown(totals)" :key="item.label">
          <span>{{ item.label }}</span>
          <strong :title="showTotals ? integer.format(item.value) : undefined">{{ showTotals ? compact.format(item.value) : '—' }}</strong>
        </div>
      </div>
      <div class="usage-divider">
        <button type="button" class="usage-expand" :aria-expanded="expanded" :aria-controls="`${uid}-breakdown`"
          :aria-label="expanded ? '收起 Tokens 明细' : '展开 Tokens 明细'" @click="expanded = !expanded">
          <ChevronDown :size="15" :class="{ 'usage-reversed': expanded }" aria-hidden="true" />
        </button>
      </div>
      <section ref="heatmap" class="usage-heatmap" :aria-labelledby="`${uid}-heat-title`">
        <h3 :id="`${uid}-heat-title`">用量热力图</h3>
        <p class="usage-heat-caption">最近 53 周的每日用量<span v-if="blocksAvailable > 1">，历史区间使用相同色阶</span></p>
        <p v-if="isInitialLoading" class="usage-message" role="status">正在加载用量…</p>
        <p v-else-if="error && !hasDailyActivity" class="usage-message">暂无可显示的每日用量。</p>
        <template v-else>
          <div v-for="(block, index) in visibleHeatBlocks" :key="block.start" class="usage-heat-block">
            <div :id="`${uid}-range-${index}`" class="usage-heat-range">
              <strong>{{ dateFormat.format(heatDayDate(block.start)) }} – {{ dateFormat.format(heatDayDate(block.shownEnd)) }}</strong>
              <span v-if="hasDailyActivity">{{ compact.format(block.totals.tokens) }} Tokens · {{ integer.format(block.totals.calls) }} 次请求</span>
              <span v-else>暂无每日用量</span>
            </div>
            <div v-align-recent class="usage-heat-scroll" role="group" :aria-labelledby="`${uid}-range-${index}`" @scroll.passive="onHeatScroll">
              <div class="usage-heat-grid">
                <div class="usage-heat-months" aria-hidden="true">
                  <span v-for="month in block.months" :key="month.column" :class="{ 'usage-end-month': month.column >= 52 }" :style="{ gridColumn: month.column }">{{ month.month }}月</span>
                </div>
                <div class="usage-heat-weekdays" aria-hidden="true"><span>周一</span><span>周三</span><span>周五</span><span>周日</span></div>
                <div class="usage-heat-cells">
                  <template v-for="cell in block.cells" :key="cell.key">
                    <span v-if="cell.future" class="usage-heat-cell" aria-hidden="true" />
                    <button v-else type="button" class="usage-heat-cell" :data-level="cell.level" :data-day="cell.day"
                      :aria-label="tooltipDateFormat.format(heatDayDate(cell.day))"
                      :aria-describedby="tooltip?.cell.day === cell.day ? `${uid}-heat-tip` : undefined"
                      :tabindex="tabStopDay(index, block.start, block.shownEnd) === cell.day ? 0 : -1"
                      @pointerenter="showDay($event, cell, index)" @pointerleave="leaveTooltip"
                      @focus="showDay($event, cell, index)" @blur="hideTooltip" @click="showDay($event, cell, index)"
                      @keydown="navigateHeatmap($event, cell, block.start, block.shownEnd)" />
                  </template>
                </div>
              </div>
            </div>
            <div class="usage-heat-legend" :aria-label="`颜色由浅到深表示${kpis.find(kpi => kpi.id === metric)?.label}由低到高`">
              <span>少</span><i v-for="level in 5" :key="level" :data-level="level - 1" aria-hidden="true" /><span>多</span>
            </div>
          </div>
          <div v-if="blocksAvailable > 1" class="usage-history">
            <button v-if="olderBlocks < blocksAvailable - 1" type="button" class="usage-action"
              @click="olderBlocks++">显示更早的 53 周 <ChevronDown :size="14" aria-hidden="true" /></button>
            <button v-if="olderBlocks > 0" type="button" class="usage-action"
              @click="olderBlocks = 0">收起历史 <ChevronDown :size="14" class="usage-reversed" aria-hidden="true" /></button>
          </div>
        </template>
        <div v-if="tooltip" :id="`${uid}-heat-tip`" class="usage-heat-tip" role="tooltip"
          :class="{ 'usage-heat-tip-below': tooltip.below }" :style="{ left: `${tooltip.x}px`, top: `${tooltip.y}px` }" @pointerenter="keepTooltip" @pointerleave="leaveTooltip">
          <strong>{{ tooltipDateFormat.format(heatDayDate(tooltip.cell.day)) }}</strong>
          <dl>
            <div><dt>Tokens</dt><dd>{{ integer.format(tooltip.cell.totals.tokens) }}</dd></div>
            <div><dt>请求</dt><dd>{{ integer.format(tooltip.cell.totals.calls) }}</dd></div>
            <div v-if="metric === 'cache'"><dt>缓存命中率</dt><dd>{{ formatHitRate(tooltip.cell.totals) }}</dd></div>
          </dl>
        </div>
      </section>
    </section>

    <section class="usage-card usage-log" aria-label="用量明细">
      <div class="usage-log-toolbar">
        <div class="usage-tabs" role="tablist" aria-label="用量明细视图">
          <button v-for="entry in tabs" :id="`${uid}-tab-${entry.id}`" :key="entry.id" type="button" role="tab"
            :aria-selected="tab === entry.id" :aria-controls="`${uid}-panel`" :tabindex="tab === entry.id ? 0 : -1"
            @click="tab = entry.id" @keydown="navigateTabs($event, entry.id)">
            {{ entry.label }} <span v-if="!(isInitialLoading || (error && !hasData))" class="usage-count">{{ integer.format(entry.count) }}</span>
          </button>
        </div>
        <div v-if="tab === 'requests'" class="usage-filters">
          <button v-if="query?.date" type="button" class="usage-action" :aria-label="`清除日期筛选 ${query.date}`"
            :disabled="loading" @click="changeQuery({ date: undefined, page: 1 })">{{ query.date }} <X :size="13" aria-hidden="true" /></button>
          <label class="usage-filter">
            <ListFilter :size="15" aria-hidden="true" />
            <select aria-label="请求状态" :value="status" :disabled="loading" @change="changeStatus">
              <option value="all">全部状态</option><option value="success">成功</option><option value="failure">失败</option>
            </select>
            <ChevronDown :size="14" aria-hidden="true" />
          </label>
        </div>
      </div>
      <div :id="`${uid}-panel`" role="tabpanel" :aria-labelledby="`${uid}-tab-${tab}`">
        <p v-if="!requestLogsAvailable" class="usage-lan-note">当前连接仅提供汇总用量。</p>
        <p v-if="tab === 'requests' && loading" class="usage-message" role="status">正在加载请求日志…</p>
        <p v-else-if="tab === 'requests' && error" class="usage-message">暂无可显示的请求日志。</p>
        <div v-else-if="tab === 'requests' ? records.length : groups.length" class="usage-table-scroll" tabindex="0" role="region" aria-label="用量明细表格">
          <table v-if="tab === 'requests'" class="usage-table usage-requests">
            <thead><tr>
              <th scope="col">时间</th><th scope="col">供应商</th><th scope="col">模型</th><th scope="col">状态</th>
              <th scope="col" class="usage-number">新增输入</th><th scope="col" class="usage-number">输出</th>
              <th scope="col" class="usage-number">缓存读取</th><th scope="col" class="usage-number">耗时</th>
            </tr></thead>
            <tbody>
              <tr v-for="(record, index) in records" :key="`${record.timestamp}-${index}`" @click="openDetail({ type: 'request', record }, $event)">
                <th scope="row"><button type="button" class="usage-row-button" aria-haspopup="dialog"
                  :aria-label="`查看 ${record.model || '未知模型'} 于 ${formatTimestamp(record.timestamp)} 的请求详情`"
                  @click.stop="openDetail({ type: 'request', record }, $event)">{{ formatTimestamp(record.timestamp) }}</button></th>
                <td class="usage-table-name" :title="record.provider">{{ record.provider || '—' }}</td>
                <td class="usage-table-name" :title="record.model">{{ record.model || '—' }}</td>
                <td><span class="usage-status" :class="record.success ? 'is-success' : 'is-failure'">{{ record.success ? '成功' : '失败' }}</span></td>
                <td class="usage-number">{{ compact.format(recordUsage(record).input) }}</td>
                <td class="usage-number">{{ compact.format(record.outputTokens) }}</td>
                <td class="usage-number">{{ compact.format(record.cachedInputTokens ?? 0) }}</td>
                <td class="usage-number">{{ formatElapsed(record.elapsedMs) }}</td>
              </tr>
            </tbody>
          </table>
          <table v-else class="usage-table usage-aggregates">
            <thead><tr>
              <th scope="col">{{ tab === 'providers' ? '供应商' : '模型' }}</th><th scope="col">{{ tab === 'providers' ? '模型数' : '供应商' }}</th>
              <th scope="col" class="usage-number">请求数</th><th scope="col" class="usage-number">失败数</th>
              <th scope="col" class="usage-number">总 Tokens</th><th scope="col" class="usage-number">缓存命中率</th><th scope="col" class="usage-number">平均耗时</th>
            </tr></thead>
            <tbody>
              <tr v-for="group in groups" :key="group.key" @click="openDetail({ type: tab === 'providers' ? 'providers' : 'models', group }, $event)">
                <th scope="row"><button type="button" class="usage-row-button usage-table-name"
                  :aria-label="`查看 ${group.name} 的用量详情`" :title="group.name" aria-haspopup="dialog"
                  @click.stop="openDetail({ type: tab === 'providers' ? 'providers' : 'models', group }, $event)">{{ group.name }}</button></th>
                <td class="usage-table-name" :title="tab === 'models' ? group.providers.join('、') : undefined">{{ tab === 'providers' ? integer.format(group.models.length) : group.providers.join('、') || '—' }}</td>
                <td class="usage-number">{{ integer.format(group.calls) }}</td>
                <td class="usage-number">{{ integer.format(group.failures) }}</td>
                <td class="usage-number" :title="integer.format(group.tokens)">{{ compact.format(group.tokens) }}</td>
                <td class="usage-number">{{ formatHitRate(group) }}</td>
                <td class="usage-number">{{ formatElapsed(group.avgLatencyMs) }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p v-else-if="loading" class="usage-message" role="status">正在加载用量汇总…</p>
        <p v-else-if="error" class="usage-message">暂无可显示的用量明细。</p>
        <p v-else class="usage-message">{{ tab === 'requests' ? (status === 'all' && !query?.date ? '暂无请求日志。' : '没有符合筛选条件的请求。') : '暂无用量汇总。' }}</p>
        <nav v-if="tab === 'requests' && (pageCount > 1 || page > 1)" class="usage-pagination" aria-label="请求日志分页">
          <span>第 {{ integer.format(page) }} / {{ integer.format(pageCount) }} 页</span>
          <button type="button" class="usage-action" aria-label="上一页" :disabled="page <= 1 || loading"
            @click="changeQuery({ page: page - 1 })"><ChevronLeft :size="16" aria-hidden="true" /></button>
          <button type="button" class="usage-action" aria-label="下一页" :disabled="page >= pageCount || loading"
            @click="changeQuery({ page: page + 1 })"><ChevronRight :size="16" aria-hidden="true" /></button>
        </nav>
      </div>
    </section>

    <dialog v-app-overlay="'modal'" ref="drawer" class="usage-drawer" :aria-labelledby="`${uid}-drawer-title`"
      @cancel.prevent="closeDetail" @click="backdropClick">
      <WorkspaceSidePanel v-if="detail" mode="dialog" class="usage-drawer-content"
        close-label="关闭详情" @close="closeDetail">
        <template #header>
          <h2 :id="`${uid}-drawer-title`">{{ detailTitle }}</h2>
        </template>
        <div class="usage-drawer-body">
          <section>
            <h3>基本信息</h3>
            <dl class="usage-detail-list" v-if="detail.type === 'request'">
              <div><dt>时间</dt><dd>{{ formatTimestamp(detail.record.timestamp) }}</dd></div>
              <div><dt>供应商</dt><dd>{{ detail.record.provider || '—' }}</dd></div>
              <div><dt>模型</dt><dd>{{ detail.record.model || '—' }}</dd></div>
              <div><dt>状态</dt><dd class="usage-status" :class="detail.record.success ? 'is-success' : 'is-failure'">{{ detail.record.success ? '成功' : '失败' }}</dd></div>
            </dl>
            <dl v-else class="usage-detail-list">
              <div><dt>{{ detail.type === 'providers' ? '供应商' : '模型' }}</dt><dd>{{ detail.group.name }}</dd></div>
              <div><dt>{{ detail.type === 'providers' ? '模型' : '供应商' }}</dt><dd>{{ (detail.type === 'providers' ? detail.group.models : detail.group.providers).join('、') || '—' }}</dd></div>
              <div><dt>请求数</dt><dd>{{ integer.format(detail.group.calls) }}</dd></div>
              <div><dt>失败数</dt><dd>{{ integer.format(detail.group.failures) }}</dd></div>
            </dl>
          </section>
          <section>
            <h3>Tokens 用量</h3>
            <dl class="usage-detail-list">
              <div v-for="item in tokenBreakdown(detailTotals)" :key="item.label"><dt>{{ item.label }}</dt><dd>{{ integer.format(item.value) }}</dd></div>
              <div><dt>总输入</dt><dd>{{ integer.format(detailTotals.totalInput) }}</dd></div>
              <div class="usage-detail-total"><dt>总 Tokens</dt><dd>{{ integer.format(detailTotals.tokens) }}</dd></div>
            </dl>
          </section>
          <section>
            <h3>性能</h3>
            <dl class="usage-detail-list">
              <div><dt>{{ detail.type === 'request' ? '耗时' : '平均耗时' }}</dt><dd>{{ formatElapsed(detail.type === 'request' ? detail.record.elapsedMs : detail.group.avgLatencyMs) }}</dd></div>
            </dl>
          </section>
        </div>
      </WorkspaceSidePanel>
    </dialog>
  </section>
</template>

<style scoped>
.usage-dashboard {
  --heat-0: light-dark(#ededf0, #2b3035);
  --heat-1: light-dark(#bed7e1, #23414d);
  --heat-2: light-dark(#8bbccf, #32667a);
  --heat-3: light-dark(#3e89a6, #4597b5);
  --heat-4: light-dark(#326d85, #71c2df);
  --usage-line: var(--border-strong);
  --usage-subtle: light-dark(#eeeef1, #323438);
  --usage-pad: clamp(14px, 2.4vw, 22px);
  display: grid;
  min-width: 0;
  gap: 24px;
  color: var(--text);
  font: var(--font-weight-normal) var(--text-base)/var(--leading-normal) var(--font-sans);
  font-variant-numeric: tabular-nums;
}

.usage-dashboard button { font: inherit; transition: none; }
.usage-dashboard :is(button, select, .usage-table-scroll):focus-visible {
  outline: 2px solid light-dark(#326d85, #71c2df);
  outline-offset: -2px;
}

.usage-card {
  min-width: 0;
  background: var(--surface-raised);
  border: 1px solid var(--usage-line);
  border-radius: var(--radius-popover);
}

.usage-kpis { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); }
.usage-kpis > :first-child { border-top-left-radius: inherit; }
.usage-kpis > :last-child { border-top-right-radius: inherit; }
.usage-kpis { border-radius: inherit; }

.usage-kpis > button,
.usage-breakdown > div {
  display: grid;
  align-content: start;
  gap: 4px;
  min-width: 0;
  padding: 14px var(--usage-pad) 17px;
  color: var(--text-secondary);
  text-align: left;
}

.usage-kpis > button {
  position: relative;
  border: 0;
  background: transparent;
  cursor: pointer;
}

.usage-kpis > button:hover { background: var(--surface-hover); }
.usage-kpis > button[aria-pressed="true"] { color: var(--text); }
.usage-kpis > button[aria-pressed="true"]::after {
  position: absolute;
  z-index: 1;
  inset: auto 0 -1px;
  height: 2px;
  background: currentColor;
  content: '';
}

.usage-kpi strong {
  font-size: clamp(var(--text-lg-plus), 2.9vw, var(--text-2xl));
  font-weight: var(--font-weight-bold);
  line-height: var(--leading-tight);
  overflow-wrap: anywhere;
}

.usage-breakdown {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  border-top: 1px solid var(--usage-line);
}

.usage-breakdown > div { padding-block: 10px 14px; }
.usage-breakdown strong { font-size: var(--text-lg-plus); font-weight: var(--font-weight-medium); }
.usage-divider { position: relative; border-top: 1px solid var(--usage-line); }
.usage-divider .usage-expand {
  position: absolute;
  z-index: 2;
  inset: 0 auto auto 50%;
  display: grid;
  width: 29px;
  height: 29px;
  place-items: center;
  padding: 0;
  translate: -50% -50%;
  color: var(--text-secondary);
  background: var(--surface-raised);
  border: 1px solid var(--usage-line);
  border-radius: 50%;
  cursor: pointer;
}
.usage-divider .usage-expand:hover { color: var(--text); background: var(--surface-subtle); }
.usage-reversed { rotate: 180deg; }

.usage-heatmap {
  position: relative;
  container-type: inline-size;
  padding: 25px var(--usage-pad) 15px;
}
.usage-heatmap h3, .usage-drawer-body h3 {
  margin: 0;
  font-size: var(--text-lg);
  font-weight: var(--font-weight-bold);
  line-height: var(--leading-compact);
}
.usage-heat-caption {
  margin: 3px 0 16px;
  color: var(--text-muted);
  font-size: var(--text-md);
}
.usage-heat-block + .usage-heat-block { margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--usage-line); }
.usage-heat-range {
  display: flex;
  align-items: baseline;
  flex-wrap: wrap;
  gap: 2px 10px;
  margin-bottom: 8px;
  color: var(--text-muted);
  font-size: var(--text-md);
}
.usage-heat-range strong { color: var(--text); font-size: var(--text-base); font-weight: var(--font-weight-medium); }
.usage-heat-scroll { overflow: auto hidden; overscroll-behavior-x: contain; }
.usage-heat-grid {
  --heat-gap: 3px;
  --heat-cell: clamp(9px, calc((100cqi - 194px) / 53), 22px);
  display: grid;
  grid-template: auto auto / 35px auto;
  width: max-content;
  margin-inline: auto;
  padding: 1px 2px 3px 1px;
}
.usage-heat-grid::before {
  position: sticky;
  z-index: 1;
  left: 0;
  grid-area: 1 / 1;
  background: var(--surface-raised);
  content: '';
}
.usage-heat-months, .usage-heat-cells {
  display: grid;
  grid-template-columns: repeat(53, var(--heat-cell));
  gap: var(--heat-gap);
}
.usage-heat-months {
  grid-column: 2;
  grid-row: 1;
  padding-bottom: 4px;
  color: var(--text-muted);
  font-size: var(--text-xs);
  white-space: nowrap;
}
.usage-heat-months span { grid-row: 1; }
.usage-heat-months .usage-end-month { justify-self: end; }
.usage-heat-weekdays {
  position: sticky;
  z-index: 1;
  left: 0;
  grid-area: 2 / 1;
  display: grid;
  grid-template-rows: repeat(4, var(--heat-cell));
  gap: calc(var(--heat-cell) + var(--heat-gap) * 2);
  align-items: center;
  color: var(--text-muted);
  background: var(--surface-raised);
  font-size: var(--text-xs);
  white-space: nowrap;
}
.usage-heat-cells { grid-area: 2 / 2; grid-auto-flow: column; grid-template-rows: repeat(7, var(--heat-cell)); }
.usage-heat-cells > .usage-heat-cell {
  width: 100%;
  height: 100%;
  min-width: 0;
  padding: 0;
  border: 0;
  border-radius: clamp(2px, 0.38cqi, 5px);
}
.usage-heat-cell[data-day] { cursor: pointer; }
.usage-heat-cell[data-day]:hover { outline: 1px solid var(--heat-4); outline-offset: 0; }
.usage-heat-cells > .usage-heat-cell:focus-visible { outline: 2px solid var(--text); outline-offset: 0; }
.usage-heat-legend {
  display: flex;
  justify-content: flex-end;
  align-items: center;
  gap: 6px;
  margin-top: 6px;
  color: var(--text-muted);
  font-size: var(--text-xs);
}
.usage-heat-legend i { width: 11px; height: 11px; border-radius: 2px; }
[data-level="0"] { background: var(--heat-0); }
[data-level="1"] { background: var(--heat-1); }
[data-level="2"] { background: var(--heat-2); }
[data-level="3"] { background: var(--heat-3); }
[data-level="4"] { background: var(--heat-4); }
.usage-heat-tip {
  position: absolute;
  z-index: 3;
  box-sizing: border-box;
  width: min(204px, 100%);
  padding: 12px 14px;
  transform: translateY(-100%);
  color: var(--text);
  background: var(--surface-raised);
  border: 1px solid var(--usage-line);
  border-radius: var(--radius-popover);
  box-shadow: var(--popover-shadow);
  font-size: var(--text-md);
}
.usage-heat-tip.usage-heat-tip-below { transform: none; }
.usage-heat-tip dl { display: grid; gap: 4px; margin: 7px 0 0; }
.usage-heat-tip dl > div { display: flex; justify-content: space-between; gap: 8px; }
.usage-heat-tip dt { color: var(--text-secondary); }
.usage-heat-tip dd { margin: 0; }
.usage-history { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 8px; }

.usage-log { overflow: hidden; }
.usage-log-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 0 12px;
  padding-inline: var(--usage-pad);
  border-bottom: 1px solid var(--usage-line);
}
.usage-tabs, .usage-filters { display: flex; align-items: center; min-width: 0; }
.usage-tabs { flex-wrap: wrap; gap: clamp(8px, 2vw, 20px); }
.usage-tabs button {
  display: flex;
  position: relative;
  align-items: center;
  gap: 5px;
  padding: 12px 2px;
  border: 0;
  color: var(--text-secondary);
  background: transparent;
  white-space: nowrap;
  cursor: pointer;
}
.usage-tabs button[aria-selected="true"] { color: var(--text); font-weight: var(--font-weight-bold); }
.usage-tabs button:hover { color: var(--text); }
.usage-tabs button[aria-selected="true"]::after {
  position: absolute;
  inset: auto 0 -1px;
  height: 2px;
  border-radius: 2px 2px 0 0;
  background: currentColor;
  content: '';
}
.usage-count {
  padding: 1px 5px;
  color: var(--text-muted);
  background: var(--usage-subtle);
  border-radius: 4px;
  font-size: var(--text-xs);
  font-weight: var(--font-weight-medium);
}
.usage-filters { flex-wrap: wrap; gap: 5px; padding-block: 5px; }
.usage-filter { position: relative; display: inline-flex; align-items: center; color: var(--text-secondary); }
.usage-filter svg { position: absolute; inset-inline-start: 7px; pointer-events: none; }
.usage-filter svg:last-child { inset-inline: auto 7px; }
.usage-filter select {
  appearance: none;
  padding: 6px 25px 6px 28px;
  color: inherit;
  background: var(--surface-raised);
  border: 0;
  border-radius: 5px;
  font: inherit;
  font-size: var(--text-md);
  cursor: pointer;
}
.usage-filter select:hover:not(:disabled) { background: var(--surface-subtle); }
.usage-filter select:disabled { opacity: 0.6; cursor: default; }
.usage-table-scroll { min-width: 0; overflow-x: auto; overscroll-behavior-x: contain; }
.usage-table {
  width: 100%;
  min-width: 560px;
  border-collapse: collapse;
  font-size: var(--text-md);
  text-align: left;
  white-space: nowrap;
}
.usage-table :is(th, td) { padding: 10px; text-align: left; }
.usage-table tr > :first-child { padding-inline-start: var(--usage-pad); }
.usage-table tr > :last-child { padding-inline-end: var(--usage-pad); }
.usage-table thead { color: var(--text-secondary); background: var(--usage-subtle); }
.usage-table thead th { font-weight: var(--font-weight-medium); }
.usage-table tbody tr { border-top: 1px solid var(--usage-line); cursor: pointer; }
.usage-table tbody tr:hover, .usage-table tbody tr:focus-within { background: var(--surface-hover); }
.usage-table th[scope="row"] { font-weight: var(--font-weight-normal); }
.usage-table tbody tr > th { padding-block: 5px; }
.usage-table .usage-table-name { max-width: 185px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.usage-table .usage-row-button {
  display: block;
  padding: 5px 2px;
  margin-inline-start: -2px;
  border: 0;
  border-radius: 3px;
  color: inherit;
  background: transparent;
  text-align: left;
  white-space: nowrap;
  cursor: pointer;
}
.usage-table .usage-number { text-align: right; }
.usage-status { font-size: var(--text-sm); font-weight: var(--font-weight-medium); }
.usage-status.is-success { color: var(--success-text); }
.usage-status.is-failure { color: var(--danger-text); }
.usage-error, .usage-refreshing, .usage-lan-note, .usage-message {
  margin: 0;
  color: var(--text-muted);
  font-size: var(--text-md);
  overflow-wrap: anywhere;
}
.usage-error, .usage-refreshing { margin-bottom: -13px; }
.usage-error { color: var(--danger-text); }
.usage-lan-note { padding: 8px var(--usage-pad); }
.usage-message { padding: 18px var(--usage-pad); }
.usage-heatmap .usage-message { padding: 5px 0 10px; }
.usage-pagination {
  display: flex;
  justify-content: flex-end;
  align-items: center;
  gap: 5px;
  padding: 6px var(--usage-pad);
  border-top: 1px solid var(--usage-line);
  color: var(--text-muted);
  font-size: var(--text-sm);
}
.usage-pagination span { margin-inline-end: 3px; }
.usage-action {
  display: inline-flex;
  min-height: 28px;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 3px 6px;
  color: var(--text-secondary);
  background: transparent;
  border: 0;
  border-radius: 5px;
  font-size: var(--text-md);
  cursor: pointer;
}
.usage-action:hover:not(:disabled) { color: var(--text); background: var(--surface-hover); }
.usage-action:disabled { opacity: 0.4; cursor: default; }

.usage-drawer {
  position: fixed;
  inset: var(--app-titlebar-height, 0) 0 0 auto;
  box-sizing: border-box;
  width: min(465px, 100%);
  height: calc(100% - var(--app-titlebar-height, 0px));
  max-width: none;
  max-height: none;
  margin: 0;
  padding: 0;
  overflow: hidden;
  border: 1px solid var(--usage-line);
  border-radius: var(--radius-dialog) 0 0 var(--radius-dialog);
  color: var(--text);
  background: var(--surface-raised);
  box-shadow: var(--dialog-shadow);
}
.usage-drawer::backdrop { background: light-dark(rgb(0 0 0 / 35%), rgb(0 0 0 / 52%)); }
.usage-drawer:not([open]), .usage-drawer:not([open])::backdrop { pointer-events: none; }

@media (prefers-reduced-motion: no-preference) {
  .usage-drawer {
    --drawer-duration: 220ms;
    translate: 100% 0;
    transition:
      translate var(--drawer-duration) cubic-bezier(0.4, 0, 1, 1),
      display var(--drawer-duration) allow-discrete,
      overlay var(--drawer-duration) allow-discrete;
  }
  .usage-drawer[open] {
    translate: 0 0;
    transition-timing-function: cubic-bezier(0.22, 1, 0.36, 1);
  }
  .usage-drawer::backdrop {
    opacity: 0;
    transition:
      opacity var(--drawer-duration) ease,
      display var(--drawer-duration) allow-discrete,
      overlay var(--drawer-duration) allow-discrete;
  }
  .usage-drawer[open]::backdrop { opacity: 1; }

  @starting-style {
    .usage-drawer[open] { translate: 100% 0; }
    .usage-drawer[open]::backdrop { opacity: 0; }
  }
}

.usage-drawer-content { height: 100%; }
.usage-drawer-body {
  display: grid;
  flex: 1;
  min-height: 0;
  align-content: start;
  gap: 18px;
  padding: 17px var(--usage-pad) 24px;
  overflow: auto;
}
.usage-drawer-body h3 { margin-bottom: 8px; }
.usage-detail-list { margin: 0; padding: 5px 0; border: 1px solid var(--usage-line); border-radius: var(--radius-popover); }
.usage-detail-list > div {
  display: grid;
  grid-template-columns: auto minmax(0, 1fr);
  align-items: baseline;
  gap: 14px;
  padding: 8px 14px;
}
.usage-detail-list dt { color: var(--text-secondary); }
.usage-detail-list dd { min-width: 0; margin: 0; text-align: right; overflow-wrap: anywhere; }
.usage-detail-list .usage-detail-total { border-top: 1px solid var(--usage-line); font-weight: var(--font-weight-medium); }

@media (max-width: 550px) {
  .usage-kpis > button { padding-inline: 10px; }
  .usage-breakdown > div { padding-inline: 8px; font-size: var(--text-sm); }
  .usage-breakdown strong { font-size: var(--text-base); }
}
</style>
