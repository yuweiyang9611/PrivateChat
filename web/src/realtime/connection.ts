import { HubConnection, HubConnectionBuilder, HubConnectionState, LogLevel, type IRetryPolicy, type RetryContext } from '@microsoft/signalr'
import { ref } from 'vue'
import { fetchMe, handleAuthLoss, reauthenticate, type MessageDto } from '@/api/client'
import { isOnline, onOnline } from '@/net/online'

export interface ReactionsEvent { messageId: string; conversationId: string; seq: number; reactions: { userId: string; emoji: string }[] }
export interface MessageDeletedEvent { messageId: string; conversationId: string; seq: number }
export interface ReadReceiptEvent { conversationId: string; userId: string; seq: number }
export interface TypingEvent { conversationId: string; userId: string }
export interface PresenceEvent { userId: string; online: boolean; lastSeenAt?: string | null }

export const connectionState = ref<HubConnectionState>(HubConnectionState.Disconnected)
export const presence = ref<Record<string, PresenceEvent>>({})
export const typing = ref<Record<string, string[]>>({})

let connection: HubConnection | null = null
/** 登录后为 true；退出登录 / 会话失效后为 false，此时不再自动重连 */
let wanted = false
let starting: Promise<void> | null = null
let retryTimer: number | undefined
let retryAttempt = 0
/** 每次连上 / 主动断开 +1：上一轮重连回调还没跑完时，发现变了就不再往下跑 */
let reconnectGen = 0

const hubSubscriptions = new Set<(conn: HubConnection) => void>()
const reconnectHooks = new Set<{ order: number; handler: () => void | Promise<void> }>()

export function onHubEvent<Args extends unknown[]>(event: string, handler: (...args: Args) => void): () => void {
  // SignalR 按函数引用退订。每次注册有自己的监听器，同一回调也能独立取消。
  const listener = (...args: Args) => handler(...args)
  const bind = (conn: HubConnection) => conn.on(event, listener)
  hubSubscriptions.add(bind)
  if (connection) bind(connection)
  return () => {
    hubSubscriptions.delete(bind)
    connection?.off(event, listener)
  }
}

/** 首次连上和重连成功都按 order 顺序执行，等待前一个回调完成。 */
export function onReconnected(order: number, handler: () => void | Promise<void>): () => void {
  const hook = { order, handler }
  reconnectHooks.add(hook)
  return () => reconnectHooks.delete(hook)
}

/** 浏览器恢复联网即可执行，无需等 SignalR 连上。退出登录后跳过。 */
export function onNetworkRestored(handler: () => void): () => void {
  return onOnline(() => { if (wanted) handler() })
}

/** 我们自己的重连退避（SignalR 内置重连放弃之后接手） */
const RETRY_DELAYS_MS = [3_000, 5_000, 10_000, 20_000, 30_000, 60_000]
/** SignalR 内置的快速重连：约 1 分钟内试 6 次；离线时立即放弃，等 online 事件 */
const QUICK_RETRY_MS = [0, 2_000, 5_000, 10_000, 20_000, 30_000]
const retryPolicy: IRetryPolicy = {
  nextRetryDelayInMilliseconds(ctx: RetryContext): number | null {
    if (!isOnline()) return null
    return ctx.previousRetryCount < QUICK_RETRY_MS.length ? QUICK_RETRY_MS[ctx.previousRetryCount]! : null
  },
}

/** SignalR 单例：/hubs/chat，Cookie 认证。 */
export function getConnection(): HubConnection {
  if (connection) return connection

  connection = new HubConnectionBuilder()
    .withUrl('/hubs/chat')
    .withAutomaticReconnect(retryPolicy)
    .configureLogging(LogLevel.Warning)
    .build()

  // 15 s 心跳，覆盖 Cloudflare 约 100 s 的空闲超时
  connection.keepAliveIntervalInMilliseconds = 15_000

  connection.onreconnecting(() => { connectionState.value = HubConnectionState.Reconnecting })
  connection.onreconnected(onConnected)
  connection.onclose(() => {
    connectionState.value = HubConnectionState.Disconnected
    if (wanted) void recover()
  })

  for (const bind of hubSubscriptions) bind(connection)
  return connection
}

export function isConnected(): boolean {
  return connection?.state === HubConnectionState.Connected
}

/** 登录后调用；离线时什么都不做，等 online 事件；失败后按退避重试 */
export async function startConnection(): Promise<void> {
  wanted = true
  window.clearTimeout(retryTimer)
  const conn = getConnection()
  if (conn.state !== HubConnectionState.Disconnected) return
  if (!isOnline()) return
  if (starting) return starting
  starting = (async () => {
    connectionState.value = HubConnectionState.Connecting
    try {
      await conn.start()
      void onConnected()
    } catch {
      connectionState.value = HubConnectionState.Disconnected
      await recover()
    } finally {
      starting = null
    }
  })()
  return starting
}

/** 退出登录 / 会话失效时主动断开，不再重连 */
export async function stopConnection(): Promise<void> {
  wanted = false
  reconnectGen++
  window.clearTimeout(retryTimer)
  if (connection && connection.state !== HubConnectionState.Disconnected) await connection.stop()
  connectionState.value = HubConnectionState.Disconnected
}

/**
 * 连接失败 / 断开后先查清原因再决定：
 * 离线 → 等 online 事件；登录态丢失 → 交给会话处理（Access 重新验证或回登录页）；
 * 其余（服务器重启、隧道抖动）→ 退避重试。
 */
async function recover(): Promise<void> {
  if (!wanted) return
  const { probe } = await fetchMe()
  if (!wanted) return
  if (probe === 'unauthorized' || probe === 'not-member' || probe === 'access-invalid') {
    wanted = false
    handleAuthLoss('unauthorized')
    return
  }
  if (probe === 'access-expired') {
    if (reauthenticate()) {
      wanted = false
      return
    }
    // 60 秒冷却期内不重复跳转：按退避继续重试，冷却过后下一次探测会再去重新验证
  }
  if (probe === 'offline') return
  const delay = RETRY_DELAYS_MS[Math.min(retryAttempt++, RETRY_DELAYS_MS.length - 1)]!
  window.clearTimeout(retryTimer)
  retryTimer = window.setTimeout(() => void startConnection(), delay)
}

async function onConnected(): Promise<void> {
  const gen = ++reconnectGen
  connectionState.value = HubConnectionState.Connected
  retryAttempt = 0
  for (const hook of [...reconnectHooks].sort((a, b) => a.order - b.order)) {
    // 等上一个回调的时候又连上了一次（新的一轮会从头跑），或者已经主动断开：这一轮到此为止
    if (gen !== reconnectGen) return
    if (!reconnectHooks.has(hook)) continue
    try {
      await hook.handler()
    } catch (error) {
      console.warn('SignalR reconnect hook failed', hook.order, error)
    }
  }
}

if (typeof window !== 'undefined') {
  onNetworkRestored(() => void startConnection())
  // 手机切回前台：后台时连接常被系统掐掉，立刻重连而不是等退避计时器
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible' && wanted) void startConnection()
  })
}

export interface RecallPage { items: MessageDeletedEvent[]; nextId: string | null }
interface SyncResult { messages: Record<string, MessageDto[]>; needFullReload: string[]; recalls?: RecallPage }

export function sync(lastSeqs: Record<string, number>): Promise<SyncResult> {
  return getConnection().invoke<SyncResult>('Sync', lastSeqs)
}

export interface SendMessageDto {
  conversationId: string
  clientMessageId: string
  type: MessageDto['type']
  body?: string | null
  attachments?: { blobId: string; kind: MessageDto['attachments'][number]['kind']; meta: string | null }[]
}

/** 发送并返回服务器确认的消息（幂等：同一 clientMessageId 重发返回同一条） */
export async function sendMessage(dto: SendMessageDto): Promise<MessageDto> {
  return await getConnection().invoke<MessageDto>('SendMessage', dto)
}

export async function react(messageId: string, emoji: string): Promise<ReactionsEvent> {
  return await getConnection().invoke<ReactionsEvent>('React', messageId, emoji)
}

/** 返回是否已送达服务器；没连上时返回 false，由调用方稍后补发 */
export async function markRead(conversationId: string, seq: number): Promise<boolean> {
  if (!isConnected()) return false
  try {
    await getConnection().invoke('MarkRead', conversationId, seq)
    return true
  } catch {
    return false
  }
}

export async function notifyTyping(conversationId: string): Promise<void> {
  if (isConnected()) await getConnection().send('Typing', conversationId)
}

export { notifyTyping as sendTyping }

export async function reportScreenReception(callId: string, participantId: string, trackName: string): Promise<void> {
  if (isConnected()) await getConnection().send('ReportScreenReception', callId, participantId, trackName)
}
