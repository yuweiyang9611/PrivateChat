import { describe, expect, it } from 'vitest'
import { DesktopKind, DesktopReason } from './protocol'
import { markNavigation, resetNavigationForTest } from '@/pwa/navigationReason'
import { describeBrowser, MAX_KEPT_SAMPLES, MAX_NOTE_LENGTH, MAX_NOTES, Notes, Series, ViewerTelemetry, type ViewerEnvironment, type ViewerState } from './viewerTelemetry'

const RELAY: ViewerState = { visible: true, connected: true, line: 'relay' }
const HIDDEN: ViewerState = { ...RELAY, visible: false }
const FAST: ViewerState = { ...RELAY, line: 'realtime' }
const ENV: ViewerEnvironment = { browser: 'Edge 142', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1.25, hardwareConcurrency: 8 }

/** 连上了、对方说它每秒发 30 帧（已经说过两次），还没出第一帧 */
function started(now = 0, state: ViewerState = RELAY): ViewerTelemetry {
  const t = new ViewerTelemetry()
  t.agentStats(30)
  t.agentStats(30)
  t.update(now, state)
  return t
}

it('暂停遮罩按显示次数计数，切换原因、后台和刷新时正确结算', () => {
  const t = started()
  t.desktopChanged(100, true, DesktopReason.Unknown, null)
  t.desktopChanged(300, true, DesktopReason.Unknown, null)
  t.desktopChanged(400, true, DesktopReason.CannotFollow, null)
  t.update(500, HIDDEN)
  t.update(1500, RELAY)
  t.desktopChanged(2000, false, undefined, DesktopKind.LockScreen)
  t.desktopChanged(3300, true, DesktopReason.Unknown, null)
  t.desktopChanged(3400, false, undefined, DesktopKind.SecurePrompt)
  t.relayReconnected()
  t.audioPlayed(1050)
  const snapshot = t.snapshot(4600, ENV, false)
  expect(snapshot.desktop).toEqual({ pauseCount: 2, pausedMs: 1000, pauseReasons: ['Unknown（2 次）', 'CannotFollow'], lockScreenSeconds: 1, securePromptSeconds: 1 })
  expect(snapshot.audioSeconds).toBe(1)
  expect(snapshot.relayReconnects).toBe(1)
  const saved = t.save(4600)
  const restored = ViewerTelemetry.restore(saved)!
  restored.update(0, RELAY)
  expect(restored.snapshot(60_000, ENV, true).desktop).toEqual(snapshot.desktop)
  delete saved.desktop
  delete saved.audioMs
  delete saved.relayReconnects
  expect(ViewerTelemetry.restore(saved)!.snapshot(0, ENV, false)).toMatchObject({ desktop: { pauseCount: 0 }, relayReconnects: 0, audioSeconds: 0 })
})

it('报告带上这个浏览器到服务器的密钥交换，还没量到时是 null', () => {
  const t = new ViewerTelemetry()
  expect(t.snapshot(0, ENV, false).kex).toBeNull()
  expect(t.snapshot(0, { ...ENV, kex: 'X25519MLKEM768' }, false).kex).toBe('X25519MLKEM768')
})

interface Play { interval?: number; offset?: number; state?: ViewerState; sent?: number }

/**
 * 从 from 到 to（不含 to）：每 interval 毫秒画出一帧（这一帧在对方电脑上的时间 = 画出来的时刻 + offset），
 * 每到整秒对方的统计到一次（它说这一秒发了 sent 帧）、RemoteClient 的定时器 tick 一次（同一时刻先画帧再 tick）
 */
function play(t: ViewerTelemetry, from: number, to: number, o: Play = {}): void {
  const interval = o.interval ?? 1000 / 30
  let frameAt = from
  let tickAt = Math.ceil(from / 1000) * 1000
  while (frameAt < to || tickAt < to) {
    if (frameAt <= tickAt && frameAt < to) {
      t.frame(frameAt, frameAt + (o.offset ?? 0))
      frameAt += interval
    } else {
      t.agentStats(o.sent ?? 30)
      t.tick(tickAt, o.state ?? RELAY)
      tickAt += 1000
    }
  }
}

/** 从 from 到 to（不含 to）一帧也没画：只有每秒的统计和 tick */
function quiet(t: ViewerTelemetry, from: number, to: number, o: Play = {}): void {
  for (let at = Math.ceil(from / 1000) * 1000; at < to; at += 1000) {
    t.agentStats(o.sent ?? 30)
    t.tick(at, o.state ?? RELAY)
  }
}

describe('每秒的数：和被控端一样的统计', () => {
  it('百分位取排好序后的第 ceil(p×n) 个，平均、最小、最大按全部样本，保留一位小数', () => {
    const s = new Series()
    for (const v of [10, 1, 9, 2, 8, 3, 7, 4, 6, 5]) s.add(v)
    s.add(Number.NaN)
    expect(s.stat()).toEqual({ samples: 10, mean: 5.5, min: 1, p10: 1, p50: 5, p90: 9, max: 10 })
    expect(new Series().stat()).toEqual({ samples: 0, mean: 0, min: 0, p10: 0, p50: 0, p90: 0, max: 0 })
    const third = new Series()
    third.add(1 / 3)
    expect(third.stat().mean).toBe(0.3)
  })

  it('满 2 小时的样本就隔一个扔一个：留下的还铺满整段，个数和平均照全部算', () => {
    const s = new Series()
    const n = MAX_KEPT_SAMPLES * 2 + 10
    for (let i = 0; i < n; i++) s.add(i < n / 2 ? 10 : 20)
    const stat = s.stat()
    expect(stat.samples).toBe(n)
    expect(stat.mean).toBe(15)
    expect(stat.p10).toBe(10)
    expect(stat.p90).toBe(20)
    const kept = (s.toJSON() as { kept: number[] }).kept.length
    expect(kept).toBeLessThan(MAX_KEPT_SAMPLES)
    expect(kept).toBeGreaterThan(MAX_KEPT_SAMPLES / 4)
  })
})

describe('出过的问题：同样的只留一条', () => {
  it('同样的说明记次数；不同的太多，后来的合成最后一条；太长的截掉', () => {
    const notes = new Notes()
    for (let i = 0; i < 3; i++) notes.add('快速线路：连接断开')
    notes.add('  解码出错：\n EncodingError ')
    expect(notes.list()).toEqual(['快速线路：连接断开（3 次）', '解码出错： EncodingError'])

    const many = new Notes()
    for (let i = 0; i < 25; i++) many.add(`问题 ${i}`)
    const list = many.list()
    expect(list).toHaveLength(MAX_NOTES)
    expect(list.at(-1)).toBe('另有 6 次别的问题')

    const long = new Notes()
    long.add('长'.repeat(500))
    expect(Array.from(long.list()[0]!)).toHaveLength(MAX_NOTE_LENGTH)
    long.add('   ')
    expect(long.list()).toHaveLength(1)
  })
})

describe('卡住：该有画面却超过 500 ms 没出新帧', () => {
  it('一直 30 帧：不算卡住；解码帧率 30', () => {
    const t = started()
    play(t, 0, 10_000)
    const s = t.snapshot(10_000, ENV, false)
    expect(s.freezes).toBe(0)
    expect(s.decodedFps.samples).toBe(9) // 0 ms 那次 tick 之前没有一整秒；最后不满一秒的不算
    expect(s.decodedFps.p50).toBeGreaterThanOrEqual(29)
    expect(s.decodedFps.p50).toBeLessThanOrEqual(31)
  })

  it('帧晚到了（网络堵、中继上一下子来一批）：算一次，按这边实际停了多久', () => {
    const t = started()
    play(t, 0, 5000)
    // 对方 5000 ms 时发的那一帧 5800 ms 才画出来，之后的帧都晚 800 ms
    play(t, 5800, 8000, { offset: -800 })
    const s = t.snapshot(8000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBeGreaterThanOrEqual(790)
    expect(s.longestFreezeMs).toBeLessThan(850)
    expect(s.freezeMsTotal).toBe(s.longestFreezeMs)
  })

  it('对方屏幕不动（中继上一帧不发）：再动起来时隔了很久也不算', () => {
    const t = started()
    play(t, 0, 3000)
    quiet(t, 3000, 8000, { sent: 0 })
    play(t, 8000, 11_000)
    const s = t.snapshot(11_000, ENV, false)
    expect(s.freezes).toBe(0)
    // 屏幕不动的那几秒、刚动起来的那一秒没有解码帧率样本（0 帧、几帧是因为对方没发）
    expect(s.decodedFps.samples).toBe(4)
    expect(s.decodedFps.min).toBeGreaterThanOrEqual(29)
  })

  it('快速线路上屏幕不动、2 秒一帧保活：不算', () => {
    const t = started(0, { ...RELAY, line: 'realtime' })
    play(t, 0, 3000, { state: { ...RELAY, line: 'realtime' } })
    play(t, 3000, 12_000, { interval: 2000, sent: 1, state: { ...RELAY, line: 'realtime' } })
    expect(t.snapshot(12_000, ENV, false).freezes).toBe(0)
  })

  it('对方电脑慢、每秒只出一两帧：帧本来就隔这么久，不算卡住（解码帧率低另有统计）', () => {
    const t = started()
    play(t, 0, 10_000, { interval: 700, sent: 2 })
    const s = t.snapshot(10_000, ENV, false)
    expect(s.freezes).toBe(0)
    expect(s.decodedFps.p50).toBeLessThan(2)
  })

  it('丢了帧、这期间要过关键帧（中间的帧画不出来）：帧没晚到也算', () => {
    const t = started()
    play(t, 0, 3000)
    t.keyFrameRequest(3200)
    // 关键帧是对方 3700 ms 时编的，按时到了：晚到的判断管不着，靠"要过关键帧"
    play(t, 3700, 6000)
    const s = t.snapshot(6000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBeGreaterThan(700)
    expect(s.keyFrameRequests).toBe(1)
  })

  it('页面在后台的时间不算；回到前台从出第一帧重新算', () => {
    const t = started()
    play(t, 0, 3000)
    t.update(3100, HIDDEN)
    t.keyFrameRequest(5000)
    quiet(t, 3100, 10_000, { state: HIDDEN })
    t.update(10_000, RELAY)
    play(t, 10_050, 12_000)
    expect(t.snapshot(12_000, ENV, false).freezes).toBe(0)
  })

  it('画面停着、要过关键帧，接着页面进了后台：算到进后台为止', () => {
    const t = started()
    play(t, 0, 3000)
    t.keyFrameRequest(3100)
    t.update(3900, HIDDEN)
    const s = t.snapshot(5000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBeGreaterThan(900)
    expect(s.longestFreezeMs).toBeLessThan(950)
  })

  it('刚连上、还没出第一帧：不算（那是在等画面，不是卡住）', () => {
    const t = started()
    t.keyFrameRequest(100)
    play(t, 2000, 4000)
    expect(t.snapshot(4000, ENV, false).freezes).toBe(0)
  })

  it('选了快速线路、它还没接上（没有画面）：不看；换线路后两条线路的帧时间对不上，从头算', () => {
    const t = started()
    play(t, 0, 3000)
    t.update(3000, { ...RELAY, line: 'connecting' })
    t.keyFrameRequest(3500)
    t.update(6000, { ...RELAY, line: 'realtime' })
    // 快速线路上的帧时间从 0 开始
    play(t, 6200, 8000, { offset: -6200, state: { ...RELAY, line: 'realtime' } })
    expect(t.snapshot(8000, ENV, false).freezes).toBe(0)
  })

  it('中继上屏幕停了一分钟，刚动起来的第一帧大、晚到一点：不算；真晚到 800 ms 也只算这 800 ms，不算上那一分钟', () => {
    const t = started()
    play(t, 0, 3000)
    quiet(t, 3000, 63_000, { sent: 0 })
    // 对方 63000 ms 时编的第一帧 63400 ms 才画出来（大帧，比上一帧多花了 400 ms），之后的帧都晚 400 ms
    play(t, 63_400, 66_000, { offset: -400 })
    expect(t.snapshot(66_000, ENV, false).freezes).toBe(0)

    const late = started()
    play(late, 0, 3000)
    quiet(late, 3000, 63_000, { sent: 0 })
    play(late, 63_800, 66_000, { offset: -800 })
    const s = late.snapshot(66_000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBeGreaterThanOrEqual(800)
    expect(s.longestFreezeMs).toBeLessThan(850)
  })

  it('快速线路上屏幕不动（2 秒一帧保活），动起来的第一帧大、晚到一点：不算', () => {
    const t = started(0, FAST)
    play(t, 0, 3000, { state: FAST })
    play(t, 4000, 7000, { interval: 2000, sent: 1, state: FAST })
    // 用户 7500 ms 时动了一下：对方这时编的那一帧 7800 ms 才画出来，之后 30 帧、都晚 300 ms
    play(t, 7800, 10_000, { offset: -300, state: FAST })
    expect(t.snapshot(10_000, ENV, false).freezes).toBe(0)
  })

  it('快速线路上屏幕不动、丢了一个保活帧，等 1 秒才去要关键帧：最多算 1 秒多，不从上一个保活帧算', () => {
    const t = started(0, FAST)
    play(t, 0, 3000, { state: FAST })
    play(t, 4000, 7000, { interval: 2000, sent: 1, state: FAST })
    // 8000 ms 的保活帧丢了一个补不回来的包：9000 ms 去要关键帧，9150 ms 画出来（对方 9050 ms 编的）
    quiet(t, 7000, 9000, { sent: 1, state: FAST })
    t.keyFrameRequest(9000)
    // 还没画出来的时候报一份：也从 8000 ms 算
    const during = t.snapshot(9100, ENV, false)
    expect(during.freezes).toBe(1)
    expect(during.longestFreezeMs).toBe(1100)
    t.frame(9150, 9050)
    quiet(t, 9150, 11_000, { sent: 1, state: FAST })
    const s = t.snapshot(11_000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBe(1150)
  })

  it('中继上屏幕停了一分钟，动起来的第一帧解码出错、300 ms 后关键帧到了：从要关键帧之前 1 秒算', () => {
    const t = started()
    play(t, 0, 3000)
    quiet(t, 3000, 63_000, { sent: 0 })
    t.keyFrameRequest(63_000)
    t.frame(63_300, 63_250)
    play(t, 63_333, 66_000, { offset: -50 })
    const s = t.snapshot(66_000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBe(1300)
  })

  it('屏幕停了很久、要了关键帧还没到，页面进了后台：从要关键帧之前 1 秒算到进后台', () => {
    const t = started()
    play(t, 0, 3000)
    quiet(t, 3000, 30_000, { sent: 0 })
    t.keyFrameRequest(30_000)
    t.update(30_700, HIDDEN)
    const s = t.snapshot(31_000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBe(1700)
  })

  it('快速线路上一直 30 帧、丢了一帧（中间的帧画不出来，要了关键帧）：照样算，从上一帧算起', () => {
    const t = started(0, FAST)
    play(t, 0, 3000, { state: FAST })
    // 最后一帧在 2966.7 ms；下一帧丢了，3450 ms 去要关键帧，3600 ms 画出来（对方 3530 ms 编的）
    t.keyFrameRequest(3450)
    t.frame(3600, 3530)
    play(t, 3633, 6000, { offset: -70, state: FAST })
    const s = t.snapshot(6000, ENV, false)
    expect(s.freezes).toBe(1)
    expect(s.longestFreezeMs).toBeGreaterThanOrEqual(630)
    expect(s.longestFreezeMs).toBeLessThan(640)
  })

  it('还停着的时候报一份：正停着的也算进去，但不重复记', () => {
    const t = started()
    play(t, 0, 3000)
    t.keyFrameRequest(3100)
    const during = t.snapshot(4000, ENV, false)
    expect(during.freezes).toBe(1)
    expect(during.longestFreezeMs).toBeGreaterThan(1000)
    play(t, 4100, 5000)
    const after = t.snapshot(5000, ENV, false)
    expect(after.freezes).toBe(1)
    expect(after.longestFreezeMs).toBeGreaterThan(1100)
  })
})

describe('时长、线路、帧率上限、快速线路的问题', () => {
  it('总时长和各线路上的时长；关掉之后不算，接手回来接着算；定时器停了很久的那段不算', () => {
    const t = started()
    play(t, 0, 10_000)
    expect(t.snapshot(10_000, ENV, false)).toMatchObject({ seconds: 10, relaySeconds: 10, realtimeSeconds: 0 })
    t.stop(10_000)
    expect(t.snapshot(60_000, ENV, false).seconds).toBe(10)
    // 在这个窗口接手回来，换到快速线路
    const fast: ViewerState = { ...RELAY, line: 'realtime' }
    t.update(60_000, fast)
    play(t, 60_000, 65_000, { state: fast })
    // 电脑睡了一会儿：定时器停了 5 分钟（64 秒那次 tick 之后的都不算）
    t.tick(365_000, fast)
    play(t, 365_000, 367_000, { state: fast })
    expect(t.snapshot(367_000, ENV, false)).toMatchObject({ seconds: 16, relaySeconds: 10, realtimeSeconds: 6 })
  })

  it('没连着对方（等对方电脑连上来）的时间算总时长，不算在哪条线路上', () => {
    const t = new ViewerTelemetry()
    t.update(0, { ...RELAY, connected: false })
    quiet(t, 0, 5000, { state: { ...RELAY, connected: false } })
    expect(t.started).toBe(true)
    expect(t.snapshot(5000, ENV, false)).toMatchObject({ seconds: 5, relaySeconds: 0, realtimeSeconds: 0 })
    expect(new ViewerTelemetry().started).toBe(false)
  })

  it('页面在前台、连着对方的时长单独记（帧率、卡住只在前台看）：后台、没连着的不算；刷新后接着记', () => {
    const t = started()
    play(t, 0, 10_000)
    t.update(10_000, HIDDEN)
    t.tick(40_000, HIDDEN)
    t.update(40_000, RELAY)
    play(t, 40_000, 45_000)
    t.update(45_000, { ...RELAY, connected: false })
    t.tick(50_000, { ...RELAY, connected: false })
    expect(t.snapshot(50_000, ENV, false)).toMatchObject({ seconds: 50, visibleSeconds: 15 })
    // 还没记下来的这一段（正在前台看着）也算进去
    t.update(50_000, RELAY)
    expect(t.snapshot(52_000, ENV, false)).toMatchObject({ seconds: 52, visibleSeconds: 17 })
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(52_000))))!
    restored.update(60_000, RELAY)
    restored.tick(63_000, RELAY)
    expect(restored.snapshot(63_000, ENV, false)).toMatchObject({ seconds: 55, visibleSeconds: 20 })
  })

  it('请对方少发：往下压的次数和压到的最低（放开、往上调不算）', () => {
    const t = started()
    for (const cap of [25, 20, 24, 0, 28, 0]) t.maxFps(cap)
    expect(t.snapshot(0, ENV, false)).toMatchObject({ maxFpsCaps: 3, minMaxFps: 20 })
  })

  it('快速线路的问题和重新接的次数；中继断线；解码出错；没走快速线路时缓冲和丢包是 null', () => {
    const t = started()
    expect(t.snapshot(0, ENV, false)).toMatchObject({ jitterBufferMs: null, lossPermille: null, lineProblems: [], errors: [] })
    t.realtimeFailed('连接断开', true)
    t.realtimeFailed('连接断开', true)
    t.realtimeFailed('10 秒没有出画面', false)
    t.realtimeRetried()
    t.relayDropped()
    t.error('解码出错：EncodingError')
    t.realtimeReport({ jitterBufferMs: 12, lossPermille: 3 })
    t.realtimeReport({ jitterBufferMs: 20, lossPermille: 0 })
    const s = t.snapshot(0, ENV, true)
    expect(s.realtimeReconnects).toBe(3)
    expect(s.lineProblems).toEqual(['快速线路：连接断开（2 次）', '快速线路：10 秒没有出画面', '标准线路：连接断开，重新连接'])
    expect(s.errors).toEqual(['解码出错：EncodingError'])
    expect(s.jitterBufferMs).toMatchObject({ samples: 2, p50: 12, max: 20 })
    expect(s.lossPermille).toMatchObject({ samples: 2, max: 3 })
    expect(s).toMatchObject({ final: true, browser: 'Edge 142', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1.25, hardwareConcurrency: 8 })
  })

  it('每记一笔 revision 加一（中途那份没变就不用报）', () => {
    const t = started()
    const r0 = t.revision
    t.update(100, RELAY)
    t.agentStats(30)
    expect(t.revision).toBe(r0)
    t.keyFrameRequest(200)
    expect(t.revision).toBe(r0 + 1)
  })
})

describe('刷新页面接着记', () => {
  it('存档和上报算到同一时刻，最后一秒和未恢复的卡顿在刷新后不丢，原页面继续采集也不重复算', () => {
    const t = started()
    t.frame(0, 0)
    t.keyFrameRequest(100)
    const before = t.snapshot(900, ENV, false)
    expect(before).toMatchObject({ seconds: 1, visibleSeconds: 1, relaySeconds: 1, freezes: 1, freezeMsTotal: 900 })
    const restored = ViewerTelemetry.restore(t.save(900))!
    expect(restored.snapshot(0, ENV, false)).toEqual({
      ...before, pageLoads: 2, reloadReasons: { update: 0, staleChunk: 0, reauth: 0, other: 1 },
    })
    restored.update(0, FAST)
    expect(restored.snapshot(800, ENV, true)).toMatchObject({ seconds: 2, visibleSeconds: 2, relaySeconds: 1, realtimeSeconds: 1 })
    t.stop(2000)
    expect(t.snapshot(2000, ENV, true)).toMatchObject({ seconds: 2, freezes: 1, freezeMsTotal: 2000 })
  })

  it('存下来再读回来：汇总一样', () => {
    const t = started()
    play(t, 0, 5000)
    play(t, 5800, 8000, { offset: -800 })
    t.realtimeFailed('连接断开', true)
    t.error('解码出错：EncodingError')
    t.maxFps(20)
    t.realtimeReport({ jitterBufferMs: 15, lossPermille: 2 })
    t.stop(8000)
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t)))
    expect(restored).not.toBeNull()
    // 只有"页面加载了几次"和它的原因不一样：读回来的是刷新后的这一次（没有记号，算别的原因）
    expect(restored!.snapshot(9000, ENV, true)).toEqual({ ...t.snapshot(9000, ENV, true), pageLoads: 2, reloadReasons: { update: 0, staleChunk: 0, reauth: 0, other: 1 } })
    // 读回来接着记
    restored!.update(9000, RELAY)
    play(restored!, 9000, 12_000)
    expect(restored!.snapshot(12_000, ENV, true).seconds).toBe(11)
  })

  it('页面加载次数：新开的是 1，每刷新回来一次加一；老版本存的没有这一项，按加载过一次算', () => {
    const t = new ViewerTelemetry()
    expect(t.snapshot(0, ENV, false).pageLoads).toBe(1)
    const once = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(0))))!
    const twice = ViewerTelemetry.restore(JSON.parse(JSON.stringify(once.save(0))))!
    expect([once.snapshot(0, ENV, false).pageLoads, twice.snapshot(0, ENV, false).pageLoads]).toEqual([2, 3])
    const legacy = { ...t.save(0) } as Record<string, unknown>
    delete legacy.pageLoads
    delete legacy.visibleMs
    delete legacy.quiet
    expect(ViewerTelemetry.restore(legacy)!.snapshot(0, ENV, false)).toMatchObject({ pageLoads: 2, visibleSeconds: 0, quiet: { count: 0, longestMs: 0 } })
  })

  it('重载原因：按上一个页面留下的记号计数，跨多次刷新累计；没有记号算别的；坏数据不读', () => {
    sessionStorage.clear()
    resetNavigationForTest()
    const t = new ViewerTelemetry()
    expect(t.snapshot(0, ENV, false).reloadReasons).toEqual({ update: 0, staleChunk: 0, reauth: 0, other: 0 })
    // 第一次刷新：点了更新
    markNavigation('update')
    resetNavigationForTest() // 模拟新页面：模块状态没了，sessionStorage 还在
    const first = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(0))))!
    expect(first.snapshot(0, ENV, false).reloadReasons).toEqual({ update: 1, staleChunk: 0, reauth: 0, other: 0 })
    // 第二次：登录过期；第三次：用户自己刷新（没有记号）
    markNavigation('reauth')
    resetNavigationForTest()
    const second = ViewerTelemetry.restore(JSON.parse(JSON.stringify(first.save(0))))!
    resetNavigationForTest()
    const third = ViewerTelemetry.restore(JSON.parse(JSON.stringify(second.save(0))))!
    expect(third.snapshot(0, ENV, false)).toMatchObject({ pageLoads: 4, reloadReasons: { update: 1, staleChunk: 0, reauth: 1, other: 1 } })
    markNavigation('stale-chunk')
    resetNavigationForTest()
    expect(ViewerTelemetry.restore(JSON.parse(JSON.stringify(third.save(0))))!.snapshot(0, ENV, false).reloadReasons).toMatchObject({ staleChunk: 1, other: 1 })
    // 老版本存的没有这一项、存的数坏了：当 0，这一次算别的
    resetNavigationForTest()
    const junk = ViewerTelemetry.restore({ ...t.save(0), reloads: { update: 'x', staleChunk: -2 } })!
    expect(junk.snapshot(0, ENV, false).reloadReasons).toEqual({ update: 0, staleChunk: 0, reauth: 0, other: 1 })
    sessionStorage.clear()
    resetNavigationForTest()
  })

  it('对方没响应的次数、最长一次存下来接着记；坏的数不读', () => {
    const t = new ViewerTelemetry()
    t.peerQuiet(5000, true)
    t.peerQuiet(9000, false)
    t.peerQuiet(5000, true)
    t.peerQuiet(-1, true)
    t.peerQuiet(Number.NaN, true)
    expect(t.snapshot(0, ENV, false).quiet).toEqual({ count: 2, longestMs: 9000 })
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(0))))!
    restored.peerQuiet(12_345.6, true)
    expect(restored.snapshot(0, ENV, false).quiet).toEqual({ count: 3, longestMs: 12_346 })
    const junk = ViewerTelemetry.restore({ ...t.save(0), quiet: { count: 'x', longestMs: -5 }, pageLoads: -3, visibleMs: 'y' })!
    expect(junk.snapshot(0, ENV, false)).toMatchObject({ quiet: { count: 0, longestMs: 0 }, pageLoads: 2, visibleSeconds: 0 })
  })

  it('不认识的东西不读', () => {
    expect(ViewerTelemetry.restore(null)).toBeNull()
    expect(ViewerTelemetry.restore({ v: 2 })).toBeNull()
    expect(ViewerTelemetry.restore('x')).toBeNull()
    const junk = ViewerTelemetry.restore({ v: 1, freezes: 'many', decodedFps: { kept: ['a', 3], count: -1 }, errors: { items: [{ text: 5 }] } })
    expect(junk).not.toBeNull()
    expect(junk!.snapshot(0, ENV, false)).toMatchObject({ freezes: 0, errors: [], decodedFps: { samples: 1, p50: 3 } })
  })
})

describe('浏览器：只报品牌和大版本、系统', () => {
  const chromeUa = (extra = '') => `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36${extra}`

  it('Chromium 系看 userAgentData：Edge、手机上的 Chrome；GREASE 品牌不算', () => {
    expect(describeBrowser({
      userAgent: chromeUa(' Edg/142.0.0.0'),
      userAgentData: { brands: [{ brand: 'Chromium', version: '142' }, { brand: 'Microsoft Edge', version: '142' }, { brand: 'Not_A Brand', version: '99' }], platform: 'Windows', mobile: false },
    })).toEqual({ browser: 'Edge 142', platform: 'Windows' })
    expect(describeBrowser({
      userAgent: 'Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Mobile Safari/537.36',
      userAgentData: { brands: [{ brand: 'Not)A;Brand', version: '8' }, { brand: 'Chromium', version: '141' }, { brand: 'Google Chrome', version: '141' }], platform: 'Android', mobile: true },
    })).toEqual({ browser: 'Chrome 141', platform: 'Android（手机）' })
  })

  it('没有 userAgentData：从 User-Agent 里认（Safari、Firefox、iPad 冒充 Mac）', () => {
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1' }))
      .toEqual({ browser: 'Safari 18', platform: 'iOS' })
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15', maxTouchPoints: 5 }))
      .toEqual({ browser: 'Safari 18', platform: 'iPadOS' })
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15', maxTouchPoints: 0 }))
      .toEqual({ browser: 'Safari 18', platform: 'macOS' })
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0' }))
      .toEqual({ browser: 'Firefox 133', platform: 'Windows' })
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) EdgiOS/131.0.2903.92 Version/18.0 Mobile/15E148 Safari/604.1' }).browser)
      .toBe('Edge 131')
    expect(describeBrowser({ userAgent: 'something odd' })).toEqual({ browser: '未知', platform: '未知' })
  })

  it('无界面的浏览器（端到端测试里）也认得出来', () => {
    expect(describeBrowser({ userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0' }))
      .toEqual({ browser: 'Edge 142', platform: 'Windows' })
    expect(describeBrowser({ userAgent: chromeUa(), userAgentData: { brands: [{ brand: 'HeadlessEdge', version: '142' }, { brand: 'Chromium', version: '142' }], platform: 'Windows' } }).browser)
      .toBe('Edge 142')
  })

  it('不认识的 Chromium 系（没报自己的品牌）：按 User-Agent 里的 Chrome 报', () => {
    expect(describeBrowser({ userAgent: chromeUa(), userAgentData: { brands: [{ brand: 'Chromium', version: '140' }, { brand: 'Not.A/Brand', version: '24' }], platform: 'Linux' } }))
      .toEqual({ browser: 'Chrome 142', platform: 'Linux' })
  })
})

describe('线路和网络', () => {
  it('开始时的线路只记第一次', () => {
    const t = new ViewerTelemetry()
    expect(t.snapshot(0, ENV, false).lines?.initial).toBeNull()
    t.lineStarted(true)
    const revision = t.revision
    t.lineStarted(false)
    expect(t.revision).toBe(revision)
    expect(t.snapshot(0, ENV, false).lines?.initial).toBe('realtime')
    const relay = new ViewerTelemetry()
    relay.lineStarted(false)
    relay.lineStarted(true)
    expect(relay.snapshot(0, ENV, false).lines?.initial).toBe('relay')
  })

  it('什么都没发生时：切换次数是 0、没有快速线路段和关闭码、没有网络信息', () => {
    const snapshot = new ViewerTelemetry().snapshot(0, ENV, false)
    expect(snapshot.lines).toEqual({ initial: null, toRealtime: 0, toRelay: 0, overlayToRelay: 0, fastSegmentMs: null, relayCloses: [] })
    expect(snapshot.network).toBeNull()
  })

  it('菜单里的切换按方向分开记；提示上点的只记在 overlay 里', () => {
    const t = new ViewerTelemetry()
    t.lineChosen(true, 'menu')
    t.lineChosen(false, 'menu')
    t.lineChosen(true, 'menu')
    t.lineChosen(false, 'overlay')
    t.lineChosen(false, 'overlay')
    expect(t.snapshot(0, ENV, false).lines).toMatchObject({ toRealtime: 2, toRelay: 1, overlayToRelay: 2 })
    expect(t.revision).toBe(5)
  })

  it('快速线路每段撑了多久记一个样本；重复开始不重新起算，没开始就结束不记', () => {
    const t = new ViewerTelemetry()
    t.fastShowing(500, false)
    expect(t.snapshot(500, ENV, false).lines?.fastSegmentMs).toBeNull()
    t.fastShowing(1000, true)
    t.fastShowing(2000, true)
    t.fastShowing(3000, false)
    t.fastShowing(3500, false)
    t.fastShowing(10_000, true)
    t.fastShowing(15_000, false)
    t.fastShowing(20_000, true)
    t.fastShowing(21_000, false)
    expect(t.snapshot(60_000, ENV, true).lines?.fastSegmentMs).toMatchObject({ samples: 3, min: 1000, p50: 2000, max: 5000 })
  })

  it('还在快速线路上的这一段：报告和存档算到当时，但不记下来', () => {
    const t = new ViewerTelemetry()
    t.fastShowing(0, true)
    t.fastShowing(1000, false)
    t.fastShowing(2000, true)
    expect(t.snapshot(5000, ENV, false).lines?.fastSegmentMs).toMatchObject({ samples: 2, max: 3000 })
    expect(t.save(7000).lines?.fastSegmentMs).toMatchObject({ count: 2, max: 5000 })
    expect(t.snapshot(9000, ENV, false).lines?.fastSegmentMs).toMatchObject({ samples: 2, max: 7000 })
    t.fastShowing(10_000, false)
    expect(t.snapshot(60_000, ENV, true).lines?.fastSegmentMs).toMatchObject({ samples: 2, min: 1000, max: 8000 })
  })

  it('中继断开按关闭码记，不是正常关闭的另外标出，重复的记次数', () => {
    const t = new ViewerTelemetry()
    t.relayClosed(1006, false)
    t.relayClosed(1006, false)
    t.relayClosed(1001, true)
    t.relayClosed(1006, true)
    expect(t.snapshot(0, ENV, false).lines?.relayCloses).toEqual(['1006 非正常（2 次）', '1001', '1006'])
    expect(t.revision).toBe(4)
  })

  it('浏览器报的网络只记第一次：带宽换成 kbps，带宽和往返取整', () => {
    const t = new ViewerTelemetry()
    t.networkInfo({ effectiveType: '4g', downlink: 1.2345, rtt: 49.6 })
    const revision = t.revision
    t.networkInfo({ effectiveType: '2g', downlink: 0.1, rtt: 900 })
    expect(t.revision).toBe(revision)
    expect(t.snapshot(0, ENV, false).network).toEqual({ effectiveType: '4g', downlinkKbps: 1235, rttMs: 50, changes: 0, offline: 0 })
  })

  it('不认识的网络类型不记；浏览器没有 navigator.connection 时都是 null', () => {
    for (const type of ['slow-2g', '2g', '3g', '4g'] as const) {
      const t = new ViewerTelemetry()
      t.networkInfo({ effectiveType: type })
      expect(t.snapshot(0, ENV, false).network?.effectiveType).toBe(type)
    }
    const odd = new ViewerTelemetry()
    odd.networkInfo({ effectiveType: '5g', downlink: Number.POSITIVE_INFINITY, rtt: Number.NaN })
    expect(odd.snapshot(0, ENV, false).network).toEqual({ effectiveType: null, downlinkKbps: null, rttMs: null, changes: 0, offline: 0 })
    const none = new ViewerTelemetry()
    none.networkInfo(undefined)
    expect(none.snapshot(0, ENV, false).network).toEqual({ effectiveType: null, downlinkKbps: null, rttMs: null, changes: 0, offline: 0 })
  })

  it('网络变化和断网分开计数；没记过开始时的网络也能记', () => {
    const t = new ViewerTelemetry()
    t.networkEvent('offline')
    t.networkEvent('change')
    t.networkEvent('change')
    expect(t.snapshot(0, ENV, false).network).toEqual({ effectiveType: null, downlinkKbps: null, rttMs: null, changes: 2, offline: 1 })
    expect(t.revision).toBe(3)
  })

  it('已经报出去的网络信息不会跟着之后的事件变', () => {
    const t = new ViewerTelemetry()
    t.networkInfo({ effectiveType: '4g' })
    const before = t.snapshot(0, ENV, false)
    t.networkEvent('change')
    expect(before.network?.changes).toBe(0)
  })

  it('刷新页面：线路和网络存下来再读回来一样，接着记', () => {
    const t = new ViewerTelemetry()
    t.lineStarted(true)
    t.lineChosen(true, 'menu')
    t.lineChosen(false, 'menu')
    t.lineChosen(false, 'overlay')
    t.fastShowing(0, true)
    t.fastShowing(4000, false)
    t.fastShowing(5000, true)
    t.relayClosed(1006, false)
    t.relayClosed(1006, false)
    t.relayClosed(1000, true)
    t.networkInfo({ effectiveType: '3g', downlink: 0.75, rtt: 300 })
    t.networkEvent('change')
    t.networkEvent('offline')
    const snapshot = t.snapshot(7000, ENV, false)
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(7000))))!
    // 存的时候还在快速线路上的那一段到存档时为止，读回来以后不再往上加
    const after = restored.snapshot(60_000, ENV, false)
    expect(after.lines).toEqual(snapshot.lines)
    expect(after.network).toEqual(snapshot.network)
    expect(after.lines?.fastSegmentMs).toMatchObject({ samples: 2, min: 2000, max: 4000 })

    restored.lineStarted(false)
    restored.networkInfo({ effectiveType: '4g' })
    restored.fastShowing(70_000, true)
    restored.fastShowing(71_000, false)
    restored.relayClosed(1006, false)
    restored.networkEvent('offline')
    const next = restored.snapshot(72_000, ENV, true)
    expect(next.lines).toMatchObject({ initial: 'realtime', fastSegmentMs: { samples: 3, min: 1000 }, relayCloses: ['1006 非正常（3 次）', '1000'] })
    expect(next.network).toMatchObject({ effectiveType: '3g', downlinkKbps: 750, rttMs: 300, changes: 1, offline: 2 })
  })

  it('存档里不认识的线路和网络值不读', () => {
    const restored = ViewerTelemetry.restore({
      v: 1,
      lines: {
        initial: 'wifi', toRealtime: -3, toRelay: '2', overlayToRelay: 1.9, fastSegmentMs: { kept: ['x'], count: -1 },
        relayCloses: { items: [
          { text: '1006 非正常', count: 2 }, { text: '1001', count: 1 }, { text: '123456', count: 1 },
          { text: '1006 别的话', count: 1 }, { text: 'https://example.invalid', count: 1 }, { text: 7, count: 1 },
        ], others: 0 },
      },
      network: { effectiveType: '5g', downlinkKbps: -1, rttMs: '30', changes: -2, offline: 2.7 },
    })!
    const snapshot = restored.snapshot(0, ENV, false)
    expect(snapshot.lines).toEqual({
      initial: null, toRealtime: 0, toRelay: 0, overlayToRelay: 1, fastSegmentMs: null, relayCloses: ['1006 非正常（2 次）', '1001'],
    })
    expect(snapshot.network).toEqual({ effectiveType: null, downlinkKbps: null, rttMs: null, changes: 0, offline: 2 })
  })

  it('老版本的存档里没有线路和网络：按没记过算', () => {
    const saved = new ViewerTelemetry().save(0)
    delete saved.lines
    delete saved.network
    const snapshot = ViewerTelemetry.restore(saved)!.snapshot(0, ENV, false)
    expect(snapshot.lines).toEqual({ initial: null, toRealtime: 0, toRelay: 0, overlayToRelay: 0, fastSegmentMs: null, relayCloses: [] })
    expect(snapshot.network).toBeNull()
  })
})
