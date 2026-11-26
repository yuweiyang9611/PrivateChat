import { expect, it, vi } from 'vitest'
import { DesktopSeenTracker } from './desktopSeen'
import { DesktopKind, DesktopReason } from './protocol'

const frame = { epoch: 7, kind: DesktopKind.SecurePrompt, see: true, operate: false, sas: false, fresh: true, reason: DesktopReason.None, fromTimestamp: 42 }

it('中继只确认已经画出的本段新帧，每段一次', () => {
  const send = vi.fn()
  const tracker = new DesktopSeenTracker(send)
  tracker.desktop({ ...frame, fresh: false }, 0)
  tracker.relayPaint(41)
  tracker.desktop(frame, 10)
  expect(send).not.toHaveBeenCalled()
  tracker.relayPaint(42)
  tracker.relayPaint(43)
  expect(send.mock.calls).toEqual([[7]])
  tracker.desktop({ ...frame, epoch: 8, fresh: false }, 20)
  tracker.relayPaint(60)
  expect(send).toHaveBeenCalledTimes(1)
  tracker.desktop({ ...frame, epoch: 8, fromTimestamp: 55 }, 30)
  expect(send.mock.calls).toEqual([[7], [8]])
})

it('快速线路按帧到达时间和往返时间确认，看不了或没收到新画面通知时不确认', () => {
  const send = vi.fn()
  const tracker = new DesktopSeenTracker(send)
  tracker.desktop({ ...frame, see: false }, 0)
  tracker.fastPaint(1000, 50)
  tracker.desktop(frame, 1000)
  tracker.fastPaint(1349, 50)
  expect(send).not.toHaveBeenCalled()
  tracker.fastPaint(1350, 50)
  tracker.fastPaint(1400, 50)
  tracker.reset()
  tracker.fastPaint(1500, 0)
  expect(send.mock.calls).toEqual([[7]])
})
