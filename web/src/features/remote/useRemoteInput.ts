import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch, type Ref } from 'vue'
import type { components } from '@/api/schema'
import type { LinkState, RemoteClient } from './RemoteClient'
import {
  DesktopKind, encode, Features, MAX_TEXT_BYTES, modifiersOf, normalizePoint, scanCodeOf, SpecialKey,
  utf8Length, WheelAccumulator, type DesktopState,
} from './protocol'

type InputSession = Pick<components['schemas']['RemoteSessionDto'], 'state' | 'mode'>

interface RemoteInputOptions {
  canvas: Readonly<Ref<HTMLCanvasElement | undefined>>
  stage: Readonly<Ref<HTMLDivElement | undefined>>
  textInput: Readonly<Ref<{ focus(): void } | undefined>>
  session: Readonly<Ref<InputSession | undefined>>
  replaced: Readonly<Ref<boolean>>
  secureDesktop: Readonly<Ref<boolean>>
  features: Readonly<Ref<number>>
  link: Readonly<Ref<LinkState>>
  getClient(): Pick<RemoteClient, 'send' | 'resumeAudio'> | null
  notify(type: 'warning' | 'success', messageKey: string): void
}

/** [PointerEvent.buttons 的位, 协议里的键]：左 1、右 2、中 4、后退 8、前进 16 */
const BUTTON_BITS: ReadonlyArray<readonly [number, number]> = [[1, 0], [4, 1], [2, 2], [8, 3], [16, 4]]
const MODIFIER_CODES = new Set(['ShiftLeft', 'ShiftRight', 'ControlLeft', 'ControlRight', 'AltLeft', 'AltRight', 'MetaLeft', 'MetaRight', 'CapsLock'])

export function useRemoteInput(options: RemoteInputOptions) {
  const { canvas, stage, textInput, session, replaced, secureDesktop, features, link, getClient, notify } = options
  /** 对方电脑现在在哪种界面上、为什么停了（对方装成系统服务后才有；老版本被控端一直是 null） */
  const desktop = ref<DesktopState | null>(null)
  const seenEpoch = ref<number | null>(null)
  const textOpen = ref(false)
  const textValue = ref('')
  const isMac = /Mac|iPhone|iPad/.test(navigator.platform)
  const onSecureScreen = computed(() => desktop.value !== null && desktop.value.kind !== DesktopKind.Normal)
  const freshFrameSeen = computed(() => desktop.value !== null && desktop.value.fresh && seenEpoch.value === desktop.value.epoch)
  const canOperate = computed(() => session.value?.mode === 'Control' && session.value.state === 'Active'
    && !replaced.value && !secureDesktop.value && (desktop.value?.operate ?? true)
    && (!onSecureScreen.value || (desktop.value?.see === true && freshFrameSeen.value)))
  // 对方声明了桌面状态时，Ctrl+Alt+Del 在普通桌面同样要等新画面的回执。
  const canSas = computed(() => canOperate.value && (features.value & Features.SecureAttention) !== 0
    && (desktop.value === null || freshFrameSeen.value))

  function resetDesktop(): void {
    desktop.value = null
    seenEpoch.value = null
    clearPendingInput()
  }

  function updateDesktop(next: DesktopState): void {
    const changed = desktop.value?.epoch !== next.epoch
    if (changed || !next.see || !next.fresh) seenEpoch.value = null
    desktop.value = next
    if (changed || !next.operate) cancelInput()
  }

  function desktopSeen(epoch: number): void {
    if (desktop.value?.epoch === epoch) seenEpoch.value = epoch
  }

  function cancelInput(): void {
    clearPendingInput()
    textOpen.value = false
    textValue.value = ''
  }

  function receiveClipboard(text: string): void {
    if (!canOperate.value || onSecureScreen.value) return
    navigator.clipboard?.writeText(text).then(() => notify('success', 'remote.viewer.clipboardIn'), () => undefined)
  }

  function special(command: string): void {
    if (!canOperate.value || (command === 'ctrlAltDel' && !canSas.value)) return
    const id = { ctrlAltDel: SpecialKey.CtrlAltDel, win: SpecialKey.Win, taskManager: SpecialKey.TaskManager, altTab: SpecialKey.AltTab, printScreen: SpecialKey.PrintScreen }[command]
    if (id) getClient()?.send(encode.specialKey(id))
    stage.value?.focus()
  }

  function sendText(e?: Event): void {
    if (!canOperate.value || (e as KeyboardEvent | undefined)?.isComposing) return
    if (textValue.value) {
      if (utf8Length(textValue.value) > MAX_TEXT_BYTES) notify('warning', 'remote.viewer.textTruncated')
      getClient()?.send(encode.text(textValue.value))
    }
    textValue.value = ''
  }

  // ---- 鼠标 / 触摸 ----

  const wheel = new WheelAccumulator()
  let pendingMove: { x: number; y: number } | null = null
  let moveFrame = 0
  /** 已经发给对方"按下"的鼠标键（协议编号）；按 PointerEvent.buttons 的位图同步，同时按住两个键也不会漏掉松开 */
  const sentButtons = new Set<number>()

  function point(e: { clientX: number; clientY: number }): { x: number; y: number } | null {
    const c = canvas.value
    if (!c) return null
    return normalizePoint(e.clientX, e.clientY, c.getBoundingClientRect(), c.width, c.height)
  }

  function flushMove(): void {
    if (moveFrame) cancelAnimationFrame(moveFrame)
    moveFrame = 0
    if (pendingMove && canOperate.value) getClient()?.send(encode.mouseMove(pendingMove.x, pendingMove.y), true)
    pendingMove = null
  }

  /** 按 e.buttons 发按下 / 松开；allowPress=false 时只松开（指针在黑边上不新按下任何键） */
  function syncButtons(buttons: number, allowPress: boolean): void {
    for (const [bit, button] of BUTTON_BITS) {
      const pressed = (buttons & bit) !== 0
      if (pressed && allowPress && !sentButtons.has(button)) {
        sentButtons.add(button)
        getClient()?.send(encode.mouseButton(button, true))
      } else if (!pressed && sentButtons.has(button)) {
        sentButtons.delete(button)
        getClient()?.send(encode.mouseButton(button, false))
      }
    }
  }

  function onPointerMove(e: PointerEvent): void {
    if (!canOperate.value) return
    const p = point(e)
    if (p) {
      pendingMove = p
      moveFrame ||= requestAnimationFrame(flushMove)
    }
    // 按住一个键时再按 / 松另一个键，浏览器只发 pointermove
    if (sentButtons.size || e.buttons) {
      if (p) flushMove()
      syncButtons(e.buttons, !!p)
    }
  }

  function onPointerDown(e: PointerEvent): void {
    getClient()?.resumeAudio()
    if (!canOperate.value) return
    e.preventDefault()
    stage.value?.focus()
    const p = point(e)
    // 点在画面外的黑边上：不在对方电脑上点击（否则会点在对方鼠标上一次停留的地方）
    if (!p && !sentButtons.size) return
    canvas.value?.setPointerCapture(e.pointerId)
    if (p) pendingMove = p
    flushMove()
    syncButtons(e.buttons, !!p)
  }

  function onPointerUp(e: PointerEvent): void {
    if (!canOperate.value) return
    // 鼠标侧键（后退 / 前进）在松开时会让浏览器后退，拦下来：它是发给对方电脑的
    e.preventDefault()
    const p = point(e)
    if (p) pendingMove = p
    flushMove()
    syncButtons(e.type === 'pointercancel' ? 0 : e.buttons, false)
  }

  function onMouseUp(e: MouseEvent): void {
    if (e.button === 3 || e.button === 4) e.preventDefault()
  }

  function onWheel(e: WheelEvent): void {
    if (!canOperate.value) return
    e.preventDefault()
    const r = wheel.push(e)
    if (r) getClient()?.send(encode.wheel(r.dx, r.dy))
  }

  // ---- 键盘 ----

  /** Mac 上的 ⌘ 当 Ctrl 发（⌘C / ⌘V 在对方 Windows 上就是复制粘贴） */
  function scanOf(e: KeyboardEvent): number | undefined {
    if (isMac && e.code === 'MetaLeft') return scanCodeOf('ControlLeft')
    if (isMac && e.code === 'MetaRight') return scanCodeOf('ControlRight')
    return scanCodeOf(e.code)
  }

  /** Mac 上按住 ⌘ 时松开的键浏览器不发 keyup：按下后立刻补一个松开，不然这个键在对方电脑上一直按着 */
  function tapsOnly(e: KeyboardEvent): boolean {
    return isMac && e.metaKey && !MODIFIER_CODES.has(e.code)
  }

  let pendingPaste: number | null = null
  let pasteTimer: number | undefined

  function onKeyDown(e: KeyboardEvent): void {
    getClient()?.resumeAudio()
    if (!canOperate.value || e.isComposing) return
    const scan = scanOf(e)
    if (scan === undefined) return
    if (onSecureScreen.value && isPasteShortcut(e)) {
      e.preventDefault()
      if (!e.repeat) notify('warning', 'remote.viewer.securePaste')
      return
    }
    // Ctrl+V：先让浏览器触发 paste 事件，把本机剪贴板的文字发过去，再发按键
    if ((e.ctrlKey || e.metaKey) && e.code === 'KeyV' && !e.repeat) {
      pendingPaste = scan
      window.clearTimeout(pasteTimer)
      pasteTimer = window.setTimeout(flushPaste, 150)
      return
    }
    e.preventDefault()
    getClient()?.send(encode.key(scan, true, modifiersOf(e)))
    if (tapsOnly(e)) getClient()?.send(encode.key(scan, false, modifiersOf(e)))
  }

  function onKeyUp(e: KeyboardEvent): void {
    if (!canOperate.value) return
    const scan = scanOf(e)
    if (scan === undefined) return
    if (pendingPaste === scan) flushPaste()
    e.preventDefault()
    getClient()?.send(encode.key(scan, false, modifiersOf(e)))
  }

  function isPasteShortcut(e: KeyboardEvent): boolean {
    return ((e.ctrlKey || e.metaKey) && e.code === 'KeyV') || (e.shiftKey && e.code === 'Insert')
  }

  function onPaste(e: ClipboardEvent): void {
    const client = getClient()
    if (!client || document.activeElement !== stage.value) return
    if (onSecureScreen.value) {
      e.preventDefault()
      if (canOperate.value) notify('warning', 'remote.viewer.securePaste')
      return
    }
    if (!canOperate.value) return
    e.preventDefault()
    const text = e.clipboardData?.getData('text/plain')
    if (text) {
      if (utf8Length(text) > MAX_TEXT_BYTES) notify('warning', 'remote.viewer.textTruncated')
      client.send(encode.clipboard(text))
    }
    flushPaste()
  }

  function flushPaste(): void {
    window.clearTimeout(pasteTimer)
    if (pendingPaste === null || !canOperate.value) return
    getClient()?.send(encode.key(pendingPaste, true, 2))
    if (isMac) getClient()?.send(encode.key(pendingPaste, false, 2))
    pendingPaste = null
  }

  function clearPendingInput(): void {
    if (moveFrame) cancelAnimationFrame(moveFrame)
    moveFrame = 0
    pendingMove = null
    window.clearTimeout(pasteTimer)
    pendingPaste = null
    sentButtons.clear()
  }

  /** 失焦、切到后台：松开所有键和鼠标键（不然对方电脑上会卡着一个 Ctrl） */
  function releaseAll(): void {
    clearPendingInput()
    if (canOperate.value) getClient()?.send(encode.releaseAll())
  }

  // 换界面、断开连接或收起输入框时，清掉尚未发送的文字。
  watch(() => [desktop.value?.kind ?? -1, desktop.value === null, replaced.value, session.value?.state] as const, (now, before) => {
    if (now.some((v, i) => v !== before[i])) textValue.value = ''
  })
  watch(link, (now) => { if (now !== 'streaming') textValue.value = '' })
  watch(textOpen, (open) => {
    if (open) void nextTick(() => textInput.value?.focus())
    else {
      textValue.value = ''
      stage.value?.focus()
    }
  })

  onMounted(() => {
    document.addEventListener('paste', onPaste)
    document.addEventListener('visibilitychange', releaseAll)
    window.addEventListener('blur', releaseAll)
  })
  onBeforeUnmount(() => {
    document.removeEventListener('paste', onPaste)
    document.removeEventListener('visibilitychange', releaseAll)
    window.removeEventListener('blur', releaseAll)
    clearPendingInput()
  })

  return {
    desktop, canOperate, canSas, maskText: onSecureScreen, textOpen, textValue,
    resetDesktop, updateDesktop, desktopSeen, cancelInput, clearPendingInput, releaseAll, receiveClipboard,
    special, sendText, onPointerMove, onPointerDown, onPointerUp, onMouseUp, onWheel, onKeyDown, onKeyUp,
  }
}
