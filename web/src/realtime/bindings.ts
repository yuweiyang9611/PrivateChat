import type { MessageDto } from '@/api/client'
import type { CallDto } from '@/features/calls/api'
import type { RemoteSessionDto } from '@/features/remote/api'
import { useCallsStore, type CallDeclinedEvent, type ParticipantEvent, type ParticipantLeftEvent, type TrackEvent } from '@/stores/calls'
import { useConversationsStore } from '@/stores/conversations'
import { useDriveStore } from '@/stores/drive'
import { useMessagesStore } from '@/stores/messages'
import { useMomentsStore, type AlbumChangedEvent, type PostChangedEvent } from '@/stores/moments'
import { useRemoteStore } from '@/stores/remote'
import {
  getConnection, onHubEvent, onNetworkRestored, onReconnected, presence, sync, typing,
  type MessageDeletedEvent, type PresenceEvent, type ReactionsEvent, type ReadReceiptEvent, type RecallPage, type TypingEvent,
} from './connection'

async function syncChat(): Promise<void> {
  const messages = useMessagesStore()
  const lastSeqs = messages.lastSeqs()
  const result = await sync(lastSeqs)
  let recalls = result?.recalls
  while (recalls) {
    await messages.applyRecalls(recalls.items)
    recalls = recalls.nextId ? await getConnection().invoke<RecallPage>('SyncRecalls', recalls.nextId) : undefined
  }
  const missed = Object.values(result?.messages ?? {}).flat()
  await messages.applySynced(missed, lastSeqs, result?.needFullReload ?? [])
  if (result?.needFullReload?.length) {
    await useConversationsStore().load()
    for (const cid of result.needFullReload) {
      // 没打开过的会话按需加载，避免第一次登录就把全家的历史拉到内存。
      if (messages.byConversation[cid]) await messages.catchUp(cid, lastSeqs[cid] ?? 0)
    }
  }
}

function onTyping(e: TypingEvent): void {
  const list = new Set(typing.value[e.conversationId] ?? [])
  list.add(e.userId)
  typing.value = { ...typing.value, [e.conversationId]: [...list] }
  setTimeout(() => {
    const cur = new Set(typing.value[e.conversationId] ?? [])
    cur.delete(e.userId)
    typing.value = { ...typing.value, [e.conversationId]: [...cur] }
  }, 4_000)
}

export function bindChatRealtime(): () => void {
  const subscriptions = [
    onHubEvent('MessageReceived', (m: MessageDto) => void useMessagesStore().applyIncoming([m])),
    onHubEvent('MessageUpdated', (m: MessageDto) => void useMessagesStore().applyUpdated(m)),
    onHubEvent('MessageDeleted', (e: MessageDeletedEvent) => void useMessagesStore().markDeleted(e)),
    onHubEvent('ReactionChanged', (e: ReactionsEvent) => void useMessagesStore().applyReactions(e)),
    onHubEvent('ReadReceipt', (e: ReadReceiptEvent) => useConversationsStore().applyReadReceipt(e)),
    onHubEvent('Typing', onTyping),
    onHubEvent('Presence', (e: PresenceEvent) => { presence.value = { ...presence.value, [e.userId]: e } }),
    onHubEvent('ConversationUpdated', () => void useConversationsStore().load()),
    onReconnected(10, async () => {
      const conversations = useConversationsStore()
      // 先更新离线缓存的会话列表，补拉的新会话消息才有地方放。
      if (!conversations.fresh) await conversations.load()
    }),
    onReconnected(20, async () => {
      const messages = useMessagesStore()
      try {
        await syncChat()
      } finally {
        // 即使这次补拉失败，也要补发离线消息和已读回执。
        void messages.flushOutbox()
        void messages.flushPendingReads()
      }
    }),
    onNetworkRestored(() => void useMessagesStore().flushOutbox()),
  ]
  return () => subscriptions.forEach(dispose => dispose())
}

let subscriptions: (() => void)[] | undefined

export function bindRealtimeStores(): void {
  if (subscriptions) return
  subscriptions = [
    bindChatRealtime(),
    onHubEvent('DriveChanged', (e: { spaceId: string; parentId?: string | null }) => useDriveStore().onChanged(e)),
    onHubEvent('PostChanged', (e: PostChangedEvent) => useMomentsStore().onPostChanged(e)),
    onHubEvent('AlbumChanged', (e: AlbumChangedEvent) => useMomentsStore().onAlbumChanged(e)),
    onHubEvent('RemoteSessionChanged', (e: RemoteSessionDto) => useRemoteStore().onSessionChanged(e)),
    onHubEvent('DeviceChanged', () => useRemoteStore().onDeviceChanged()),
    onHubEvent('IncomingCall', (c: CallDto) => useCallsStore().onIncomingCall(c)),
    onHubEvent('CallUpdated', (c: CallDto) => useCallsStore().onCallUpdated(c)),
    onHubEvent('CallDeclined', (e: CallDeclinedEvent) => useCallsStore().onCallDeclined(e)),
    onHubEvent('ParticipantJoined', (e: ParticipantEvent) => useCallsStore().onParticipantJoined(e)),
    onHubEvent('ParticipantLeft', (e: ParticipantLeftEvent) => useCallsStore().onParticipantLeft(e)),
    onHubEvent('ParticipantUpdated', (e: ParticipantEvent) => useCallsStore().onParticipantUpdated(e)),
    onHubEvent('TrackPublished', (e: TrackEvent) => useCallsStore().onTrackPublished(e)),
    onHubEvent('TrackUnpublished', (e: TrackEvent) => useCallsStore().onTrackUnpublished(e)),
    onHubEvent('ScreenReceptionPoor', (e: Pick<TrackEvent, 'callId' | 'participantId' | 'trackName'>) => useCallsStore().onScreenReceptionPoor(e)),
    onHubEvent('Notification', () => { /* M1：站内通知 */ }),
    onReconnected(30, () => useDriveStore().resync()),
    onReconnected(40, () => useMomentsStore().resync()),
    onReconnected(50, () => useRemoteStore().resync()),
    onReconnected(60, () => useCallsStore().refresh()),
  ]
}

export function unbindRealtimeStores(): void {
  subscriptions?.forEach(dispose => dispose())
  subscriptions = undefined
}
