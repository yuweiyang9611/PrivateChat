import { expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { getConnection } from './connection'
import { useMessagesStore } from '@/stores/messages'
import { useConversationsStore } from '@/stores/conversations'
import { db } from '@/db'

const server = vi.hoisted(() => ({
  reconnect: () => {}, invoke: vi.fn(), flushCompleted: vi.fn(), pages: [] as number[], interrupted: false,
}))
vi.mock('@microsoft/signalr', async (original) => ({
  ...await original<typeof import('@microsoft/signalr')>(),
  HubConnectionBuilder: class {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() {
      return { onreconnected: (cb: () => void) => { server.reconnect = cb }, onclose() {}, onreconnecting() {}, on() {}, invoke: server.invoke }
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
vi.mock('@/stores/calls', () => ({ useCallsStore: () => ({ refresh: server.flushCompleted }) }))
vi.mock('@/stores/remote', () => ({ useRemoteStore: () => ({ resync() {} }) }))
vi.mock('@/stores/drive', () => ({ useDriveStore: () => ({ resync() {} }) }))
vi.mock('@/stores/moments', () => ({ useMomentsStore: () => ({ resync() {} }) }))

it('重连补齐超出 Sync 上限的当前聊天，分页补撤回并阻止迟到消息恢复原文', async () => {
  setActivePinia(createPinia())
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
  server.reconnect()
  await vi.waitFor(() => expect(server.flushCompleted).toHaveBeenCalledOnce())
  await messages.applyIncoming([message(502)])
  expect(messages.lastSeqs()).toMatchObject({ c: 201 })
  server.reconnect()
  await vi.waitFor(() => expect(server.flushCompleted).toHaveBeenCalledTimes(2))
  expect(server.invoke).toHaveBeenCalledWith('SyncRecalls', 'cold-7')
  expect(server.pages).toEqual([1, 201])
  expect(messages.lastSeqs()).toMatchObject({ c: 502 })
  expect(messages.list('c').map(m => m.seq)).toEqual(Array.from({ length: 502 }, (_, i) => i + 1))
  expect(messages.list('c')[2]).toMatchObject({ deleted: true, body: null })
  expect(await db.messages.get(cached.id)).toMatchObject({ deleted: true, body: null })
  await messages.applyUpdated(message(3))
  expect(await db.messages.get('msg3')).toMatchObject({ deleted: true, body: null })
})
