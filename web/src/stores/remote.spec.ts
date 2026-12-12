// 远程 store：创建会话时把浏览器记着的线路偏好一起带给服务器。
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'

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
    post.mockResolvedValue({ id: 's1', state: 'Pending' })
  })

  it('没存过线路偏好时按快速线路开始', async () => {
    await useRemoteStore().start('d1', 'Control')
    expect(post).toHaveBeenCalledWith('/api/remote/sessions', { body: { targetDeviceId: 'd1', mode: 'Control', pin: null, startLine: 'realtime' } })
  })

  it('浏览器记着标准线路时带 relay', async () => {
    localStorage.setItem('remote.transport', 'relay')
    await useRemoteStore().start('d1', 'View', '123456')
    expect(post.mock.calls[0][1].body).toMatchObject({ pin: '123456', startLine: 'relay' })
  })
})
