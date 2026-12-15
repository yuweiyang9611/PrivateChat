// 远程 store：创建会话时按目标 deviceId 把浏览器记着的线路偏好一起带给服务器（保留旧全局只读兜底）。
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { LEGACY_LINE_KEY, saveLine } from '@/features/remote/savedLine'

const post = vi.hoisted(() => vi.fn())
vi.mock('@/api/client', () => ({ api: { POST: post, GET: vi.fn() } }))
vi.mock('@/features/remote/api', () => ({
  RemoteApiError: class extends Error {},
  unwrap: async (p: Promise<unknown>) => p,
}))
vi.mock('./session', () => ({ useSessionStore: () => ({ user: { id: 'me' } }) }))
vi.mock('./family', () => ({ useFamilyStore: () => ({ nameOf: () => '家人' }) }))

import { useRemoteStore } from './remote'

describe('remote store start', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    localStorage.clear()
    post.mockReset()
    post.mockResolvedValue({ id: 's1', state: 'Pending', targetDeviceId: 'd1' })
  })

  it('没存过线路偏好时按快速线路开始', async () => {
    await useRemoteStore().start('d1', 'Control')
    expect(post).toHaveBeenCalledWith('/api/remote/sessions', { body: { targetDeviceId: 'd1', mode: 'Control', pin: null, startLine: 'realtime' } })
  })

  it('旧全局 remote.transport 仍作为只读兜底（含 PIN 发起）', async () => {
    localStorage.setItem(LEGACY_LINE_KEY, 'relay')
    await useRemoteStore().start('d1', 'View', '123456')
    expect(post.mock.calls[0]![1].body).toMatchObject({ targetDeviceId: 'd1', pin: '123456', startLine: 'relay' })
  })

  it('按目标 deviceId 读取各自偏好，互不影响，且覆盖旧全局兜底', async () => {
    localStorage.setItem(LEGACY_LINE_KEY, 'relay')
    saveLine('d1', 'realtime')
    saveLine('d2', 'relay')

    await useRemoteStore().start('d1', 'Control')
    await useRemoteStore().start('d2', 'Control', '654321')
    await useRemoteStore().start('d3', 'View')

    expect(post.mock.calls[0]![1].body).toMatchObject({ targetDeviceId: 'd1', pin: null, startLine: 'realtime' })
    expect(post.mock.calls[1]![1].body).toMatchObject({ targetDeviceId: 'd2', pin: '654321', startLine: 'relay' })
    expect(post.mock.calls[2]![1].body).toMatchObject({ targetDeviceId: 'd3', pin: null, startLine: 'relay' })
    expect(localStorage.getItem(LEGACY_LINE_KEY)).toBe('relay')
  })
})
