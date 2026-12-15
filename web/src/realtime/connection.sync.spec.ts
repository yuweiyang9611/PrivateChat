import { expect, it, onTestFinished, vi } from 'vitest'
import type { HubConnection } from '@microsoft/signalr'
import { createPinia, disposePinia, setActivePinia } from 'pinia'
import { getConnection, onReconnected, stopConnection } from './connection'
import { bindChatRealtime, bindRealtimeStores, unbindRealtimeStores } from './bindings'
import { useMessagesStore } from '@/stores/messages'
import { useConversationsStore } from '@/stores/conversations'
import { useDriveStore } from '@/stores/drive'
import { useMomentsStore } from '@/stores/moments'
import { useRemoteStore } from '@/stores/remote'
import { useCallsStore } from '@/stores/calls'
import { db } from '@/db'

const server = vi.hoisted(() => ({
  reconnect: async () => {}, invoke: vi.fn(), pages: [] as number[], interrupted: false,
  on: vi.fn<HubConnection['on']>(), off: vi.fn<HubConnection['off']>(),
}))
vi.mock('@microsoft/signalr', async (original) => ({
  ...await original<typeof import('@microsoft/signalr')>(),
  HubConnectionBuilder: class {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() {
      return {
        onreconnected: (cb: () => Promise<void>) => { server.reconnect = cb },
        onclose() {}, onreconnecting() {}, on: server.on, off: server.off, invoke: server.invoke, stop: async () => {},
      }
    }
  },
}))
function message(seq: number) {
  return { id: 'msg'+seq, conversationId: 'c', seq, senderId: 'person', clientMessageId: 'client'+seq, type: 'Text' as const, body: 'text', payload: null,
    replyToId: null, createdAt: '2026-11-01T00:00:00Z', editedAt: null, deleted: false, attachments: [], reactions: [] }
}
vi.mock('@/api/client', async (original) => ({
  ...await original<typeof import('@/api/client')>(),
  api: { GET: async (path: string, opts?: { params: { query: { afterSeq: number; limit: number } } }) => {
    if (path === '/api/conversations') return { data: [{ id: 'c', lastSeq: 502, lastReadSeq: 1 }] }
    const { afterSeq, limit } = opts!.params.query
    server.pages.push(afterSeq)
    if (!server.interrupted && afterSeq === 201) {
      server.interrupted = true
      throw new TypeError('connection lost')
    }
    const end = Math.min(afterSeq + limit, 502)
    return { data: Array.from({ length: end - afterSeq }, (_, i) => message(end - i)) }
  } },
}))

it('建连前可注册，重复绑定只订阅一次，解绑后可在同一连接上重新订阅', () => {
  server.on.mockClear()
  server.off.mockClear()
  onTestFinished(unbindRealtimeStores)
  bindRealtimeStores()
  getConnection()
  const listeners = [...server.on.mock.calls]
  expect(listeners.map(([event]) => event).sort()).toEqual([
    'MessageReceived', 'MessageUpdated', 'MessageDeleted', 'ReactionChanged', 'ReadReceipt', 'Typing', 'Presence',
    'ConversationUpdated', 'DriveChanged', 'PostChanged', 'AlbumChanged', 'RemoteSessionChanged', 'DeviceChanged',
    'IncomingCall', 'CallUpdated', 'CallDeclined', 'ParticipantJoined', 'ParticipantLeft', 'ParticipantUpdated',
    'TrackPublished', 'TrackUnpublished', 'ScreenReceptionPoor', 'Notification',
  ].sort())
  bindRealtimeStores()
  expect(server.on.mock.calls).toEqual(listeners)
  unbindRealtimeStores()
  expect(server.off.mock.calls).toEqual(listeners)
  bindRealtimeStores()
  expect(server.on).toHaveBeenCalledTimes(2 * listeners.length)
})

it('重连时依次加载会话、同步并补发消息和已读回执、刷新网盘、动态、远程和通话', async () => {
  const pinia = createPinia()
  setActivePinia(pinia)
  onTestFinished(() => disposePinia(pinia))
  const steps: string[] = []
  const messages = useMessagesStore()
  vi.spyOn(useConversationsStore(), 'load').mockImplementation(async () => { steps.push('conversations.load') })
  server.invoke.mockImplementationOnce(async (method: string) => {
    steps.push(method)
    return { messages: {}, needFullReload: [] }
  })
  vi.spyOn(messages, 'applySynced').mockImplementation(async () => { steps.push('applySynced') })
  vi.spyOn(messages, 'flushOutbox').mockImplementation(async () => { steps.push('flushOutbox') })
  vi.spyOn(messages, 'flushPendingReads').mockImplementation(async () => { steps.push('flushPendingReads') })
  vi.spyOn(useDriveStore(), 'resync').mockImplementation(() => { steps.push('drive.resync') })
  vi.spyOn(useMomentsStore(), 'resync').mockImplementation(() => { steps.push('moments.resync') })
  vi.spyOn(useRemoteStore(), 'resync').mockImplementation(() => { steps.push('remote.resync') })
  vi.spyOn(useCallsStore(), 'refresh').mockImplementation(async () => { steps.push('calls.refresh') })

  const register = vi.spyOn(await import('./connection'), 'onReconnected')
  onTestFinished(() => register.mockRestore())
  onTestFinished(unbindRealtimeStores)
  bindRealtimeStores()
  expect(register.mock.calls.map(([order]) => order).sort((a, b) => a - b)).toEqual([10, 20, 30, 40, 50, 60])
  getConnection()
  await server.reconnect()
  expect(steps).toEqual([
    'conversations.load', 'Sync', 'applySynced', 'flushOutbox', 'flushPendingReads',
    'drive.resync', 'moments.resync', 'remote.resync', 'calls.refresh',
  ])
})

it('重连补齐超出 Sync 上限的当前聊天，分页补撤回并阻止迟到消息恢复原文', async () => {
  setActivePinia(createPinia())
  onTestFinished(bindChatRealtime())
  const messages = useMessagesStore()
  useConversationsStore().fresh = true
  await messages.applyIncoming([message(1)])
  const cached = { ...message(7), id: 'cold-7', conversationId: 'cold', status: 'sent' as const }
  await db.messages.put(cached)
  server.invoke.mockImplementation(async (method: string, cursors: Record<string, number>) => {
    if (method === 'Sync' && cursors.c === 201) return {
      messages: { c: Array.from({length: 301}, (_, i) => message(202 + i)) }, needFullReload: [],
    }
    if (method === 'Sync') return { messages: {}, needFullReload: ['c'], recalls: {
      items: [{ messageId: 'cold-7', conversationId: 'cold', seq: 7 }], nextId: 'cold-7',
    } }
    return { items: [{ messageId: 'msg3', conversationId: 'c', seq: 3 }], nextId: null }
  })
  getConnection()
  await server.reconnect()
  await messages.applyIncoming([message(502)])
  expect(messages.lastSeqs()).toMatchObject({ c: 201 })
  await server.reconnect()
  expect(server.invoke).toHaveBeenCalledWith('SyncRecalls', 'cold-7')
  expect(server.pages).toEqual([1, 201])
  expect(messages.lastSeqs()).toMatchObject({ c: 502 })
  expect(messages.list('c').map(m => m.seq)).toEqual(Array.from({ length: 502 }, (_, i) => i + 1))
  expect(messages.list('c')[2]).toMatchObject({ deleted: true, body: null })
  expect(await db.messages.get(cached.id)).toMatchObject({ deleted: true, body: null })
  await messages.applyUpdated(message(3))
  expect(await db.messages.get('msg3')).toMatchObject({ deleted: true, body: null })
})

it('按优先级等待重连回调，跳过已退订的回调，失败后继续执行', async () => {
  const steps: string[] = []
  const error = new Error('sync failed')
  const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
  onTestFinished(() => warn.mockRestore())
  onTestFinished(onReconnected(30, () => { steps.push('last') }))
  onTestFinished(onReconnected(10, async () => {
    steps.push('start')
    await Promise.resolve()
    steps.push('finish')
  }))
  onTestFinished(onReconnected(20, async () => {
    steps.push('failed')
    throw error
  }))
  const dispose = onReconnected(15, () => { steps.push('disposed') })
  dispose()

  getConnection()
  await server.reconnect()
  expect(steps).toEqual(['start', 'finish', 'failed', 'last'])
  expect(warn).toHaveBeenCalledWith('SignalR reconnect hook failed', 20, error)
})

/** 第一个回调卡在第一轮里（等 release），第二个回调记录自己是哪一轮跑的 */
function stalledFirstPass() {
  const steps: string[] = []
  let pass = 0
  let release!: () => void
  onTestFinished(onReconnected(10, async () => {
    const mine = ++pass
    steps.push(`sync ${mine}`)
    if (mine === 1) await new Promise<void>((resolve) => { release = resolve })
  }))
  onTestFinished(onReconnected(20, () => { steps.push(`refresh ${pass}`) }))
  return { steps, release: () => release() }
}

it('上一轮重连回调还没跑完又连上一次：旧的那轮到此为止，后面的回调只由新的一轮执行', async () => {
  const { steps, release } = stalledFirstPass()
  getConnection()
  const stale = server.reconnect()
  await server.reconnect()
  expect(steps).toEqual(['sync 1', 'sync 2', 'refresh 2'])
  release()
  await stale
  expect(steps).toEqual(['sync 1', 'sync 2', 'refresh 2'])
})

it('重连回调跑到一半时主动断开（退出登录）：剩下的回调不再执行', async () => {
  const { steps, release } = stalledFirstPass()
  getConnection()
  const stale = server.reconnect()
  await stopConnection()
  release()
  await stale
  expect(steps).toEqual(['sync 1'])
})
