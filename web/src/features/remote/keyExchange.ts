/**
 * 这个浏览器到服务器的连接用的是哪种密钥交换（后量子迁移第 0 期，docs/DESIGN.md"远程协助遥测"）。
 * 服务器在 Cloudflare 后面时，同源的 /cdn-cgi/trace 会回一段 key=value 文本，其中 kex= 就是这条连接协商出的组，
 * 比如 X25519MLKEM768（后量子混合）、X25519（经典）。不经 Cloudflare 时回的是别的东西（网页、404），就当没量到。
 * 页面是 http 打开的（局域网地址）时没有加密，记成 'none'。
 */

export const PLAINTEXT_KEX = 'none'
const TRACE_PATH = '/cdn-cgi/trace'
const NAME = /^[A-Za-z0-9_-]{1,40}$/
const TIMEOUT_MS = 10_000

/** trace 正文里的 kex=；没有这一行、值不像一个组名时返回 null */
export function parseTraceKex(body: string): string | null {
  for (const raw of body.split('\n')) {
    const line = raw.replace(/\r$/, '')
    if (!line.startsWith('kex=')) continue
    const value = line.slice(4).trim()
    return NAME.test(value) ? value : null
  }
  return null
}

/** 名字里带 ML-KEM（或早期的 Kyber）就是后量子混合 */
export function isPostQuantumKex(kex: string): boolean {
  return /mlkem|kyber/i.test(kex)
}

let measured: string | null = null
let pending: Promise<string | null> | null = null

/** 量一次（整个页面只量一次，量不到下次再试）；出错、超时都是 null。protocol 只是给测试换的 */
export function measureKeyExchange(protocol = location.protocol): Promise<string | null> {
  if (measured !== null) return Promise.resolve(measured)
  if (pending) return pending
  pending = (async () => {
    if (protocol === 'http:') return PLAINTEXT_KEX
    const abort = new AbortController()
    const timer = window.setTimeout(() => abort.abort(), TIMEOUT_MS)
    try {
      const res = await fetch(TRACE_PATH, { cache: 'no-store', credentials: 'omit', signal: abort.signal })
      if (!res.ok) return null
      return parseTraceKex((await res.text()).slice(0, 4096))
    } catch {
      return null
    } finally {
      window.clearTimeout(timer)
    }
  })().then((kex) => {
    measured = kex
    pending = null
    return kex
  })
  return pending
}

/** 已经量到的（还没量完、没量到时是 null） */
export function currentKeyExchange(): string | null {
  return measured
}

/** 测试用：忘掉量过的 */
export function resetKeyExchangeForTests(): void {
  measured = null
  pending = null
}
