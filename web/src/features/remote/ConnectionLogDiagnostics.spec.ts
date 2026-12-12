import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import { RemoteApiError } from './api'
import ConnectionLogDiagnostics from './ConnectionLogDiagnostics.vue'
import { eventSentence, eventTime, fetchConnectionLog, summarizeConnections, type ConnectionLogState } from './connectionLog'
import type { ConnectionEventDto } from './telemetry'
import { telemetryApi } from './telemetryApi'

const NOW = Date.parse('2026-12-05T12:00:00Z')

function event(kind: string, outcome: string, more: Partial<ConnectionEventDto> = {}, ago = 60_000, now = NOW): ConnectionEventDto {
  const at = new Date(now - ago).toISOString()
  return {
    source: kind === 'online' || kind === 'offline' ? 'server' : 'agent', kind, outcome, at, receivedAt: at,
    stage: null, error: null, code: null, durationMs: null, bytes: null, totalBytes: null, transport: null, attempt: null, agentVersion: '0.8.19', ...more,
  }
}

const t = (key: string, named?: Record<string, unknown>) => i18n.global.t(key, named ?? {})
const say = (e: ConnectionEventDto) => eventSentence(e, t)
const MB = 1024 ** 2

async function display(state: ConnectionLogState) {
  const app = createSSRApp({ render: () => h(ConnectionLogDiagnostics, { state }) })
  app.use(i18n)
  const container = document.createElement('div')
  container.innerHTML = await renderToString(app)
  return container
}

afterEach(() => {
  vi.restoreAllMocks()
  i18n.global.locale.value = 'zh-CN'
})

describe('连接记录的汇总', () => {
  it('只算最近 24 小时：上线、掉线、超时、在线时长的中位数和最长', () => {
    const s = summarizeConnections([
      event('online', 'ok'),
      event('online', 'ok'),
      event('offline', 'timeout', { durationMs: 32_000 }),
      event('offline', 'closed', { durationMs: 600_000 }),
      event('offline', 'error', { durationMs: 10_000 }),
      event('offline', 'timeout', { durationMs: 100_000 }),
      event('offline', 'timeout', { durationMs: 9_000_000 }, 25 * 3600_000),
    ], NOW)
    expect(s).toMatchObject({ count: 6, online: 2, drops: 4, timeouts: 2, medianOnlineMs: 66_000, longestOnlineMs: 600_000, truncated: false })
    const odd = [5, 1, 3].map((durationMs) => event('offline', 'closed', { durationMs }))
    expect(summarizeConnections(odd, NOW).medianOnlineMs).toBe(3)
    expect(summarizeConnections([], NOW)).toMatchObject({ medianOnlineMs: null, longestOnlineMs: null, furthestPercent: null })
  })

  it('连接失败按原因分组，更新下载算没下完的里面最远的百分比', () => {
    const s = summarizeConnections([
      event('connect', 'failed', { error: 'dns' }),
      event('connect', 'failed', { error: 'timeout' }),
      event('connect', 'failed', { error: 'timeout' }),
      event('connect', 'failed'),
      event('connect', 'ok'),
      event('update', 'ok', { bytes: 100, totalBytes: 100 }),
      event('update', 'failed', { bytes: 25, totalBytes: 100 }),
      event('update', 'failed', { bytes: 999, totalBytes: 1000 }),
      event('update', 'cancelled', { bytes: 10, totalBytes: 100 }),
      event('update', 'failed'),
    ], NOW)
    expect(s.connectFailed).toBe(4)
    expect(s.failures).toEqual([{ error: 'timeout', count: 2 }, { error: 'dns', count: 1 }, { error: 'other', count: 1 }])
    expect(s).toMatchObject({ updateOk: 1, updateFailed: 3, updateCancelled: 1, furthestPercent: 99 })
  })

  it('合并的连接失败按次数算', () => {
    const s = summarizeConnections([
      event('connect', 'failed', { error: 'dns' }),
      event('connect', 'failed', { error: 'dns', count: null }),
      event('connect', 'failed', { error: 'dns', count: 1 }),
      event('connect', 'failed', { error: 'timeout', count: 37, lastAt: new Date(NOW - 1000).toISOString() }),
      event('connect', 'failed', { error: 'timeout' }),
    ], NOW)
    expect(s.count).toBe(5)
    expect(s.connectFailed).toBe(41)
    expect(s.failures).toEqual([{ error: 'timeout', count: 38 }, { error: 'dns', count: 3 }])
  })

  it('合并的条目按最后一次算在不在 24 小时里，在里面就整条都算', () => {
    const ago = (hours: number) => new Date(NOW - hours * 3600_000).toISOString()
    const inside = event('connect', 'failed', { error: 'timeout', count: 37, lastAt: ago(23) }, 30 * 3600_000)
    const outside = event('connect', 'failed', { error: 'dns', count: 5, lastAt: ago(25) }, 30 * 3600_000)
    const s = summarizeConnections([inside, outside], NOW)
    expect(s).toMatchObject({ count: 1, connectFailed: 37 })
    expect(s.failures).toEqual([{ error: 'timeout', count: 37 }])
  })

  it('拉满上限还不到 24 小时要说明次数偏少', () => {
    const events = [event('online', 'ok'), event('online', 'ok')]
    expect(summarizeConnections(events, NOW, 2).truncated).toBe(true)
    expect(summarizeConnections([events[0]!, event('online', 'ok', {}, 25 * 3600_000)], NOW, 2).truncated).toBe(false)
  })
})

describe('连接记录的一句话', () => {
  it('服务器记的上线、下线', () => {
    expect(say(event('online', 'ok'))).toBe('上线')
    expect(say(event('offline', 'timeout', { durationMs: 32_000 }))).toBe('下线：90 秒没收到心跳（连了 32 秒）')
    expect(say(event('offline', 'closed', { durationMs: 3_720_000 }))).toBe('下线：连接关闭（连了 1 小时 2 分）')
    expect(say(event('offline', 'error'))).toBe('下线：连接出错')
  })

  it('被控端的连接和断开', () => {
    expect(say(event('connect', 'failed', { stage: 'tcp', error: 'timeout', attempt: 3, durationMs: 21_000 }))).toBe('连接失败：TCP 超时（第 3 次重连，21 秒）')
    expect(say(event('connect', 'ok', { attempt: 0, durationMs: 1000 }))).toBe('连上服务器（1 秒）')
    expect(say(event('connect', 'failed', { stage: 'newStage', error: 'newError' }))).toBe('连接失败：newStage newError')
    expect(say(event('disconnect', 'serverClosed', { durationMs: 65_000 }))).toBe('断开：服务器关闭了连接（连了 1 分 5 秒）')
    expect(say(event('disconnect', 'error', { error: 'reset' }))).toBe('断开：连接出错，连接被重置')
    expect(say(event('disconnect', 'local'))).toBe('断开：被控端主动断开')
  })

  it('更新下载', () => {
    const half = { bytes: 24.4 * MB, totalBytes: 62.4 * MB }
    expect(say(event('update', 'failed', { ...half, stage: 'download' }))).toBe('下载更新中断：24.4 / 62.4 MB')
    expect(say(event('update', 'failed', { ...half, stage: 'download', error: 'reset' }))).toBe('下载更新中断：24.4 / 62.4 MB（连接被重置）')
    expect(say(event('update', 'cancelled', half))).toBe('下载更新取消：24.4 / 62.4 MB')
    expect(say(event('update', 'ok', { bytes: 62.4 * MB, totalBytes: 62.4 * MB, durationMs: 40_000 }))).toBe('更新下载完成：62.4 MB（用时 40 秒）')
    expect(say(event('update', 'failed', { stage: 'manifest', error: 'timeout' }))).toBe('取版本清单失败（超时）')
    expect(say(event('update', 'failed', { stage: 'verify' }))).toBe('安装包校验失败')
  })

  it('英文界面也能拼出句子', () => {
    i18n.global.locale.value = 'en'
    expect(say(event('connect', 'failed', { stage: 'tcp', error: 'timeout', attempt: 3, durationMs: 21_000 }))).toBe('Connection failed: TCP timed out (reconnect 3, 21 s)')
  })

  describe('合并的条目', () => {
    const now = new Date(2026, 11, 5, 12, 0, 0)
    const local = (day: number, h: number, m: number) => new Date(2026, 11, day, h, m, 0).toISOString()
    const merged = (at: string, lastAt: string | null, count: number | null, more: Partial<ConnectionEventDto> = {}) =>
      eventSentence(event('connect', 'failed', { stage: 'tcp', error: 'timeout', at, lastAt, count, ...more }), t, now)

    it('接上次数和起止时间，同一天的结束时间只写时间', () => {
      expect(merged(local(5, 2, 2), local(5, 3, 15), 37)).toBe('连接失败：TCP 超时 ×37（02:02:00–03:15:00）')
      expect(merged(local(4, 22, 2), local(4, 23, 15), 2)).toBe('连接失败：TCP 超时 ×2（12-04 22:02:00–23:15:00）')
    })

    it('跨天的结束时间带上日期', () => {
      expect(merged(local(4, 22, 2), local(5, 3, 15), 37)).toBe('连接失败：TCP 超时 ×37（12-04 22:02:00–12-05 03:15:00）')
      expect(merged(local(2, 22, 2), local(3, 3, 15), 37)).toBe('连接失败：TCP 超时 ×37（12-02 22:02:00–12-03 03:15:00）')
    })

    it('原来的重连次数、耗时照写；没带最后时间的只写次数', () => {
      expect(merged(local(5, 2, 2), local(5, 3, 15), 37, { attempt: 3, durationMs: 21_000 }))
        .toBe('连接失败：TCP 超时（第 3 次重连，21 秒） ×37（02:02:00–03:15:00）')
      expect(merged(local(5, 2, 2), null, 37)).toBe('连接失败：TCP 超时 ×37')
    })

    it('一次的和以前一样', () => {
      expect(merged(local(5, 2, 2), null, null)).toBe('连接失败：TCP 超时')
      expect(merged(local(5, 2, 2), local(5, 2, 2), 1)).toBe('连接失败：TCP 超时')
    })

    it('英文', () => {
      i18n.global.locale.value = 'en'
      expect(merged(local(5, 2, 2), local(5, 3, 15), 37)).toBe('Connection failed: TCP timed out ×37 (02:02:00–03:15:00)')
    })
  })

  it('今天只写时间，别的日子带日期', () => {
    const now = new Date(2026, 11, 5, 12, 0, 0)
    expect(eventTime(new Date(2026, 11, 5, 9, 8, 7).toISOString(), now)).toBe('09:08:07')
    expect(eventTime(new Date(2026, 11, 4, 9, 8, 7).toISOString(), now)).toBe('12-04 09:08:07')
    expect(eventTime(new Date(2025, 11, 4, 9, 8, 7).toISOString(), now)).toBe('2025-12-04 09:08:07')
  })
})

describe('连接记录的拉取和显示', () => {
  it('老版本服务器的 404 只提示还不支持，别的错误带说明，都不抛出', async () => {
    const connections = vi.spyOn(telemetryApi, 'connections')
    connections.mockRejectedValueOnce(new RemoteApiError(404, 'HTTP 404'))
    expect(await fetchConnectionLog('d1')).toEqual({ status: 'unsupported' })
    connections.mockRejectedValueOnce(new RemoteApiError(500, '服务器出错'))
    expect(await fetchConnectionLog('d1')).toEqual({ status: 'failed', message: '服务器出错' })
    connections.mockResolvedValueOnce({ deviceId: 'd1', events: [] })
    expect(await fetchConnectionLog('d1')).toEqual({ status: 'ready', log: { deviceId: 'd1', events: [] } })
    expect(connections).toHaveBeenLastCalledWith('d1', 200)

    const text = (await display({ status: 'unsupported' })).textContent
    expect(text).toContain('服务器还不支持连接记录')
    expect(text).not.toContain('掉线次数')
  })

  it('显示汇总和最新 50 条事件，原始代码跟在后面', async () => {
    const now = Date.now()
    const events = [
      ...Array.from({ length: 60 }, (_, i) => event('online', 'ok', {}, (i + 2) * 1000, now)),
      event('connect', 'failed', { stage: 'tcp', error: 'timeout', code: 'TimedOut', transport: 'bundled' }, 500, now),
    ]
    const root = await display({ status: 'ready', log: { deviceId: 'd1', events } })
    const items = root.querySelectorAll('[data-testid="diagnostics-connection-event"]')
    expect(items).toHaveLength(50)
    // 按事发时间排：给进来排在最后的那条最新
    expect(items[0]!.textContent).toContain('连接失败：TCP 超时')
    expect(items[0]!.textContent).toContain('TimedOut · 内置 TLS')
    expect(items[0]!.textContent).toContain('被控端')
    expect(items[1]!.textContent).toContain('服务器')
    expect(root.textContent).toContain('超时 1 次')
    expect(root.textContent).toContain('最新 50 条事件')
  })

  it('加载中和没有记录', async () => {
    expect((await display({ status: 'loading' })).textContent).toContain('正在读连接记录')
    expect((await display({ status: 'ready', log: { deviceId: 'd1', events: [] } })).textContent).toContain('还没有连接记录')
  })
})
