import { computed, type ComputedRef } from 'vue'
import { getActivePinia } from 'pinia'
import { router } from '@/router'
import { useCallsStore } from '@/stores/calls'
import { useDriveUploadsStore } from '@/stores/driveUploads'
import { useMessagesStore } from '@/stores/messages'
import { useRemoteStore } from '@/stores/remote'
import { uploadsActive } from '@/upload'
import { recordingActive } from '@/upload/recorder'

/** 整页刷新会打断的事 */
export type BusyReason = 'call' | 'remote' | 'recording' | 'upload'

function inCall(): boolean {
  const calls = useCallsStore()
  // current 覆盖呼出、通话中、重连中（屏幕共享也在通话里）；busy 是还没拿到 current 的发起 / 加入阶段；
  // 来电在响时刷新会把铃声和接听弹窗弄没
  return !!calls.current || calls.busy || !!calls.incoming
}

function inRemote(): boolean {
  const route = router.currentRoute.value
  if (!route.path.startsWith('/remote/')) return false
  const s = useRemoteStore().sessions[String(route.params.id ?? '')]
  // 会话还没拉到（刚打开、正在等对方同意）也算：这时刷新要重新发起
  return !s || !s.endedAt
}

/** 聊天附件还没拿到 blobId：大文件只在内存里，刷新就丢；小文件虽能续传，也会从头算哈希、重新排队 */
function chatUploading(): boolean {
  for (const list of Object.values(useMessagesStore().byConversation)) {
    // 没确认的消息都排在末尾，往前扫到第一条已确认的就停，免得每次把整个会话翻一遍
    for (let i = list.length - 1; i >= 0; i--) {
      const m = list[i]!
      if (m.status !== 'pending' && m.status !== 'failed') break
      if (m.status === 'pending' && m.attachments.length > 0 && !m.attachments[0]!.blobId) return true
    }
  }
  return false
}

/**
 * 现在整页刷新会打断用户的哪些事。网盘按"还没传完"算（含排队、暂停）：队列只在内存里，刷新就全没了，
 * 和离开页面时的提醒用的是同一个口径。
 */
export function busyReasons(): BusyReason[] {
  // 应用挂上 Pinia 之前（启动最早期）谈不上忙
  if (!getActivePinia()) return []
  const reasons: BusyReason[] = []
  if (inCall()) reasons.push('call')
  if (inRemote()) reasons.push('remote')
  if (recordingActive.value) reasons.push('recording')
  // uploadsActive 兜住朋友圈、相册这些进度只在组件里的上传
  if (useDriveUploadsStore().unfinished > 0 || chatUploading() || uploadsActive.value) reasons.push('upload')
  return reasons
}

export function isPageBusy(): boolean {
  return busyReasons().length > 0
}

/** 响应式版本：每次新建，避免跨 Pinia 实例缓存到旧 store */
export function usePageBusy(): ComputedRef<boolean> {
  return computed(isPageBusy)
}
