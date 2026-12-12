<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import type { IceCandidateType, PublisherAttemptTelemetry, SessionTelemetryDto, TelemetryStat, ViewerFastAttemptTelemetry, ViewerNetworkTelemetry } from './telemetry'
import { PLAINTEXT_KEX, isPostQuantumKex } from './keyExchange'

const props = defineProps<{ session: SessionTelemetryDto }>()
const { t } = useI18n()
const label = (key: string) => t(`remote.diagnostics.media.${key}`)
const startup = computed(() => props.session.viewer?.startup)
const playback = computed(() => props.session.viewer?.playback)
const publisherAttempts = computed(() => props.session.agent?.publisherAttempts)
type Metric = [labelKey: string, reading: string]

function value(n: number | null | undefined): string {
  return typeof n === 'number' && Number.isFinite(n) ? String(Math.round(n * 10) / 10) : label('unmeasured')
}

function elapsed(ms: number | null | undefined): string {
  if (ms == null || !Number.isFinite(ms)) return label('unmeasured')
  return ms >= 1000 ? `${Math.round(ms / 10) / 100} s` : `${value(ms)} ms`
}

function percentiles(stat: TelemetryStat | null | undefined, second: 'p10' | 'p90' = 'p90'): string {
  return stat && stat.samples > 0 ? `${value(stat.p50)} / ${value(stat[second])}` : label('unmeasured')
}

function candidate(type: IceCandidateType | null | undefined): string | null {
  switch (type) {
    case 'host': case 'srflx': case 'prflx': case 'relay': return type
    default: return null
  }
}

function selectedPath(a: PublisherAttemptTelemetry | ViewerFastAttemptTelemetry): string {
  const local = candidate(a.localCandidateType)
  const remote = candidate(a.remoteCandidateType)
  if (!local && !remote) return label('unmeasured')
  const turn = local === 'relay' || remote === 'relay' ? 'turnSelected' : local && remote ? 'noTurn' : 'turnUnknown'
  return t('remote.diagnostics.media.pathValue', {
    route: label(turn), local: local ?? '—', remote: remote ?? '—',
  })
}

function outcomeText(outcome: PublisherAttemptTelemetry['outcome'] | ViewerFastAttemptTelemetry['outcome']): string {
  switch (outcome) {
    case 'connected': case 'failed': case 'cancelled': case 'pending': return label(outcome)
    case 'firstFrame': return label('frameReceived')
    default: return label('unknown')
  }
}

function agentModeText(mode: string | null | undefined): string {
  if (mode === 'service') return label('agentModeService')
  if (mode === 'user') return label('agentModeUser')
  return mode || label('unmeasured')
}

function tlsModeText(mode: string | null | undefined): string {
  if (mode === 'system') return label('tlsModeSystem')
  if (mode === 'managed') return label('tlsModeManaged')
  return mode || label('unmeasured')
}

const relayRate = computed(() => props.session.agent?.relayRate)
const lines = computed(() => props.session.viewer?.lines)
const network = computed(() => props.session.viewer?.network)

/** 快速线路每段撑了多久：几段，中位和最长 */
function fastSegmentsText(stat: TelemetryStat | null | undefined): string {
  if (!stat || stat.samples <= 0) return t('remote.diagnostics.media.fastSegmentsNone')
  return t('remote.diagnostics.media.fastSegmentsValue', { count: stat.samples, p50: elapsed(stat.p50), max: elapsed(stat.max) })
}

/** 控制端网络：类型、估计带宽、往返（浏览器不报的不写） */
function networkText(n: ViewerNetworkTelemetry): string {
  const parts = [n.effectiveType ?? label('unmeasured')]
  if (n.downlinkKbps != null) parts.push(`${n.downlinkKbps >= 1000 ? `${Math.round(n.downlinkKbps / 100) / 10} Mbps` : `${n.downlinkKbps} kbps`}`)
  if (n.rttMs != null) parts.push(`${n.rttMs} ms`)
  return parts.join(' · ')
}

/** 密钥交换：后量子 / 经典 / 没加密（http） */
function kexText(kex: string | null | undefined): string {
  if (!kex) return label('unmeasured')
  if (kex === PLAINTEXT_KEX) return label('kexNone')
  return t(`remote.diagnostics.media.${isPostQuantumKex(kex) ? 'kexPostQuantum' : 'kexClassical'}`, { name: kex })
}

function publisherMetrics(a: PublisherAttemptTelemetry): Metric[] {
  return [
    ['iceConfig', elapsed(a.iceConfigMs)], ['gather', elapsed(a.gatherMs)],
    ['publish', elapsed(a.publishMs)], ['handshake', elapsed(a.handshakeMs)],
  ]
}

function viewerMetrics(a: ViewerFastAttemptTelemetry): Metric[] {
  const metrics: Metric[] = [['publisherWait', elapsed(a.publisherWaitMs)], ['pullToFirstFrame', elapsed(a.pullToFirstFrameMs)]]
  if (a.gatherMs != null) metrics.push(['gather', elapsed(a.gatherMs)])
  if (a.localCandidateType || a.remoteCandidateType) metrics.push(['selectedPath', selectedPath(a)])
  // 0.8.22 起：拉流之后每一步到了没有、第一帧之前收了多少包（老网页报的没有这些，不显示）
  const steps = [['answer', a.answerMs], ['iceConnected', a.iceMs], ['dtlsConnected', a.connectedMs], ['firstPacket', a.firstPacketMs]] as const
  for (const [key, ms] of steps) if (ms != null) metrics.push([key, elapsed(ms)])
  if (a.packets != null) {
    const lost = a.packetsLost ?? 0
    metrics.push(['videoPackets', t('remote.diagnostics.media.packetsValue', {
      received: value(a.packets), lost: value(lost), share: a.packets + lost > 0 ? value((100 * lost) / (a.packets + lost)) : '0' })])
  }
  if (a.bytes != null) metrics.push(['videoBytes', `${value(a.bytes / 1000)} KB`])
  if (a.nacks != null) metrics.push(['nackRequests', value(a.nacks)])
  if (a.plis != null) metrics.push(['keyRequests', value(a.plis)])
  if (a.framesDecoded != null) metrics.push(['decodedFrames', value(a.framesDecoded)])
  if (a.rttMs != null) metrics.push(['sfuRtt', elapsed(a.rttMs)])
  return metrics
}

/** 页面重新加载的原因："更新 1，登录过期 1"；没上报、全是 0 时不显示 */
const reloadReasonsText = computed(() => {
  const r = props.session.viewer?.reloadReasons
  if (!r) return ''
  const parts = ([['reloadUpdate', r.update], ['reloadStaleChunk', r.staleChunk], ['reloadReauth', r.reauth], ['reloadOther', r.other]] as const)
    .filter(([, n]) => typeof n === 'number' && n > 0)
    .map(([key, n]) => t(`remote.diagnostics.media.${key}`, { n }))
  return parts.join(t('remote.diagnostics.media.reloadSeparator'))
})
const agentDesktop = computed(() => props.session.agent?.desktop)
const viewerDesktop = computed(() => props.session.viewer?.desktop)
const connection = computed(() => props.session.agent?.connection)
const seconds = (n: number | null | undefined) => n == null ? label('unmeasured') : `${value(n)} s`
const agentDesktopMetrics = computed<Metric[]>(() => {
  const d = agentDesktop.value
  return [
    ['normal', seconds(d?.normalSeconds)], ['lockScreen', seconds(d?.lockScreenSeconds)],
    ['securePrompt', seconds(d?.securePromptSeconds)], ['signIn', seconds(d?.signInSeconds)],
    ['unknownDesktop', seconds(d?.unknownSeconds)], ['transitions', value(d?.transitions)],
    ['captureDenied', value(d?.captureDeniedCount)], ['wakeAttempts', value(d?.displayWakeAttempts)],
    ['inputDropped', value(d?.inputDroppedCount)],
  ]
})
const viewerDesktopMetrics = computed<Metric[]>(() => {
  const d = viewerDesktop.value
  return [['pauseCount', value(d?.pauseCount)], ['pausedTime', elapsed(d?.pausedMs)],
    ['lockScreen', seconds(d?.lockScreenSeconds)], ['securePrompt', seconds(d?.securePromptSeconds)]]
})

const quality = computed<Metric[]>(() => {
  const { agent, viewer } = props.session
  const metrics: Metric[] = [
    ['sentFps', percentiles(agent?.sentFps, 'p10')],
    ['decodedFps', percentiles(viewer?.decodedFps, 'p10')],
    ['freezeCount', value(viewer?.freezes)], ['longestFreeze', elapsed(viewer?.longestFreezeMs)],
    ['loss', percentiles(viewer?.lossPermille ?? agent?.lossPermille)],
  ]
  // 2026-12-12 起的网页才报：帧率、卡住只在前台看，和总时长摆在一起才知道样本有多少代表性
  if (viewer?.visibleSeconds != null) metrics.push(['visibleTime', `${seconds(viewer.visibleSeconds)} / ${seconds(viewer.seconds)}`])
  if (viewer?.quiet != null) {
    metrics.push(['peerQuiet', t('remote.diagnostics.media.peerQuietValue', { n: value(viewer.quiet.count ?? 0), longest: elapsed(viewer.quiet.longestMs ?? 0) })])
  }
  return metrics
})

const fastPlayback = computed<Metric[]>(() => [
  ['decodedFrames', value(playback.value?.fastFramesDecoded)], ['droppedFrames', value(playback.value?.fastFramesDropped)],
  ['nackRequests', value(playback.value?.fastNackRequests)], ['retransmitted', value(playback.value?.fastRetransmittedPackets)],
  ['decodeTime', percentiles(playback.value?.fastDecodeMs)],
])

const relayPlayback = computed<Metric[]>(() => [
  ['decodeQueue', percentiles(playback.value?.relayDecodeQueue)],
  ['skippedUntilKey', value(playback.value?.relaySkippedUntilKey)],
])
</script>

<template>
  <div class="media-diagnostics">
    <section v-if="agentDesktop || viewerDesktop" data-testid="diagnostics-desktop">
      <h4>{{ label('desktop') }}</h4>
      <template v-if="agentDesktop">
        <h5>{{ label('agentSide') }}</h5>
        <dl class="metrics"><div v-for="[key, reading] in agentDesktopMetrics" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
        <dl class="details">
          <div v-if="agentDesktop.pauseReasons?.length"><dt>{{ label('pauseReasons') }}</dt><dd v-for="note in agentDesktop.pauseReasons" :key="note">{{ note }}</dd></div>
          <div v-if="agentDesktop.unknownCauses?.length"><dt>{{ label('unknownCauses') }}</dt><dd v-for="note in agentDesktop.unknownCauses" :key="note">{{ note }}</dd></div>
          <div v-if="agentDesktop.lastCaptureProblem"><dt>{{ label('lastCaptureProblem') }}</dt><dd>{{ agentDesktop.lastCaptureProblem }}</dd></div>
        </dl>
      </template>
      <template v-if="viewerDesktop">
        <h5>{{ label('viewerSide') }}</h5>
        <dl class="metrics"><div v-for="[key, reading] in viewerDesktopMetrics" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
        <dl v-if="viewerDesktop.pauseReasons?.length" class="details">
          <div><dt>{{ label('pauseReasons') }}</dt><dd v-for="note in viewerDesktop.pauseReasons" :key="note">{{ note }}</dd></div>
        </dl>
      </template>
      <p class="muted metric-note">{{ label('desktopMetricNote') }}</p>
    </section>
    <section
      v-if="connection || session.viewer?.relayReconnects != null || session.viewer?.audioSeconds != null || session.viewer?.kex != null || session.viewer?.pageLoads != null"
      data-testid="diagnostics-connection"
    >
      <h4>{{ label('connection') }}</h4>
      <dl class="metrics">
        <template v-if="connection">
          <div><dt>{{ label('agentMode') }}</dt><dd>{{ agentModeText(connection.agentMode) }}</dd></div>
          <div><dt>{{ label('tlsMode') }}</dt><dd>{{ tlsModeText(connection.tlsMode) }}</dd></div>
          <div data-testid="diagnostics-agent-kex"><dt>{{ label('agentKex') }}</dt><dd>{{ kexText(connection.kex) }}</dd></div>
          <div><dt>{{ label('wsReconnects') }}</dt><dd>{{ value(connection.wsReconnects) }}</dd></div>
          <div><dt>{{ label('sentAudio') }}</dt><dd>{{ seconds(connection.audioSeconds) }}</dd></div>
          <div><dt>{{ label('firstSentFrame') }}</dt><dd>{{ elapsed(connection.firstFrameMs) }}</dd></div>
          <div v-if="connection.wsCloses?.length" data-testid="diagnostics-ws-closes"><dt>{{ label('wsCloses') }}</dt><dd>{{ connection.wsCloses.join('、') }}</dd></div>
        </template>
        <template v-if="relayRate">
          <div data-testid="diagnostics-relay-decreases"><dt>{{ label('relayDecreases') }}</dt><dd>{{ value(relayRate.decreases) }}</dd></div>
          <div data-testid="diagnostics-relay-idle-holds"><dt>{{ label('relayIdleHolds') }}</dt><dd>{{ value(relayRate.idleHolds) }}</dd></div>
        </template>
        <div v-if="session.viewer?.kex != null" data-testid="diagnostics-viewer-kex"><dt>{{ label('viewerKex') }}</dt><dd>{{ kexText(session.viewer.kex) }}</dd></div>
        <div v-if="session.viewer?.relayReconnects != null"><dt>{{ label('relayReconnects') }}</dt><dd>{{ value(session.viewer.relayReconnects) }}</dd></div>
        <div v-if="session.viewer?.audioSeconds != null"><dt>{{ label('playedAudio') }}</dt><dd>{{ seconds(session.viewer.audioSeconds) }}</dd></div>
        <div v-if="session.viewer?.pageLoads != null" data-testid="diagnostics-page-loads"><dt>{{ label('pageLoads') }}</dt><dd>{{ value(session.viewer.pageLoads) }}</dd></div>
        <div v-if="reloadReasonsText" data-testid="diagnostics-reload-reasons"><dt>{{ label('reloadReasons') }}</dt><dd>{{ reloadReasonsText }}</dd></div>
      </dl>
      <p v-if="connection?.audioSeconds != null || session.viewer?.audioSeconds != null" class="muted metric-note">{{ label('audioMetricNote') }}</p>
    </section>

    <section v-if="lines || network" data-testid="diagnostics-lines">
      <h4>{{ label('linesAndNetwork') }}</h4>
      <dl class="metrics">
        <template v-if="lines">
          <div><dt>{{ label('lineInitial') }}</dt><dd>{{ lines.initial ? label(lines.initial === 'realtime' ? 'lineFast' : 'lineStandard') : label('unmeasured') }}</dd></div>
          <div><dt>{{ label('lineSwitches') }}</dt><dd>{{ value(lines.toRealtime) }} / {{ value(lines.toRelay) }}</dd></div>
          <div><dt>{{ label('lineOverlayStandard') }}</dt><dd>{{ value(lines.overlayToRelay) }}</dd></div>
          <div data-testid="diagnostics-fast-segments"><dt>{{ label('fastSegments') }}</dt><dd>{{ fastSegmentsText(lines.fastSegmentMs) }}</dd></div>
          <div v-if="lines.relayCloses?.length" data-testid="diagnostics-relay-closes"><dt>{{ label('relayCloses') }}</dt><dd>{{ lines.relayCloses.join('、') }}</dd></div>
        </template>
        <template v-if="network">
          <div data-testid="diagnostics-network"><dt>{{ label('viewerNetwork') }}</dt><dd>{{ networkText(network) }}</dd></div>
          <div><dt>{{ label('networkEvents') }}</dt><dd>{{ value(network.changes) }} / {{ value(network.offline) }}</dd></div>
        </template>
      </dl>
    </section>

    <section data-testid="diagnostics-startup">
      <h4>{{ label('firstFrame') }}</h4>
      <dl v-if="startup" class="metrics first-frame">
        <div><dt>{{ label('requestToFrame') }}</dt><dd>{{ elapsed(startup.requestToFirstFrameMs) }}</dd></div>
        <div><dt>{{ label('connectToFrame') }}</dt><dd>{{ elapsed(startup.connectToFirstFrameMs) }}</dd></div>
        <div><dt>{{ label('firstLine') }}</dt><dd>{{ startup.firstFrameLine === 'realtime' ? label('fastLine') : startup.firstFrameLine === 'relay' ? label('relayLine') : label('unmeasured') }}</dd></div>
      </dl>
      <p v-else class="muted">{{ label('noStartup') }}</p>
    </section>

    <section v-if="publisherAttempts != null || startup != null" data-testid="diagnostics-attempts">
      <h4>{{ label('attempts') }}</h4>
      <h5>{{ label('publisher') }}</h5>
      <p v-if="!publisherAttempts?.length" class="muted">{{ label(publisherAttempts == null ? 'unreported' : 'noAttempts') }}</p>
      <ol v-else>
        <li v-for="a in publisherAttempts" :key="a.attempt">
          <div class="attempt-heading"><strong>{{ t('remote.diagnostics.media.attempt', { n: value(a.attempt) }) }}</strong><span>{{ outcomeText(a.outcome) }} · {{ elapsed(a.totalMs) }}</span></div>
          <div class="route"><span>{{ label('strategy') }} · {{ label(a.strategy === 'all' || a.strategy === 'relay' ? a.strategy : 'unknown') }}</span><span>{{ label('selectedPath') }} · {{ selectedPath(a) }}</span></div>
          <dl class="metrics"><div v-for="[key, reading] in publisherMetrics(a)" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
          <p v-if="a.failureStage || a.error" class="problem">{{ label('failure') }} · {{ [a.failureStage && label(a.failureStage), a.error].filter(Boolean).join(' · ') }}</p>
        </li>
      </ol>
      <h5>{{ label('viewer') }}</h5>
      <p v-if="!startup?.attempts.length" class="muted">{{ label(startup == null ? 'unreported' : 'noAttempts') }}</p>
      <ol v-else>
        <li v-for="a in startup.attempts" :key="a.attempt">
          <div class="attempt-heading"><strong>{{ t('remote.diagnostics.media.attempt', { n: value(a.attempt) }) }}</strong><span>{{ outcomeText(a.outcome) }} · {{ elapsed(a.totalMs) }}</span></div>
          <dl class="metrics"><div v-for="[key, reading] in viewerMetrics(a)" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
          <p v-if="a.failureReason" class="problem">{{ label('failure') }} · {{ a.failureReason }}</p>
        </li>
      </ol>
    </section>

    <section data-testid="diagnostics-playback">
      <h4>{{ label('playback') }}</h4>
      <dl class="metrics"><div v-for="[key, reading] in quality" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
      <template v-if="playback">
        <h5>{{ label('fastLine') }}</h5>
        <dl class="metrics"><div v-for="[key, reading] in fastPlayback" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
        <h5>{{ label('relayLine') }}</h5>
        <dl class="metrics"><div v-for="[key, reading] in relayPlayback" :key="key"><dt>{{ label(key) }}</dt><dd>{{ reading }}</dd></div></dl>
      </template>
      <p v-else class="muted">{{ label('noPlayback') }}</p>
    </section>
  </div>
</template>

<style scoped>
.media-diagnostics { display: grid; gap: 1rem; font-size: 0.8125rem; line-height: 1.5; }
h4, h5, strong { font-weight: 600; }
h4 { margin: 0 0 0.4rem; font-size: 0.9375rem; }
h5 { margin: 0.65rem 0 0.25rem; font-size: inherit; }
.metrics { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 9rem), 1fr)); gap: 0.35rem 1rem; margin: 0; }
.metrics dt, .details dt, .muted { color: var(--pc-text-muted); }
.details { margin: 0; }
.details > div, .problem { margin: 0.4rem 0 0; }
.details dd { margin: 0; }
.details dd, .problem { overflow-wrap: anywhere; }
.metrics dd { margin: 0; font-variant-numeric: tabular-nums; }
.first-frame dd { font-size: 0.9375rem; font-weight: 600; }
.muted { margin: 0.25rem 0; }
ol { list-style: none; margin: 0; padding: 0; }
li { border-top: 1px solid var(--el-border-color-lighter); padding: 0.4rem 0; }
.attempt-heading, .route { display: flex; flex-wrap: wrap; gap: 0.15rem 0.8rem; }
.attempt-heading { margin-bottom: 0.25rem; }
.route { margin-bottom: 0.25rem; }
</style>
