import { describe, expect, it } from 'vitest'
import {
  FastLineAdvisor, JITTER_MS_TRIGGER, LOSS_MIN_PACKETS, LOSS_PERMILLE_TRIGGER,
  RECOVERY_SECONDS, RESUME_GRACE_MS, SUSTAINED_BAD_SECONDS, type FastReportSample,
} from './fastLineAdvisor'

function report(patch: Partial<FastReportSample> = {}): FastReportSample {
  return {
    measured: true,
    intervalMs: 1000,
    packetsLost: 0,
    packetsReceived: 40,
    lossPermille: 0,
    jitterBufferMs: 20,
    emittedFrames: 25,
    ...patch,
  }
}

describe('FastLineAdvisor：快速线路持续高丢包或卡顿时克制提示一次', () => {
  it('持续高丢包达标后触发一次；恢复后自动消失且同一会话不再重复弹出', () => {
    const advisor = new FastLineAdvisor()
    let now = 1000
    // 首份无基线回报不计入
    expect(advisor.onReport(now, report({ measured: false, packetsLost: 10, lossPermille: 200 }), true)).toBeNull()

    // 连续 SUSTAINED_BAD_SECONDS - 1 秒不触发
    for (let i = 0; i < SUSTAINED_BAD_SECONDS - 1; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ packetsLost: 4, packetsReceived: 36, lossPermille: 100 }), true)).toBeNull()
    }
    // 满阈值秒：触发 loss 建议
    now += 1000
    expect(advisor.onReport(now, report({ packetsLost: 4, packetsReceived: 36, lossPermille: 100 }), true)).toBe('loss')

    // 恢复前 4 秒仍在显示
    for (let i = 0; i < RECOVERY_SECONDS - 1; i++) {
      now += 1000
      expect(advisor.onReport(now, report(), true)).toBe('loss')
    }
    // 第 5 个干净测量秒：自动消失
    now += 1000
    expect(advisor.onReport(now, report(), true)).toBeNull()

    // 之后再次持续高丢包：克制只提示一次，不再弹出
    for (let i = 0; i < SUSTAINED_BAD_SECONDS + 3; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ packetsLost: 8, packetsReceived: 32, lossPermille: 200 }), true)).toBeNull()
    }
  })

  it('无充分数据时不提示：静止画面小包量、丢包数太少、缺少 RTP 时间戳都不误报', () => {
    const advisor = new FastLineAdvisor()
    let now = 1000
    // 静止画面每 2 秒几个保活包，哪怕丢 1-2 个包比例很高也不算持续高丢包
    for (let i = 0; i < 15; i++) {
      now += 1000
      expect(advisor.onReport(now, report({
        packetsLost: 2, packetsReceived: 4, lossPermille: 333, jitterBufferMs: 400, emittedFrames: 1,
      }), true)).toBeNull()
    }
    // 包数够但仅丢 2 个包（< LOSS_MIN_LOST_PACKETS），或丢包率低于阈值：不提示
    for (let i = 0; i < 10; i++) {
      now += 1000
      expect(advisor.onReport(now, report({
        packetsLost: 2, packetsReceived: LOSS_MIN_PACKETS, lossPermille: LOSS_PERMILLE_TRIGGER - 1,
      }), true)).toBeNull()
    }
    // 浏览器不给 RTP 时间戳（mediaMs = null）：不靠本机间隔猜卡顿
    for (let i = 0; i < 10; i++) {
      now += 2000
      expect(advisor.onFrame(now, null, true)).toBeNull()
    }
    // 正常静止画面有 RTP 时间戳（mediaGap === gap，没有晚到）：不提示
    let media = 0
    for (let i = 0; i < 10; i++) {
      now += 2000
      media += 2000
      expect(advisor.onFrame(now, media, true)).toBeNull()
    }
  })

  it('短暂抖动后恢复不会触发；持续高抖动缓冲（有足够出帧）会触发 stutter', () => {
    const advisor = new FastLineAdvisor()
    let now = 1000
    for (let i = 0; i < SUSTAINED_BAD_SECONDS - 1; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ jitterBufferMs: JITTER_MS_TRIGGER + 50, emittedFrames: 15 }), true)).toBeNull()
    }
    // 中间恢复一秒，计数清零
    now += 1000
    expect(advisor.onReport(now, report({ jitterBufferMs: 30, emittedFrames: 20 }), true)).toBeNull()
    for (let i = 0; i < SUSTAINED_BAD_SECONDS - 1; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ jitterBufferMs: JITTER_MS_TRIGGER + 50, emittedFrames: 15 }), true)).toBeNull()
    }
    now += 1000
    expect(advisor.onReport(now, report({ jitterBufferMs: JITTER_MS_TRIGGER + 50, emittedFrames: 15 }), true)).toBe('stutter')
  })

  it('反复真实卡顿（stuck / 晚到帧）按 1.5s 去重，15 秒内满 3 次且跨度 ≥ 4 秒触发 stutter', () => {
    const advisor = new FastLineAdvisor()
    // 第一次卡顿：stuck 和紧随其后的晚到帧合并为一次
    advisor.onFrame(1000, 1000, true)
    expect(advisor.onStuck(2000, true)).toBeNull()
    expect(advisor.onFrame(2600, 1100, true)).toBeNull() // 600ms 内去重

    // 第二次卡顿
    expect(advisor.onStuck(4500, true)).toBeNull()

    // 第三次卡顿（跨度 6500 - 2000 = 4500 >= 4000）：触发
    expect(advisor.onStuck(6500, true)).toBe('stutter')
  })

  it('页面切后台、定时器休眠或权限暂停时重置并给宽限，不误报；忽略后永不再弹', () => {
    const advisor = new FastLineAdvisor()
    let now = 1000
    for (let i = 0; i < SUSTAINED_BAD_SECONDS - 1; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ packetsLost: 5, packetsReceived: 35, lossPermille: 125 }), true)).toBeNull()
    }
    // 切后台再回来：清零且给 2s 宽限
    advisor.onVisibilityChange(now + 100, false)
    advisor.onVisibilityChange(now + 5000, true)
    now += 5000
    // 宽限期内不计入
    expect(advisor.onReport(now + 1000, report({ packetsLost: 5, packetsReceived: 35, lossPermille: 125 }), true)).toBeNull()
    // 定时器休眠（intervalMs > 3000）也重置
    now += RESUME_GRACE_MS + 1000
    expect(advisor.onReport(now, report({ intervalMs: 6000, packetsLost: 10, packetsReceived: 30, lossPermille: 250 }), true)).toBeNull()
    // 权限暂停期间不触发，恢复后重算
    advisor.onPaused(now + 500, true)
    expect(advisor.onStuck(now + 1000, false)).toBeNull()
    advisor.onPaused(now + 1500, false)
    // 真正持续高丢包触发后，用户点击忽略：立即消失且不再弹
    now += 1500 + RESUME_GRACE_MS
    for (let i = 0; i < SUSTAINED_BAD_SECONDS; i++) {
      now += 1000
      advisor.onReport(now, report({ packetsLost: 5, packetsReceived: 35, lossPermille: 125 }), true)
    }
    expect(advisor.suggestion).toBe('loss')
    expect(advisor.dismiss()).toBeNull()
    for (let i = 0; i < SUSTAINED_BAD_SECONDS + 2; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ packetsLost: 8, packetsReceived: 32, lossPermille: 200 }), true)).toBeNull()
    }
  })

  it('恢复期间没有实际收到任何包时，不误判为已恢复', () => {
    const advisor = new FastLineAdvisor()
    let now = 1000
    for (let i = 0; i < SUSTAINED_BAD_SECONDS; i++) {
      now += 1000
      advisor.onReport(now, report({ packetsLost: 5, packetsReceived: 35, lossPermille: 125 }), true)
    }
    expect(advisor.suggestion).toBe('loss')
    for (let i = 0; i < RECOVERY_SECONDS + 2; i++) {
      now += 1000
      expect(advisor.onReport(now, report({ packetsLost: 0, packetsReceived: 0, lossPermille: 0, emittedFrames: 0 }), true)).toBe('loss')
    }
  })
})
