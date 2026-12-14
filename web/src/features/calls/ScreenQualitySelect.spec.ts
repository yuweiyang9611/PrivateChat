import { afterEach, describe, expect, it, vi } from 'vitest'
import { createApp, nextTick, reactive, type App } from 'vue'
import { i18n } from '@/i18n'
import type { ScreenQuality } from './rtc/screenQuality'
import ScreenQualitySelect from './ScreenQualitySelect.vue'

const calls = reactive({ screenQuality: 'clear' as ScreenQuality, setScreenQuality: vi.fn(async (_q: ScreenQuality) => undefined as void) })
vi.mock('@/stores/calls', () => ({ useCallsStore: () => calls }))

let app: App | undefined
afterEach(() => app?.unmount())

describe('ScreenQualitySelect', () => {
  it('三档可选、显示当前的；选了就交给通话；没换成退回时下拉框也跟着退回', async () => {
    const host = document.createElement('div')
    app = createApp(ScreenQualitySelect)
    app.use(i18n).mount(host)
    const select = host.querySelector('select')!
    expect([...select.options].map((o) => o.value)).toEqual(['weak', 'smooth', 'clear'])
    expect(select.value).toBe('clear')
    expect(select.getAttribute('aria-label')).toBeTruthy()

    calls.setScreenQuality.mockImplementation(async (q) => {
      calls.screenQuality = q
      await nextTick()
      calls.screenQuality = 'clear'
    })
    select.value = 'weak'
    select.dispatchEvent(new Event('change'))
    expect(calls.setScreenQuality).toHaveBeenCalledWith('weak')
    await nextTick()
    await nextTick()
    expect(select.value).toBe('clear')
  })
})
