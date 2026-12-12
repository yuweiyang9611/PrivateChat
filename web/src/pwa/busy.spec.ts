// "现在整页刷新会不会打断用户"：各个 store 用可控的假对象，只看判断本身
import { nextTick, reactive, ref } from 'vue'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const fake = vi.hoisted(() => ({
  calls: null as unknown as { current: unknown; busy: boolean; incoming: unknown },
  remote: null as unknown as { sessions: Record<string, { endedAt?: string | null }> },
  uploads: null as unknown as { unfinished: number },
  messages: null as unknown as { byConversation: Record<string, unknown[]> },
  route: null as unknown as { value: { path: string; params: Record<string, string> } },
  recording: null as unknown as { value: boolean },
  uploading: null as unknown as { value: boolean },
}))

vi.mock('@/stores/calls', () => ({ useCallsStore: () => fake.calls }))
vi.mock('@/stores/remote', () => ({ useRemoteStore: () => fake.remote }))
vi.mock('@/stores/driveUploads', () => ({ useDriveUploadsStore: () => fake.uploads }))
vi.mock('@/stores/messages', () => ({ useMessagesStore: () => fake.messages }))
vi.mock('@/router', () => ({ router: { get currentRoute() { return fake.route } } }))
vi.mock('@/upload', () => ({ get uploadsActive() { return fake.uploading } }))
vi.mock('@/upload/recorder', () => ({ get recordingActive() { return fake.recording } }))

import { busyReasons, isPageBusy, usePageBusy } from './busy'

function msg(status: string, attachment?: { blobId?: string }) {
  return { status, attachments: attachment ? [attachment] : [] }
}

beforeEach(() => {
  setActivePinia(createPinia())
  fake.calls = reactive({ current: null, busy: false, incoming: null })
  fake.remote = reactive({ sessions: {} })
  fake.uploads = reactive({ unfinished: 0 })
  fake.messages = reactive({ byConversation: {} })
  fake.route = ref({ path: '/messages', params: {} })
  fake.recording = ref(false)
  fake.uploading = ref(false)
})

describe('busyReasons', () => {
  it('什么都没在做：不忙', () => {
    expect(busyReasons()).toEqual([])
    expect(isPageBusy()).toBe(false)
  })

  it('朋友圈、相册这类进度只在组件里的上传：靠上传总数算忙', () => {
    fake.uploading.value = true
    expect(busyReasons()).toEqual(['upload'])
    fake.uploading.value = false
    expect(isPageBusy()).toBe(false)
  })

  it('Pinia 还没挂上（启动最早期）：不忙，也不报错', () => {
    setActivePinia(undefined)
    expect(busyReasons()).toEqual([])
  })

  it.each([
    ['通话中 / 呼出 / 重连', () => { fake.calls.current = { callId: 'c1', phase: 'outgoing' } }],
    ['正在发起或加入', () => { fake.calls.busy = true }],
    ['来电正在响', () => { fake.calls.incoming = { id: 'c2' } }],
  ])('%s：算通话', (_name, setup) => {
    setup()
    expect(busyReasons()).toEqual(['call'])
  })

  it('远程协助页面：会话没结束或还没拉到算忙，结束了不算；离开远程页面也不算', () => {
    fake.route.value = { path: '/remote/s1', params: { id: 's1' } }
    expect(busyReasons()).toEqual(['remote'])
    fake.remote.sessions.s1 = { endedAt: null }
    expect(busyReasons()).toEqual(['remote'])
    fake.remote.sessions.s1 = { endedAt: '2026-12-12T00:00:00Z' }
    expect(busyReasons()).toEqual([])
    fake.remote.sessions.s1 = { endedAt: null }
    fake.route.value = { path: '/devices', params: {} }
    expect(busyReasons()).toEqual([])
  })

  it('正在录语音', () => {
    fake.recording.value = true
    expect(busyReasons()).toEqual(['recording'])
  })

  it('网盘还有没传完的', () => {
    fake.uploads.unfinished = 1
    expect(busyReasons()).toEqual(['upload'])
  })

  it('聊天附件还没传完算忙；已拿到 blobId、文字消息、失败的不算', () => {
    fake.messages.byConversation = { a: [msg('sent'), msg('pending'), msg('pending', { blobId: 'b1' }), msg('failed', {})] }
    expect(busyReasons()).toEqual([])
    fake.messages.byConversation = { a: [msg('sent'), msg('pending', {}), msg('pending')] }
    expect(busyReasons()).toEqual(['upload'])
  })

  it('只扫末尾没确认的：已确认消息之前的旧数据不看', () => {
    // 正常不会出现，用来确认往前扫到已确认消息就停
    fake.messages.byConversation = { a: [msg('pending', {}), msg('sent')] }
    expect(busyReasons()).toEqual([])
  })

  it('几件事同时进行：都列出来', () => {
    fake.calls.current = { callId: 'c1' }
    fake.recording.value = true
    fake.uploads.unfinished = 2
    expect(busyReasons()).toEqual(['call', 'recording', 'upload'])
  })
})

describe('usePageBusy', () => {
  it('跟着状态变化', async () => {
    const busy = usePageBusy()
    expect(busy.value).toBe(false)
    fake.calls.current = { callId: 'c1' }
    await nextTick()
    expect(busy.value).toBe(true)
    fake.calls.current = null
    await nextTick()
    expect(busy.value).toBe(false)
  })
})
