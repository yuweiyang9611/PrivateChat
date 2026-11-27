import { createApp, defineComponent, h, nextTick, ref } from 'vue'
import ElementPlus from 'element-plus'
import { expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import type { DeviceDto } from '@/stores/remote'
import DeviceSettingsDialog from './DeviceSettingsDialog.vue'

const update = vi.fn(async (_id: string, _request: object) => {})
vi.mock('@/stores/remote', () => ({ useRemoteStore: () => ({ update }) }))
vi.mock('@/stores/family', () => ({
  useFamilyStore: () => ({ members: [], byId: vi.fn(), load: vi.fn() }),
}))

it('服务模式报了本机上限才显示档位，禁用更高的选项，只发送改了的档位', async () => {
  const device = ref<DeviceDto>({
    id: 'pc', name: '家里的电脑', platform: 'windows', ownerId: 'owner', createdAt: '2026-11-26T00:00:00Z',
    online: true, canManage: true, canControl: true, screens: [], hasPin: false, trusted: false,
    lastSeenAt: null, agentVersion: null, os: null, allowedControllers: [], trustedControllers: [], pinLockedUntil: null, session: null,
    agentMode: 'service', serviceMode: true,
  })
  const open = ref(true)
  const Host = defineComponent({
    setup: () => () => h(DeviceSettingsDialog, {
      modelValue: open.value,
      'onUpdate:modelValue': (value: boolean) => { open.value = value },
      device: device.value,
    }),
  })
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(Host).use(i18n).use(ElementPlus)
  const section = () => document.querySelector('[data-testid="device-secure-settings"]')
  const option = (value: string) => section()?.querySelector<HTMLInputElement>(`input[value="${value}"]`)
  const save = () => document.querySelector<HTMLButtonElement>('[data-testid="save-device"]')!.click()
  try {
    app.mount(root)
    await nextTick()
    expect(document.querySelector('[data-testid="device-run-mode"]')?.textContent).toBe('系统服务')
    expect(section()).toBeNull()
    save()
    await nextTick()
    expect(update.mock.calls[0]?.[1]).not.toHaveProperty('secureDesktopLevel')

    device.value = { ...device.value, secureCeiling: 'UacWhenAsked' }
    open.value = true
    await nextTick()
    expect(section()?.textContent).toContain('跟那台电脑的设置（现在：只在电脑前的人同意时）')
    expect(option('Follow')?.checked).toBe(true)
    expect(option('None')?.disabled).toBe(false)
    expect(option('UacWhenAsked')?.disabled).toBe(false)
    expect(option('UacAlways')?.disabled).toBe(true)
    expect(option('LockScreen')?.disabled).toBe(true)
    save()
    await nextTick()
    expect(update).toHaveBeenCalledTimes(2)
    expect(update.mock.lastCall![1]).not.toHaveProperty('secureDesktopLevel')
    open.value = true
    await nextTick()
    option('None')!.click()
    await nextTick()
    save()
    expect(update).toHaveBeenLastCalledWith('pc', expect.objectContaining({ secureDesktopLevel: 'None' }))
    await nextTick()

    for (const ceiling of ['UacAlways', 'LockScreen'] as const) {
      device.value = { ...device.value, secureCeiling: ceiling }
      open.value = true
      await nextTick()
      expect(option('Follow')?.closest('label')?.textContent).toContain(i18n.global.t('remote.secureLevel.UacAlways'))
      expect(section()?.textContent).not.toContain(i18n.global.t('remote.secureCeilingHint'))
      expect(option('LockScreen')?.disabled).toBe(true)
    }
    device.value = { ...device.value, agentMode: 'user', serviceMode: false }
    open.value = true
    await nextTick()
    expect(document.querySelector('[data-testid="device-run-mode"]')?.textContent).toBe('只在一个 Windows 账户里运行')
    expect(section()).toBeNull()
  } finally {
    app.unmount()
    root.remove()
  }
})
