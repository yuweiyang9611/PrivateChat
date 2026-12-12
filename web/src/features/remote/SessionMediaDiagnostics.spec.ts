import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import { i18n } from '@/i18n'
import SessionMediaDiagnostics from './SessionMediaDiagnostics.vue'
import type { AgentSessionTelemetry, PublisherAttemptTelemetry, SessionTelemetryDto, TelemetryStat, ViewerSessionTelemetry } from './telemetry'

const zeroStat: TelemetryStat = { samples: 1, mean: 0, min: 0, p10: 0, p50: 0, p90: 0, max: 0 }
const publisher: PublisherAttemptTelemetry = {
  attempt: 3, outcome: 'failed', strategy: 'relay', totalMs: 8500,
  iceConfigMs: 0, gatherMs: 500, publishMs: null, handshakeMs: 8000,
  localCandidateType: null, remoteCandidateType: null,
}

async function display(agent: Partial<AgentSessionTelemetry> | null, viewer: Partial<ViewerSessionTelemetry> | null) {
  const session = { agent, viewer } as SessionTelemetryDto
  const app = createSSRApp({ render: () => h(SessionMediaDiagnostics, { session }) })
  app.use(i18n)
  const container = document.createElement('div')
  container.innerHTML = await renderToString(app)
  return container
}

function reading(root: Element, label: string): string | null {
  return [...root.querySelectorAll('dt')].find(dt => dt.textContent === label)?.nextElementSibling?.textContent ?? null
}

describe('会话诊断详情', () => {
  it('老版本未上报启动和播放指标，已有帧率和明确的零次卡顿仍可见', async () => {
    const root = await display({ sentFps: { ...zeroStat, p50: 24, p10: 12 } }, { freezes: 0 })
    expect(root.textContent).toContain('控制端未上报首帧计时')
    expect(root.textContent).toContain('控制端未上报分线路播放指标')
    expect(reading(root, '发送帧率 P50 / P10')).toBe('24 / 12')
    expect(reading(root, '卡顿次数')).toBe('0')
    expect(reading(root, '丢弃帧数')).toBeNull()
  })

  it('按两端自己的尝试编号和时钟展示，区分尝试 TURN 与实际选中 TURN', async () => {
    const root = await display({ publisherAttempts: [publisher, {
      ...publisher, attempt: 4, outcome: 'connected', strategy: 'all', localCandidateType: 'relay', remoteCandidateType: 'host',
    }] }, {
      startup: {
        requestToFirstFrameMs: null, connectToFirstFrameMs: 0, firstFrameLine: 'relay',
        attempts: [{ attempt: 1, outcome: 'failed', totalMs: 3500, publisherWaitMs: 1200, pullToFirstFrameMs: 2300 }],
      },
    })
    expect(reading(root, '发起请求到首帧')).toBe('未记录')
    expect(reading(root, '开始连接到首帧')).toBe('0 ms')
    expect(reading(root, '首帧线路')).toBe('标准线路')
    const [first, second, viewer] = root.querySelectorAll('li')
    expect(first?.textContent).toContain('第 3 次')
    expect(first?.textContent).toContain('仅尝试 TURN')
    expect(first?.textContent).toContain('实际选中路径 · 未记录')
    expect(second?.textContent).toContain('经过 TURN（本地 relay → 对端 host）')
    expect(viewer?.textContent).toContain('第 1 次')
    expect(reading(viewer!, '拉流后等待首帧')).toBe('2.3 s')
    expect(viewer?.textContent).not.toContain('已收到首帧')
  })

  it('显示两端桌面、抓屏错误、连接模式和单次尝试详情', async () => {
    const root = await display({
      desktop: { unknownCauses: ['打不开输入桌面'], pauseReasons: ['Unknown（3 次）'], transitions: 6,
        captureDeniedCount: 4, lastCaptureProblem: 'DuplicateOutput1：E_ACCESSDENIED (0x80070005)' },
      connection: { agentMode: 'service', tlsMode: 'managed', wsReconnects: 0 },
      publisherAttempts: [{ ...publisher, failureStage: 'handshake', error: '超时' }],
    }, {
      desktop: { pauseCount: 3, pausedMs: 2500 }, relayReconnects: 2, audioSeconds: 22,
      startup: { requestToFirstFrameMs: null, connectToFirstFrameMs: null, firstFrameLine: null,
        attempts: [{ attempt: 1, outcome: 'failed', totalMs: 300, publisherWaitMs: 0, pullToFirstFrameMs: 300,
          gatherMs: 140, localCandidateType: 'host', remoteCandidateType: 'relay', failureReason: 'HTTP 503' }] },
    })
    expect(reading(root, '桌面切段次数')).toBe('6')
    expect(reading(root, '抓屏被拒次数')).toBe('4')
    expect(root.textContent).toContain('打不开输入桌面')
    expect(root.textContent).toContain('DuplicateOutput1：E_ACCESSDENIED (0x80070005)')
    expect(reading(root, '累计暂停时长')).toBe('2.5 s')
    expect(reading(root, '程序运行模式')).toBe('系统服务')
    expect(reading(root, 'TLS 模式')).toBe('内置 TLS')
    expect(reading(root, '被控端 WS 重连')).toBe('0')
    const media = i18n.global.getLocaleMessage('zh-CN').remote.diagnostics.media
    expect(root.querySelector('[data-testid="diagnostics-desktop"] .metric-note')?.textContent).toBe(media.desktopMetricNote)
    expect(root.querySelector('[data-testid="diagnostics-connection"] .metric-note')?.textContent).toBe(media.audioMetricNote)
    expect(root.textContent).toContain('连接握手 · 超时')
    expect(root.textContent).toContain('140 ms')
    expect(root.textContent).toContain('本地 host → 对端 relay')
    expect(root.textContent).toContain('HTTP 503')
  })

  it('控制端拉流的每一步和首帧前收到的包（0.8.22 起）：有就显示，老网页没报就不显示', async () => {
    const root = await display(null, {
      startup: { requestToFirstFrameMs: null, connectToFirstFrameMs: null, firstFrameLine: null,
        attempts: [{ attempt: 1, outcome: 'failed', totalMs: 26_000, publisherWaitMs: 6300, pullToFirstFrameMs: 25_100,
          answerMs: 1200, iceMs: 3100, connectedMs: 4800, firstPacketMs: 5250,
          packets: 80, packetsLost: 20, bytes: 92_500, nacks: 37, plis: 2, framesDecoded: 0, rttMs: 240 }] },
    })
    expect(reading(root, '拉流到交回 answer')).toBe('1.2 s')
    expect(reading(root, '拉流到 ICE 连上')).toBe('3.1 s')
    expect(reading(root, '拉流到 DTLS 握完')).toBe('4.8 s')
    expect(reading(root, '拉流到收到第一个画面包')).toBe('5.25 s')
    expect(reading(root, '首帧前的画面包')).toBe('收到 80 个，丢了 20 个（20%）')
    expect(reading(root, '首帧前收到的画面数据')).toBe('92.5 KB')
    expect(reading(root, 'NACK 请求数')).toBe('37')
    expect(reading(root, '要关键帧次数（PLI + FIR）')).toBe('2')
    expect(reading(root, '解码帧数')).toBe('0')
    expect(reading(root, '到 SFU 的往返')).toBe('240 ms')
    const old = await display(null, { startup: { requestToFirstFrameMs: null, connectToFirstFrameMs: null, firstFrameLine: null,
      attempts: [{ attempt: 1, outcome: 'failed', totalMs: 300, publisherWaitMs: 0, pullToFirstFrameMs: 300 }] } })
    expect(reading(old, '拉流到 ICE 连上')).toBeNull()
    expect(reading(old, '首帧前的画面包')).toBeNull()
  })

  it('托盘和系统 TLS 使用本地化名称，仅被控端上报零秒也显示声音说明', async () => {
    const root = await display({ connection: { agentMode: 'user', tlsMode: 'system', audioSeconds: 0 } }, null)
    expect(reading(root, '程序运行模式')).toBe('用户托盘')
    expect(reading(root, 'TLS 模式')).toBe('系统 TLS')
    expect(root.querySelector('[data-testid="diagnostics-connection"] .metric-note')?.textContent)
      .toBe(i18n.global.getLocaleMessage('zh-CN').remote.diagnostics.media.audioMetricNote)
    expect(root.querySelector('[data-testid="diagnostics-desktop"]')).toBeNull()
  })

  it('两端的密钥交换标出后量子、经典和未加密，没量到的控制端不显示', async () => {
    const pq = await display({ connection: { agentMode: 'service', tlsMode: 'managed', kex: 'X25519MLKEM768' } }, { kex: 'X25519' })
    expect(reading(pq, '被控端密钥交换')).toBe('X25519MLKEM768（后量子）')
    expect(reading(pq, '控制端密钥交换')).toBe('X25519（经典，非后量子）')
    const plain = await display({ connection: { agentMode: 'user', tlsMode: 'system', kex: 'none' } }, { kex: null })
    expect(reading(plain, '被控端密钥交换')).toBe('未加密（http 地址）')
    expect(reading(plain, '控制端密钥交换')).toBeNull()
    const old = await display({ connection: { agentMode: 'user', tlsMode: 'system' } }, null)
    expect(reading(old, '被控端密钥交换')).toBe('未记录')
    const viewerOnly = await display({}, { kex: 'X25519MLKEM768' })
    expect(viewerOnly.querySelector('[data-testid="diagnostics-viewer-kex"] dd')?.textContent).toBe('X25519MLKEM768（后量子）')
  })

  it('保留未知模式，标记缺测模式，两端均未上报声音时省略说明', async () => {
    const root = await display({ connection: { agentMode: 'portable' as never, tlsMode: null } }, { relayReconnects: 0 })
    expect(reading(root, '程序运行模式')).toBe('portable')
    expect(reading(root, 'TLS 模式')).toBe('未记录')
    expect(root.querySelector('[data-testid="diagnostics-connection"] .metric-note')).toBeNull()
  })

  it('英文界面使用英文模式名和计量说明', async () => {
    const previous = i18n.global.locale.value
    i18n.global.locale.value = 'en'
    try {
      const root = await display({ desktop: { normalSeconds: 5 }, connection: { agentMode: 'user', tlsMode: 'managed' } }, { audioSeconds: 0 })
      const media = i18n.global.getLocaleMessage('en').remote.diagnostics.media
      expect(reading(root, media.agentMode)).toBe('User tray')
      expect(reading(root, media.tlsMode)).toBe('Managed TLS')
      expect(root.querySelector('[data-testid="diagnostics-desktop"] .metric-note')?.textContent).toBe(media.desktopMetricNote)
      expect(root.querySelector('[data-testid="diagnostics-connection"] .metric-note')?.textContent).toBe(media.audioMetricNote)
    } finally {
      i18n.global.locale.value = previous
    }
  })

  it('只显示合法候选类型，并区分缺了一端和已确认未经过 TURN', async () => {
    const root = await display({ publisherAttempts: [
      { ...publisher, localCandidateType: 'host', remoteCandidateType: null },
      { ...publisher, localCandidateType: 'srflx', remoteCandidateType: 'prflx' },
      { ...publisher, localCandidateType: '192.0.2.1' as never, remoteCandidateType: null },
    ] }, null)
    expect(root.textContent).toContain('TURN 使用情况未知')
    expect(root.textContent).toContain('未经过 TURN（本地 srflx → 对端 prflx）')
    expect(root.textContent).not.toContain('192.0.2.1')
  })

  it('已上报零次快速线路尝试；播放统计的缺测、零值与零样本不混淆', async () => {
    const root = await display({ publisherAttempts: [] }, {
      startup: { requestToFirstFrameMs: null, connectToFirstFrameMs: null, firstFrameLine: null, attempts: [] },
      playback: { fastFramesDecoded: 42, fastFramesDropped: 0, fastNackRequests: 1, fastRetransmittedPackets: null,
        fastDecodeMs: { ...zeroStat, samples: 0 }, relayDecodeQueue: zeroStat, relaySkippedUntilKey: null },
    })
    expect(root.textContent).toContain('没有快速线路尝试')
    expect(reading(root, '解码帧数')).toBe('42')
    expect(reading(root, '丢弃帧数')).toBe('0')
    expect(reading(root, '收到的重传包')).toBe('未记录')
    expect(reading(root, '每帧解码 ms P50 / P90')).toBe('未记录')
    expect(reading(root, '解码队列深度 P50 / P90')).toBe('0 / 0')
  })

  it('显示被控端通道断开和标准线路降码率次数，零次也显示，没上报时没有这几行', async () => {
    const root = await display({
      connection: { agentMode: 'service', tlsMode: 'managed', wsCloses: ['closed:1001', 'error:ConnectionClosedPrematurely（2 次）'] },
      relayRate: { decreases: 3, idleHolds: 0 },
    }, null)
    expect(reading(root, '被控端通道断开')).toBe('closed:1001、error:ConnectionClosedPrematurely（2 次）')
    expect(reading(root, '标准线路降码率次数')).toBe('3')
    expect(reading(root, '线路空着没降次数')).toBe('0')
    expect(root.querySelector('[data-testid="diagnostics-ws-closes"]')).not.toBeNull()
    expect(root.querySelector('[data-testid="diagnostics-relay-decreases"]')).not.toBeNull()
    expect(root.querySelector('[data-testid="diagnostics-relay-idle-holds"]')).not.toBeNull()
    const old = await display({ connection: { agentMode: 'service', tlsMode: 'managed', wsCloses: [] } }, null)
    expect(old.querySelector('[data-testid="diagnostics-ws-closes"]')).toBeNull()
    expect(old.querySelector('[data-testid="diagnostics-relay-decreases"]')).toBeNull()
    expect(old.querySelector('[data-testid="diagnostics-relay-idle-holds"]')).toBeNull()
  })

  it('线路与网络：开始线路、切换次数、快速线路时长、关闭码和控制端网络', async () => {
    const root = await display(null, {
      lines: {
        initial: 'realtime', toRealtime: 2, toRelay: 1, overlayToRelay: 3,
        fastSegmentMs: { ...zeroStat, samples: 4, p50: 800, max: 65_000 }, relayCloses: ['1006 非正常（2 次）', '1001'],
      },
      network: { effectiveType: '4g', downlinkKbps: 8500, rttMs: 50, changes: 2, offline: 1 },
    })
    expect(root.querySelector('[data-testid="diagnostics-lines"] h4')?.textContent).toBe('线路与网络')
    expect(reading(root, '开始时的线路')).toBe('快速线路')
    expect(reading(root, '菜单里切换（到快速 / 到标准）')).toBe('2 / 1')
    expect(reading(root, '提示上点“用标准线路”')).toBe('3')
    expect(reading(root, '快速线路每段时长')).toBe('4 段，中位 800 ms，最长 65 s')
    expect(reading(root, '中继断开（关闭码）')).toBe('1006 非正常（2 次）、1001')
    expect(reading(root, '控制端网络（浏览器估计）')).toBe('4g · 8.5 Mbps · 50 ms')
    expect(reading(root, '网络变化 / 断网次数')).toBe('2 / 1')
  })

  it('快速线路没出过画面、没有关闭码、浏览器不报的网络项分别处理', async () => {
    const root = await display(null, {
      lines: { initial: 'relay', toRealtime: 0, toRelay: 0, overlayToRelay: 0, fastSegmentMs: null, relayCloses: [] },
      network: { effectiveType: null, downlinkKbps: null, rttMs: null, changes: 0, offline: 0 },
    })
    expect(reading(root, '开始时的线路')).toBe('标准线路')
    expect(reading(root, '快速线路每段时长')).toBe('没有出过画面')
    expect(root.querySelector('[data-testid="diagnostics-relay-closes"]')).toBeNull()
    expect(reading(root, '控制端网络（浏览器估计）')).toBe('未记录')
    expect(reading(root, '网络变化 / 断网次数')).toBe('0 / 0')

    const slow = await display(null, {
      lines: { initial: null, fastSegmentMs: { ...zeroStat, samples: 0 } },
      network: { effectiveType: '2g', downlinkKbps: 750, rttMs: 0 },
    })
    expect(reading(slow, '开始时的线路')).toBe('未记录')
    expect(reading(slow, '快速线路每段时长')).toBe('没有出过画面')
    expect(reading(slow, '控制端网络（浏览器估计）')).toBe('2g · 750 kbps · 0 ms')
  })

  it('线路和网络只报了一样时只显示那一样，两样都没报时整节不显示', async () => {
    const onlyLines = await display(null, { lines: { initial: 'relay' } })
    expect(reading(onlyLines, '开始时的线路')).toBe('标准线路')
    expect(onlyLines.querySelector('[data-testid="diagnostics-network"]')).toBeNull()
    const onlyNetwork = await display(null, { network: { effectiveType: '3g' } })
    expect(reading(onlyNetwork, '控制端网络（浏览器估计）')).toBe('3g')
    expect(reading(onlyNetwork, '开始时的线路')).toBeNull()
    for (const viewer of [null, {}, { lines: null, network: null }]) {
      const none = await display({}, viewer)
      expect(none.querySelector('[data-testid="diagnostics-lines"]')).toBeNull()
    }
  })

  it('英文界面的线路与网络一节', async () => {
    const previous = i18n.global.locale.value
    i18n.global.locale.value = 'en'
    try {
      const root = await display({ connection: { wsCloses: ['closed:1001'] }, relayRate: { decreases: 1, idleHolds: 2 } }, {
        lines: { initial: 'realtime', toRealtime: 1, toRelay: 0, overlayToRelay: 0, fastSegmentMs: { ...zeroStat, samples: 2, p50: 1500, max: 3000 } },
        network: { effectiveType: '4g', downlinkKbps: 10_000, rttMs: 100, changes: 0, offline: 0 },
      })
      expect(root.querySelector('[data-testid="diagnostics-lines"] h4')?.textContent).toBe('Lines and network')
      expect(reading(root, 'Line at start')).toBe('Fast line')
      expect(reading(root, 'Fast line segments')).toBe('2 segments, median 1.5 s, longest 3 s')
      expect(reading(root, 'Viewer network (browser estimate)')).toBe('4g · 10 Mbps · 100 ms')
      expect(reading(root, 'Agent channel closes')).toBe('closed:1001')
      expect(reading(root, 'Standard line bitrate cuts')).toBe('1')
      expect(reading(root, 'Cuts skipped while idle')).toBe('2')
    } finally {
      i18n.global.locale.value = previous
    }
  })

  it('前台时长、对方没响应、页面加载次数（2026-12-12 起）：有就显示，老网页没报就不显示', async () => {
    const root = await display(null, { seconds: 1126, visibleSeconds: 200, pageLoads: 3, quiet: { count: 2, longestMs: 41_000 } })
    expect(reading(root, '页面在前台 / 总时长')).toBe('200 s / 1126 s')
    expect(reading(root, '对方没响应（5 秒以上）')).toBe('2 次，最长 41 s')
    expect(reading(root, '页面加载次数（含刷新）')).toBe('3')
    const old = await display(null, { seconds: 60, freezes: 0 })
    expect(reading(old, '页面在前台 / 总时长')).toBeNull()
    expect(reading(old, '对方没响应（5 秒以上）')).toBeNull()
    expect(reading(old, '页面加载次数（含刷新）')).toBeNull()
  })

  it('重新加载的原因：只列非 0 的；没上报、全是 0 不显示', async () => {
    const shown = await display(null, { pageLoads: 3, reloadReasons: { update: 1, staleChunk: 0, reauth: 1, other: 0 } })
    expect(reading(shown, '重新加载的原因')).toBe('更新 1，登录过期 1')
    const zero = await display(null, { pageLoads: 1, reloadReasons: { update: 0, staleChunk: 0, reauth: 0, other: 0 } })
    expect(reading(zero, '重新加载的原因')).toBeNull()
    const none = await display(null, { pageLoads: 2 })
    expect(reading(none, '重新加载的原因')).toBeNull()
  })
})
