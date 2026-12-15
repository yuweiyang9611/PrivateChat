/**
 * 快速线路持续实际高丢包或卡顿时，给出一次性的“建议切到标准线路”提示：
 * - 不自动切线，只给出理由让页面展示可忽略的提示和手动按钮。
 * - 每个会话（实例）最多触发一次；用户忽略、切线或恢复消失后不再反复打扰。
 * - 无充分数据（首份无基线回报、包数/出帧数太少、浏览器不给 RTP 时间戳）、画面静止、
 *   页面在后台 / 定时器休眠、权限暂停或安全桌面、快速线路重连等待期间均不计入、不提示。
 */
export type FastLineSuggestionReason = 'loss' | 'stutter'

export interface FastReportSample {
  /** 是否已有上一份可比的统计（第一份为 false，忽略） */
  measured: boolean
  /** 距离上一份统计的时间（毫秒） */
  intervalMs: number
  /** 这一秒里新丢的视频包数 */
  packetsLost: number
  /** 这一秒里新收到的视频包数 */
  packetsReceived: number
  /** 丢包率（千分比 0..1000） */
  lossPermille: number
  /** 抖动缓冲平均停留时长（毫秒） */
  jitterBufferMs: number
  /** 这一秒里从抖动缓冲吐出的帧数 */
  emittedFrames: number
}

/** 持续高丢包：每秒至少 20 个包、至少丢 3 个包，且丢包率 ≥ 60‰（6%） */
export const LOSS_PERMILLE_TRIGGER = 60
export const LOSS_MIN_PACKETS = 20
export const LOSS_MIN_LOST_PACKETS = 3

/** 持续高缓冲延迟（卡顿）：每秒至少吐出 5 帧且平均抖动缓冲 ≥ 250 ms */
export const JITTER_MS_TRIGGER = 250
export const JITTER_MIN_EMITTED = 5

/** 连续多少个有效秒才判定“持续高丢包 / 持续高缓冲” */
export const SUSTAINED_BAD_SECONDS = 5
/** 中间连续这么多秒样本量不足（画面停住），就重置未完成的累计，避免把相隔很久的偶发拼在一起 */
export const INSUFFICIENT_GAP_LIMIT = 2

/** 反复实际卡顿（补包卡死 / 有 RTP 时间戳佐证的晚到帧）：15 秒内至少 3 次、首尾跨度 ≥ 4 秒 */
export const STUTTER_WINDOW_MS = 15_000
export const STUTTER_MIN_EVENTS = 3
export const STUTTER_MIN_SPAN_MS = 4_000
/** 同一次卡住（例如 StuckWatch 要关键帧 + 关键帧晚到）合并为一次 */
export const STUTTER_DEDUP_MS = 1_500
/** 与 ViewerTelemetry 一致：仅在有对端 RTP 媒体时间、且本端多等了 250 ms 以上才算实际卡住 */
export const FREEZE_GAP_MS = 500
export const FREEZE_LATE_MS = 250

/** 采样间隔不正常（重复回调或定时器休眠/后台限频）时跳过并重置 */
export const MIN_REPORT_INTERVAL_MS = 500
export const MAX_REPORT_INTERVAL_MS = 3_000
/** 从后台切回或从权限暂停恢复后，先缓 2 秒再重新累计 */
export const RESUME_GRACE_MS = 2_000

/** 提示出现后，连续多少个干净的测量秒（且实际收到包）自动收起 */
export const RECOVERY_SECONDS = 5
export const RECOVERY_LOSS_PERMILLE = 20
export const RECOVERY_JITTER_MS = 120

function nonNeg(value: number | undefined): number {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : 0
}

export class FastLineAdvisor {
  private shown = false
  private activeReason: FastLineSuggestionReason | null = null
  private badLossStreak = 0
  private lossInsufficientGap = 0
  private badJitterStreak = 0
  private jitterInsufficientGap = 0
  private stutterEvents: number[] = []
  private lastStutterAt = Number.NEGATIVE_INFINITY
  private lastFrameAt: number | null = null
  private lastMediaMs: number | null = null
  private graceUntil = Number.NEGATIVE_INFINITY
  private recoveryStreak = 0
  private recoveryPackets = 0

  constructor(alreadySuggested = false) {
    this.shown = alreadySuggested
  }

  get suggestion(): FastLineSuggestionReason | null {
    return this.activeReason
  }

  /** 页面切后台或回到前台：清掉未完成的累计和上一帧基线，回前台后给足宽限 */
  onVisibilityChange(now: number, visible: boolean): FastLineSuggestionReason | null {
    this.resetStreaks(now, visible)
    return this.activeReason
  }

  /** 安全桌面 / 权限暂停 / 截屏失败：不与暂停遮罩抢位置，恢复后重新累计 */
  onPaused(now: number, paused: boolean): FastLineSuggestionReason | null {
    if (paused) {
      this.activeReason = null
      this.resetStreaks(now, false)
    } else {
      this.resetStreaks(now, true)
    }
    return this.activeReason
  }

  /** 离开快速线路（切到标准线路、断线重连等待、对端离开、关闭客户端） */
  onLineInactive(): FastLineSuggestionReason | null {
    this.activeReason = null
    this.resetStreaks()
    return this.activeReason
  }

  /** 用户手动忽略提示：本次不再展示 */
  dismiss(): FastLineSuggestionReason | null {
    this.activeReason = null
    this.shown = true
    this.resetStreaks()
    return this.activeReason
  }

  /** 快速线路画出一帧；仅在有对端 RTP 时间戳（mediaMs !== null）时判断是否真实晚到卡住 */
  onFrame(now: number, mediaMs: number | null, eligible: boolean): FastLineSuggestionReason | null {
    if (!eligible) {
      this.lastFrameAt = null
      this.lastMediaMs = null
      return this.activeReason
    }
    if (now < this.graceUntil) {
      this.lastFrameAt = now
      this.lastMediaMs = mediaMs
      return this.activeReason
    }
    if (mediaMs !== null && this.lastFrameAt !== null && this.lastMediaMs !== null) {
      const gap = now - this.lastFrameAt
      const mediaGap = mediaMs - this.lastMediaMs
      if (gap > FREEZE_GAP_MS && mediaGap >= 0 && gap - mediaGap > FREEZE_LATE_MS) {
        this.recordStutter(now)
      }
    }
    this.lastFrameAt = now
    this.lastMediaMs = mediaMs
    return this.activeReason
  }

  /** StuckWatch 判定卡在补不回来的包上：这是明确的丢包卡顿事件（静止画面不会触发） */
  onStuck(now: number, eligible: boolean): FastLineSuggestionReason | null {
    if (!eligible || now < this.graceUntil) return this.activeReason
    this.recordStutter(now)
    return this.activeReason
  }

  /** 每秒一次的接收回报：累计持续高丢包 / 高抖动缓冲，或在提示展示后检测是否已恢复 */
  onReport(now: number, sample: FastReportSample, eligible: boolean): FastLineSuggestionReason | null {
    if (!eligible || !sample.measured) return this.activeReason
    const intervalMs = nonNeg(sample.intervalMs)
    if (intervalMs < MIN_REPORT_INTERVAL_MS || intervalMs > MAX_REPORT_INTERVAL_MS) {
      this.resetStreaks(now, intervalMs > MAX_REPORT_INTERVAL_MS)
      return this.activeReason
    }
    if (now < this.graceUntil) return this.activeReason

    const packetsLost = nonNeg(sample.packetsLost)
    const packetsReceived = nonNeg(sample.packetsReceived)
    const totalPackets = packetsLost + packetsReceived
    const lossPermille = nonNeg(sample.lossPermille)
    const jitterBufferMs = nonNeg(sample.jitterBufferMs)
    const emittedFrames = nonNeg(sample.emittedFrames)

    const hasLossData = totalPackets >= LOSS_MIN_PACKETS
    const highLoss = hasLossData && packetsLost >= LOSS_MIN_LOST_PACKETS && lossPermille >= LOSS_PERMILLE_TRIGGER
    const hasJitterData = emittedFrames >= JITTER_MIN_EMITTED
    const highJitter = hasJitterData && jitterBufferMs >= JITTER_MS_TRIGGER

    if (this.activeReason !== null) {
      const recentStutter = now - this.lastStutterAt < intervalMs
      const cleanLoss = totalPackets === 0 || lossPermille < RECOVERY_LOSS_PERMILLE
      const cleanJitter = emittedFrames === 0 || jitterBufferMs < RECOVERY_JITTER_MS
      if (!recentStutter && !highLoss && !highJitter && cleanLoss && cleanJitter) {
        this.recoveryStreak++
        this.recoveryPackets += packetsReceived
        if (this.recoveryStreak >= RECOVERY_SECONDS && this.recoveryPackets > 0) {
          this.activeReason = null
          this.resetStreaks()
        }
      } else {
        this.recoveryStreak = 0
        this.recoveryPackets = 0
      }
      return this.activeReason
    }

    if (this.shown) return null

    if (highLoss) {
      this.badLossStreak++
      this.lossInsufficientGap = 0
    } else if (hasLossData) {
      this.badLossStreak = 0
      this.lossInsufficientGap = 0
    } else {
      this.lossInsufficientGap++
      if (this.lossInsufficientGap >= INSUFFICIENT_GAP_LIMIT) this.badLossStreak = 0
    }

    if (highJitter) {
      this.badJitterStreak++
      this.jitterInsufficientGap = 0
    } else if (hasJitterData) {
      this.badJitterStreak = 0
      this.jitterInsufficientGap = 0
    } else {
      this.jitterInsufficientGap++
      if (this.jitterInsufficientGap >= INSUFFICIENT_GAP_LIMIT) this.badJitterStreak = 0
    }

    if (this.badLossStreak >= SUSTAINED_BAD_SECONDS) this.trigger('loss')
    else if (this.badJitterStreak >= SUSTAINED_BAD_SECONDS) this.trigger('stutter')
    return this.activeReason
  }

  private recordStutter(now: number): void {
    if (this.activeReason !== null) {
      this.recoveryStreak = 0
      this.recoveryPackets = 0
      this.lastStutterAt = now
      return
    }
    if (this.shown) return
    if (now - this.lastStutterAt < STUTTER_DEDUP_MS) return
    this.lastStutterAt = now
    this.stutterEvents.push(now)
    const cutoff = now - STUTTER_WINDOW_MS
    while (this.stutterEvents.length && this.stutterEvents[0]! < cutoff) this.stutterEvents.shift()
    if (this.stutterEvents.length >= STUTTER_MIN_EVENTS && now - this.stutterEvents[0]! >= STUTTER_MIN_SPAN_MS) {
      this.trigger('stutter')
    }
  }

  private trigger(reason: FastLineSuggestionReason): void {
    this.shown = true
    this.activeReason = reason
    this.recoveryStreak = 0
    this.recoveryPackets = 0
  }

  private resetStreaks(now?: number, withGrace = false): void {
    this.badLossStreak = 0
    this.lossInsufficientGap = 0
    this.badJitterStreak = 0
    this.jitterInsufficientGap = 0
    this.stutterEvents = []
    this.lastStutterAt = Number.NEGATIVE_INFINITY
    this.lastFrameAt = null
    this.lastMediaMs = null
    this.recoveryStreak = 0
    this.recoveryPackets = 0
    if (withGrace && now !== undefined) this.graceUntil = now + RESUME_GRACE_MS
  }
}
