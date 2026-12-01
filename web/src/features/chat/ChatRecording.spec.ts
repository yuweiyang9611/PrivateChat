import { createApp, h, nextTick, ref } from 'vue'
import { createMemoryHistory, createRouter, RouterView } from 'vue-router'
import { expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import ChatPage from './ChatPage.vue'

const voice = vi.hoisted(() => ({
  sent: vi.fn(), cancel: vi.fn(), start: vi.fn<() => Promise<void>>(),
  stop: vi.fn<() => Promise<{ file: File; duration: number }>>(), onMax: () => {},
}))
vi.mock('@/stores/messages', () => ({ useMessagesStore: () => ({ load: async () => {}, read: async () => {}, sendVoice: voice.sent }) }))
vi.mock('@/stores/conversations', () => ({ useConversationsStore: () => ({ byId: () => undefined }) }))
vi.mock('@/stores/calls', () => ({ useCallsStore: () => ({ ongoingIn: () => null }) }))
vi.mock('@/stores/family', () => ({ useFamilyStore: () => ({ titleOf: () => '' }) }))
vi.mock('@/stores/ui', () => ({ useUiStore: () => ({ elderMode: false }) }))
vi.mock('@/realtime/connection', () => ({ typing: { value: {} }, notifyTyping: vi.fn() }))
vi.mock('./MessageList.vue', () => ({ default: { render: () => h('div') } }))
vi.mock('@/upload/recorder', () => ({
  RecorderUnavailableError: Error,
  VoiceRecorder: class {
    seconds = ref(0); level = ref(0)
    constructor(_max: number, onMax: () => void) { voice.onMax = onMax }
    start = voice.start; stop = voice.stop; cancel = voice.cancel
  },
}))

it.each(['permission', 'recording', 'stopping'] as const)('切换聊天时取消语音，包括 %s 阶段', async phase => {
  vi.clearAllMocks()
  let grant!: () => void
  let finish!: () => void
  const recording = { file: new File(['audio'], 'test.webm'), duration: 2 }
  voice.start.mockImplementation(() => phase === 'permission' ? new Promise<void>(r => { grant = r }) : Promise.resolve())
  voice.stop.mockImplementation(() => phase === 'stopping' ? new Promise(r => { finish = () => r(recording) }) : Promise.resolve(recording))
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/messages/:id', component: ChatPage, props: true },
    { path: '/:pathMatch(.*)*', component: { render: () => null } },
  ] })
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(() => h(RouterView)).use(router).use(i18n)
  app.component('ElButton', { render: () => h('button') })
  app.component('ElInput', { render: () => h('textarea') })
  app.component('ElIcon', { render: () => h('span') })
  try {
    await router.push('/messages/first')
    app.mount(root)
    root.querySelector<HTMLElement>('[data-testid="record-start"]')!.click()
    await nextTick()
    if (phase === 'stopping') {
      await vi.waitFor(() => expect(root.querySelector<HTMLButtonElement>('[data-testid="record-send"]')?.disabled).toBe(false))
      root.querySelector<HTMLElement>('[data-testid="record-send"]')!.click()
      expect(voice.stop).toHaveBeenCalledOnce()
    }
    await router.push('/messages/second')
    await nextTick()
    if (phase === 'permission') grant()
    if (phase === 'stopping') finish()
    voice.onMax()
    await nextTick()
    expect(root.querySelector('[data-testid="record-start"]')).toBeTruthy()
    expect(voice.cancel).toHaveBeenCalled()
    expect(voice.sent).not.toHaveBeenCalled()
  } finally { app.unmount(); root.remove() }
})
