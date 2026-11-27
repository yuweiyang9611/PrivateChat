import { createApp } from 'vue'
import ElementPlus, { ElMessage } from 'element-plus'
import { expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import AddDeviceDialog from './AddDeviceDialog.vue'

const setupCode = 'PCA1.test'
const copyInstructions = '请选中网页上的配置串，手动复制，再粘贴到程序里，替换原来的内容。'
vi.mock('@/api/client', () => ({
  api: { GET: async () => ({
    response: new Response(),
    data: { setupCode, downloadUrl: '/downloads/PrivateChat.Agent.exe' },
  }) },
}))
vi.mock('@/stores/family', () => ({ useFamilyStore: () => ({ members: [], load: vi.fn() }) }))
vi.mock('@/stores/session', () => ({ useSessionStore: () => ({ user: null }) }))

async function withDialog(check: (dialog: HTMLElement) => void | Promise<void>) {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(AddDeviceDialog, { modelValue: true }).use(i18n).use(ElementPlus)
  try {
    app.mount(root)
    await vi.waitFor(() => expect(document.querySelector('[download]')).not.toBeNull())
    await check(document.querySelector<HTMLElement>('[role="dialog"]')!)
  } finally {
    app.unmount()
    root.remove()
  }
}

it('提示配置串未填时手动复制，有推荐按钮时还须在安装窗口确认', async () => {
  await withDialog((dialog) => {
    expect(dialog.textContent).toContain('如果配置串没自动填好，就点下面的「复制」，再粘贴到程序里。')
    expect(dialog.textContent).toContain('要是看到「装成系统服务（推荐）」')
    expect(dialog.textContent).toContain('核对服务器和发起安装的账户，再点「安装」')
    expect(dialog.textContent).toContain('没看到这个按钮，就点「下一步」。')
    const details = dialog.querySelector('details')!
    expect(details.open).toBe(false)
    expect(details.querySelector('summary')?.textContent).toBe('可能会看到这些提示')
    const prompts = [...details.querySelectorAll('li')].map((item) => item.textContent)
    expect(prompts).toHaveLength(4)
    expect(prompts[0]).toContain('「保留」→「仍然保留」')
    expect(prompts[1]).toContain('「更多信息」→「仍要运行」')
    expect(prompts[2]).toMatch(/^点了「装成系统服务（推荐）」后，如果 Windows 问/)
    expect(prompts[2]).toContain('没有密码就点「否」，程序会改成只在这个账户里运行')
    expect(prompts[3]).toContain('「智能应用控制已阻止…」')
  })
})

it.each([false, true])('下载点击会尝试复制，并保留链接的默认动作（剪贴板拒绝：%s）', async (rejects) => {
  const writeText = rejects
    ? vi.fn().mockRejectedValue(new Error('剪贴板不可用'))
    : vi.fn().mockResolvedValue(undefined)
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } })
  try {
    await withDialog(async (dialog) => {
      const download = dialog.querySelector<HTMLAnchorElement>('a[download]')!
      const defaultPrevented = vi.fn()
      download.addEventListener('click', (event) => {
        defaultPrevented(event.defaultPrevented)
        event.preventDefault() // 不让测试页面导航。
      }, { once: true })
      download.click()
      expect(download.getAttribute('href')).toBe('/downloads/PrivateChat.Agent.exe')
      expect(writeText).toHaveBeenCalledExactlyOnceWith(setupCode)
      expect(defaultPrevented).toHaveBeenCalledWith(false)
      if (rejects)
        await vi.waitFor(() => expect(dialog.querySelector('[role="status"]')?.textContent).toBe(copyInstructions))
      else expect(dialog.textContent).not.toContain(copyInstructions)
    })
  } finally {
    if (original) Object.defineProperty(navigator, 'clipboard', original)
    else Reflect.deleteProperty(navigator, 'clipboard')
  }
})

it('手动复制失败时提示自己复制和替换，不显示配置串', async () => {
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: undefined })
  const warning = vi.spyOn(ElMessage, 'warning').mockImplementation(() => ({ close: vi.fn() }))
  try {
    await withDialog((dialog) => {
      const copy = [...dialog.querySelectorAll('button')].find((button) => button.textContent?.trim() === '复制')!
      copy.click()
      expect(warning).toHaveBeenCalledExactlyOnceWith(copyInstructions)
    })
  } finally {
    warning.mockRestore()
    if (original) Object.defineProperty(navigator, 'clipboard', original)
    else Reflect.deleteProperty(navigator, 'clipboard')
  }
})
