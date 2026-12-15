import { createApp, nextTick, ref } from 'vue'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import type { DeviceDto } from '@/stores/remote'
import DevicesPage from './DevicesPage.vue'

const devices = ref<DeviceDto[]>([])
const start = vi.fn(async (deviceId: string, mode: string, pin?: string) => ({ id: `s-${deviceId}-${mode}-${pin ?? ''}` }))
const push = vi.fn(async () => {})
vi.mock('@/stores/remote', () => ({
  useRemoteStore: () => ({ get devices() { return devices.value }, loaded: true, load: vi.fn(), start }),
  unwrap: vi.fn(async () => ({ items: [], nextBefore: null })),
}))
vi.mock('@/stores/family', () => ({ useFamilyStore: () => ({ load: vi.fn(), nameOf: () => '家人' }) }))
vi.mock('@/stores/session', () => ({ useSessionStore: () => ({ user: { id: 'owner', role: 'Member' } }) }))
vi.mock('@/api/client', () => ({ api: { GET: vi.fn() } }))
vi.mock('vue-router', () => ({ useRouter: () => ({ push }) }))

it('按上报的运行方式显示服务标签，在线时只给能管理的按用户运行电脑显示托盘提示', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(DevicesPage).use(i18n).use(ElementPlus)
  const fixture: DeviceDto = {
    id: 'pc', name: '家里的电脑', platform: 'windows', ownerId: 'owner', createdAt: '2026-11-26T00:00:00Z',
    online: true, canManage: true, canControl: true, screens: [], hasPin: false, trusted: false,
    lastSeenAt: null, agentVersion: null, os: null, allowedControllers: [], trustedControllers: [], pinLockedUntil: null, session: null,
  }
  const tag = () => root.querySelector('[data-testid="device-service-mode"]')
  const hint = () => root.querySelector('[data-testid="device-service-switch-hint"]')
  try {
    app.mount(root)
    devices.value = [{ ...fixture, agentMode: 'service', agentFeatures: ['serviceSwitch'] }]
    await nextTick()
    expect(tag()?.textContent).toBe('系统服务')
    expect(hint()).toBeNull()

    devices.value = [{ ...fixture, agentMode: 'user', agentFeatures: [] }]
    await nextTick()
    await vi.waitFor(() => expect(tag()).toBeNull())
    expect(hint()).toBeNull()

    const switchable = { ...fixture, agentMode: 'user', agentFeatures: ['serviceSwitch'] }
    devices.value = [switchable]
    await nextTick()
    expect(hint()?.textContent).toContain('装成系统服务')

    devices.value = [{ ...switchable, canManage: false }]
    await nextTick()
    expect(hint()).toBeNull()

    devices.value = [{ ...switchable, online: false }]
    await nextTick()
    expect(hint()).toBeNull()

    devices.value = [{ ...fixture, agentFeatures: ['serviceSwitch'] }]
    await nextTick()
    expect(tag()).toBeNull()
    expect(hint()).toBeNull()

    // 合并后的功能清单：系统服务报 sas，按用户运行的报 serviceSwitch，别的名字不影响提示
    devices.value = [{ ...fixture, agentMode: 'service', agentFeatures: ['sas'] }]
    await nextTick()
    expect(tag()?.textContent).toBe('系统服务')
    expect(hint()).toBeNull()

    devices.value = [{ ...fixture, agentMode: 'user', agentFeatures: ['sas', 'serviceSwitch', 'later-feature'] }]
    await nextTick()
    await vi.waitFor(() => expect(tag()).toBeNull())
    expect(hint()?.textContent).toContain('装成系统服务')
  } finally {
    app.unmount()
    root.remove()
    devices.value = []
  }
})

it('查看、控制（含免同意）与 PIN 入口均按目标 deviceId 发起会话', async () => {
  start.mockClear()
  push.mockClear()
  const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValue({ value: '123456', action: 'confirm' } as never)
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(DevicesPage).use(i18n).use(ElementPlus)
  const base: DeviceDto = {
    id: 'pc-trusted', name: '免同意电脑', platform: 'windows', ownerId: 'owner', createdAt: '2026-11-26T00:00:00Z',
    online: true, canManage: true, canControl: true, screens: [], hasPin: true, trusted: true,
    lastSeenAt: null, agentVersion: null, os: null, allowedControllers: [], trustedControllers: [], pinLockedUntil: null, session: null,
  }
  try {
    devices.value = [base]
    app.mount(root)
    await nextTick()

    root.querySelector<HTMLButtonElement>('[data-testid="device-view"]')!.click()
    await vi.waitFor(() => expect(push).toHaveBeenCalledTimes(1))
    expect(start).toHaveBeenLastCalledWith('pc-trusted', 'View', undefined)
    await nextTick()

    root.querySelector<HTMLButtonElement>('[data-testid="device-control"]')!.click()
    await vi.waitFor(() => expect(push).toHaveBeenCalledTimes(2))
    expect(start).toHaveBeenLastCalledWith('pc-trusted', 'Control', undefined)
    await nextTick()

    // PIN 入口（在更多菜单里）
    root.querySelector<HTMLButtonElement>('[data-testid="device-more"]')!.click()
    await nextTick()
    const pinItem = document.body.querySelector<HTMLElement>('[data-testid="device-use-pin"]')!
    pinItem.click()
    await vi.waitFor(() => expect(push).toHaveBeenCalledTimes(3))
    expect(start).toHaveBeenLastCalledWith('pc-trusted', 'Control', '123456')
  } finally {
    prompt.mockRestore()
    app.unmount()
    root.remove()
    devices.value = []
  }
})
