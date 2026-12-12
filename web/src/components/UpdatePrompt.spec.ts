// 更新提示：有新版本才出现；通话 / 远程 / 录音 / 上传时藏起来，忙完再出现
import { createApp, h, nextTick, ref } from 'vue'
import { beforeEach, expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'

const ctl = vi.hoisted(() => ({
  needRefresh: null as unknown as { value: boolean },
  busy: null as unknown as { value: boolean },
  applyUpdate: vi.fn(async () => true),
}))

vi.mock('@/pwa/update', () => ({
  get needRefresh() { return ctl.needRefresh },
  applyUpdate: ctl.applyUpdate,
}))
vi.mock('@/pwa/busy', async () => {
  const { computed } = await import('vue')
  return { usePageBusy: () => computed(() => ctl.busy.value) }
})

import UpdatePrompt from './UpdatePrompt.vue'

beforeEach(() => {
  ctl.needRefresh = ref(false)
  ctl.busy = ref(false)
  ctl.applyUpdate.mockReset()
  ctl.applyUpdate.mockResolvedValue(true)
})

function mount() {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(UpdatePrompt).use(i18n)
  app.component('ElButton', {
    props: ['loading'],
    emits: ['click'],
    setup(props: { loading?: boolean }, { emit, slots }: { emit: (e: 'click') => void; slots: { default?: () => unknown } }) {
      return () => h('button', { 'data-loading': String(!!props.loading), onClick: () => emit('click') }, slots.default?.() as never)
    },
  })
  app.mount(root)
  return {
    prompt: () => root.querySelector('[data-testid="update-prompt"]'),
    button: () => root.querySelector<HTMLButtonElement>('[data-testid="update-prompt"] button'),
    unmount: () => { app.unmount(); root.remove() },
  }
}

it('没有新版本：不出现；有了就出现', async () => {
  const w = mount()
  try {
    expect(w.prompt()).toBeNull()
    ctl.needRefresh.value = true
    await nextTick()
    expect(w.prompt()).not.toBeNull()
  } finally { w.unmount() }
})

it('正忙时藏起来，忙完再出现', async () => {
  ctl.needRefresh.value = true
  ctl.busy.value = true
  const w = mount()
  try {
    expect(w.prompt()).toBeNull()
    ctl.busy.value = false
    await nextTick()
    expect(w.prompt()).not.toBeNull()
    ctl.busy.value = true
    await nextTick()
    // transition 离场在 jsdom 里不一定立刻移除节点：等它走完
    await vi.waitFor(() => expect(w.prompt()).toBeNull())
  } finally { w.unmount() }
})

it('点"立即更新"：调用 applyUpdate；没刷新成就让按钮恢复', async () => {
  ctl.needRefresh.value = true
  ctl.applyUpdate.mockResolvedValueOnce(false)
  const w = mount()
  try {
    w.button()!.click()
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()
    await vi.waitFor(() => expect(w.button()!.dataset.loading).toBe('false'))
  } finally { w.unmount() }
})
