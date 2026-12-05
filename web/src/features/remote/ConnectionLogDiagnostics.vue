<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  CONNECTION_SHOWN, durationMsText, errorName, eventSentence, eventTime, newestFirst, summarizeConnections, transportName,
  type ConnectionLogState,
} from './connectionLog'
import type { ConnectionEventDto } from './telemetry'

/** 管理员看这台电脑的连接记录：最近 24 小时的汇总 + 最新的事件，一眼看出网络是不是不好 */
const props = defineProps<{ state: ConnectionLogState }>()
const { t } = useI18n()

const events = computed(() => (props.state.status === 'ready' ? newestFirst(props.state.log.events) : []))
const summary = computed(() => summarizeConnections(events.value))
const shown = computed(() => events.value.slice(0, CONNECTION_SHOWN))

const duration = (ms: number | null) => (ms == null ? '—' : durationMsText(ms, t))
const failureText = computed(() => summary.value.failures
  .map((f) => t('remote.diagnostics.connections.errorCount', { name: errorName(f.error, t), n: f.count }))
  .join(' · '))

const sourceName = (e: ConnectionEventDto) =>
  e.source === 'server' || e.source === 'agent' ? t(`remote.diagnostics.connections.${e.source}`) : e.source

/** 原始代码和用的哪套 TLS，小字跟在后面 */
const extra = (e: ConnectionEventDto) => [e.code, e.transport ? transportName(e.transport, t) : ''].filter(Boolean).join(' · ')

const bad = (e: ConnectionEventDto) => e.outcome === 'failed' || e.outcome === 'timeout' || e.outcome === 'error'
</script>

<template>
  <section data-testid="diagnostics-connections" :data-status="state.status">
    <h3 class="mb-2 text-sm font-medium" style="color: var(--pc-text-muted)">{{ t('remote.diagnostics.connections.title') }}</h3>
    <p v-if="state.status === 'loading'" class="muted text-sm">{{ t('remote.diagnostics.connections.loading') }}</p>
    <p v-else-if="state.status === 'unsupported'" class="muted text-sm">{{ t('remote.diagnostics.connections.unsupported') }}</p>
    <p v-else-if="state.status === 'failed'" class="break-words text-sm" style="color: #e5484d">{{ t('remote.diagnostics.connections.loadFailed', { msg: state.message }) }}</p>
    <p v-else-if="!events.length" class="muted text-sm">{{ t('remote.diagnostics.connections.empty') }}</p>
    <template v-else>
      <p class="mb-1 text-xs font-medium">{{ t('remote.diagnostics.connections.last24h') }}</p>
      <p v-if="!summary.count" class="muted text-sm">{{ t('remote.diagnostics.connections.quiet') }}</p>
      <dl v-else class="connection-metrics">
        <div><dt>{{ t('remote.diagnostics.connections.online') }}</dt><dd>{{ summary.online }}</dd></div>
        <div><dt>{{ t('remote.diagnostics.connections.drops') }}</dt><dd>{{ summary.drops }}</dd></div>
        <div><dt>{{ t('remote.diagnostics.connections.timeouts') }}</dt><dd>{{ summary.timeouts }}</dd></div>
        <div><dt>{{ t('remote.diagnostics.connections.median') }}</dt><dd>{{ duration(summary.medianOnlineMs) }}</dd></div>
        <div><dt>{{ t('remote.diagnostics.connections.longest') }}</dt><dd>{{ duration(summary.longestOnlineMs) }}</dd></div>
        <div>
          <dt>{{ t('remote.diagnostics.connections.connectFailed') }}</dt>
          <dd>{{ summary.connectFailed }}<div v-if="failureText" class="muted text-xs">{{ failureText }}</div></dd>
        </div>
        <div>
          <dt>{{ t('remote.diagnostics.connections.updates') }}</dt>
          <dd>
            {{ summary.updateOk }} / {{ summary.updateFailed }}
            <div v-if="summary.updateCancelled" class="muted text-xs">{{ t('remote.diagnostics.connections.cancelled', { n: summary.updateCancelled }) }}</div>
            <div v-if="summary.furthestPercent != null" class="muted text-xs">{{ t('remote.diagnostics.connections.furthest', { n: summary.furthestPercent }) }}</div>
          </dd>
        </div>
      </dl>
      <p v-if="summary.truncated" class="muted mt-1 text-xs">{{ t('remote.diagnostics.connections.truncated', { n: events.length }) }}</p>

      <details class="mt-3" open>
        <summary class="cursor-pointer text-xs font-medium">{{ t('remote.diagnostics.connections.recent', { n: shown.length }) }}</summary>
        <p class="muted mt-1 text-xs">{{ t('remote.diagnostics.connections.delayed') }}</p>
        <ol class="connection-events">
          <li v-for="(e, i) in shown" :key="i" data-testid="diagnostics-connection-event" :data-kind="e.kind" :data-outcome="e.outcome">
            <span class="muted time">{{ eventTime(e.at) }}</span>
            <span class="muted source">{{ sourceName(e) }}</span>
            <span class="what">
              <span :style="bad(e) ? 'color: #e5484d' : undefined">{{ eventSentence(e, t) }}</span>
              <span v-if="extra(e)" class="muted ml-2 text-xs">{{ extra(e) }}</span>
            </span>
          </li>
        </ol>
      </details>
    </template>
  </section>
</template>

<style scoped>
.muted { color: var(--pc-text-muted); }
.connection-metrics { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 9rem), 1fr)); gap: .5rem 1rem; font-size: .8125rem; }
.connection-metrics dt { color: var(--pc-text-muted); }
.connection-metrics dd { margin: .1rem 0 0; font-variant-numeric: tabular-nums; overflow-wrap: anywhere; }
.connection-events { margin-top: .25rem; max-height: 16rem; overflow-y: auto; border: 1px solid var(--el-border-color-lighter); border-radius: 4px; padding: .25rem .5rem; font-size: .8125rem; }
.connection-events li { display: flex; flex-wrap: wrap; column-gap: .75rem; padding: .15rem 0; }
.connection-events .time { font-variant-numeric: tabular-nums; }
.connection-events .source { min-width: 3.5rem; }
.connection-events .what { flex: 1 1 14rem; min-width: 0; overflow-wrap: anywhere; }
</style>
