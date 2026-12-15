import { beforeEach, describe, expect, it, vi } from 'vitest'

const posts = vi.hoisted(() => [] as [string, unknown][])

vi.mock('@/api/client', () => ({
  api: {
    POST: async (path: string, init: unknown) => {
      posts.push([path, init])
      return { data: { pullGeneration: 3, iceServers: [] }, response: { ok: true, status: 200 } }
    },
  },
}))

const { callsApi } = await import('./api')

describe('callsApi.signaling：订阅代号', () => {
  beforeEach(() => { posts.length = 0 })

  it('订阅相关的请求带上调用时给的代号；发布相关的不带', async () => {
    const s = callsApi.signaling('call-1', 'p-1')
    await s.pull([{ participantId: 'p-dad', trackName: 'a' }], 0)
    await s.renegotiate({ type: 'answer', sdp: 'v=0' }, 2)
    await s.closePulled(['m1'], 2)
    expect(await s.resetPull!(2)).toEqual({ pullGeneration: 3, iceServers: [] })
    await s.unpublish(['t1'])
    expect(posts.map(([path, init]) => [path, (init as { params: { query: unknown } }).params.query])).toEqual([
      ['/api/calls/{id}/pull', { participantId: 'p-1', pullGeneration: 0 }],
      ['/api/calls/{id}/renegotiate', { participantId: 'p-1', pullGeneration: 2 }],
      ['/api/calls/{id}/pull/close', { participantId: 'p-1', pullGeneration: 2 }],
      ['/api/calls/{id}/pull/reset', { participantId: 'p-1', pullGeneration: 2 }],
      ['/api/calls/{id}/unpublish', { participantId: 'p-1' }],
    ])
    // 重建没有请求体
    expect(posts[3]![1]).not.toHaveProperty('body')
  })

  it('没开单独重建（代号 null / 不给）：和以前一样只带参与者 Id', async () => {
    const s = callsApi.signaling('call-1', 'p-1')
    await s.pull([{ participantId: 'p-dad', trackName: 'a' }], null)
    await s.renegotiate({ type: 'answer', sdp: 'v=0' })
    await s.closePulled(['m1'], undefined)
    for (const [, init] of posts) expect((init as { params: { query: unknown } }).params.query).toEqual({ participantId: 'p-1' })
  })
})
