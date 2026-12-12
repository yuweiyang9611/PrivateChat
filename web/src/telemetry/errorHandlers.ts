import type { App } from 'vue'
import { isChunkLoadError } from '@/pwa/staleChunk'
import { reportClientEvent } from './clientEvents'

/**
 * 页面报错记成固定代码报上去（clientEvents）：
 * - 只收错误的类名，再加堆栈里第一个属于我们自己打包出来的 js（/assets/ 下）的 文件名:行:列；
 * - 绝不收 message、页面地址、完整堆栈（里面常带用户的内容和地址）。
 * 旧分片打不开（isChunkLoadError）另有 pwa 事件，这里不重复报。
 */

/** 类名只留字母数字（代码形状由服务器白名单卡着），取不到用 Error */
export function errorName(err: unknown): string {
  try {
    let name: unknown
    if (err instanceof Error) name = err.name
    else if (typeof err === 'object' && err !== null) name = (err as { name?: unknown }).name ?? (err as object).constructor?.name
    const clean = typeof name === 'string' ? name.replace(/[^A-Za-z0-9]/g, '').slice(0, 40) : ''
    return clean || 'Error'
  } catch {
    return 'Error'
  }
}

/** /assets/ 下的 .js 文件名:行:列；各浏览器的堆栈格式（V8 的 "at f (url:l:c)"、Firefox / Safari 的 "f@url:l:c"）都认 */
const FRAME = /\/assets\/([A-Za-z0-9._-]{1,57}\.js)(?:\?[^\s):]*)?:(\d{1,7}):(\d{1,7})/

export function firstOwnFrame(stack: unknown): string | null {
  if (typeof stack !== 'string') return null
  for (const line of stack.split('\n').slice(0, 30)) {
    const m = FRAME.exec(line)
    if (m && !m[1].includes('..')) return `${m[1]}:${m[2]}:${m[3]}`
  }
  return null
}

/** js-error 的 detail：类名，有自己的帧就加 @文件名:行:列 */
export function jsErrorDetail(err: unknown): string {
  let frame: string | null = null
  try {
    frame = firstOwnFrame(err instanceof Error || (typeof err === 'object' && err !== null) ? (err as { stack?: unknown }).stack : null)
  } catch {
    // 取不到堆栈就只报类名
  }
  const name = errorName(err)
  return frame ? `${name}@${frame}` : name
}

function reportError(err: unknown): void {
  try {
    if (isChunkLoadError(err)) return
    reportClientEvent('js-error', jsErrorDetail(err))
  } catch {
    // 遥测不能影响页面
  }
}

function reportRejection(reason: unknown): void {
  try {
    if (isChunkLoadError(reason)) return
    reportClientEvent('unhandled-rejection', errorName(reason))
  } catch {
    // 遥测不能影响页面
  }
}

export function installErrorHandlers(app: App): void {
  // 设了 errorHandler 之后 Vue 不再自己打印：记完照原样抛给控制台，出错表现不变
  app.config.errorHandler = (err) => {
    reportError(err)
    console.error(err)
  }
  window.addEventListener('error', (e) => reportError(e.error ?? e))
  window.addEventListener('unhandledrejection', (e) => reportRejection(e.reason))
}
