import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  PLAINTEXT_KEX, currentKeyExchange, isPostQuantumKex, measureKeyExchange, parseTraceKex, resetKeyExchangeForTests,
} from './keyExchange'

const TRACE = 'fl=123abc\nh=family.example\nhttp=http/2\nloc=JP\ntls=TLSv1.3\nsni=encrypted\nkex=X25519MLKEM768\n'

describe('解析 Cloudflare trace 里的密钥交换', () => {
  it('取 kex 这一行', () => {
    expect(parseTraceKex(TRACE)).toBe('X25519MLKEM768')
    expect(parseTraceKex('tls=TLSv1.3\r\nkex=X25519\r\n')).toBe('X25519')
  })

  it('不经 Cloudflare 的网页、缺这一行、值不像组名的都当没量到', () => {
    expect(parseTraceKex('<!doctype html><html></html>')).toBeNull()
    expect(parseTraceKex('tls=TLSv1.3\n')).toBeNull()
    expect(parseTraceKex('kex=<script>\n')).toBeNull()
    expect(parseTraceKex('kex=X25519 MLKEM768\n')).toBeNull()
    expect(parseTraceKex(`kex=${'A'.repeat(41)}\n`)).toBeNull()
  })

  it('名字里带 ML-KEM / Kyber 的算后量子', () => {
    expect(isPostQuantumKex('X25519MLKEM768')).toBe(true)
    expect(isPostQuantumKex('SecP384r1MLKEM1024')).toBe(true)
    expect(isPostQuantumKex('X25519Kyber768Draft00')).toBe(true)
    expect(isPostQuantumKex('X25519')).toBe(false)
    expect(isPostQuantumKex('P-256')).toBe(false)
  })
})

describe('量这个页面的连接', () => {
  beforeEach(() => resetKeyExchangeForTests())
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    resetKeyExchangeForTests()
  })

  it('同源请求 trace，不带 Cookie、不走缓存；整个页面只量一次', async () => {
    const fetchMock = vi.fn(async () => new Response(TRACE, { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    expect(currentKeyExchange()).toBeNull()
    const [a, b] = await Promise.all([measureKeyExchange('https:'), measureKeyExchange('https:')])
    expect([a, b]).toEqual(['X25519MLKEM768', 'X25519MLKEM768'])
    expect(await measureKeyExchange('https:')).toBe('X25519MLKEM768')
    expect(currentKeyExchange()).toBe('X25519MLKEM768')
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock).toHaveBeenCalledWith('/cdn-cgi/trace', expect.objectContaining({ cache: 'no-store', credentials: 'omit' }))
  })

  it('出错、不是 2xx 都是 null，下次还会再试', async () => {
    const fetchMock = vi.fn()
      .mockRejectedValueOnce(new TypeError('Failed to fetch'))
      .mockResolvedValueOnce(new Response('not found', { status: 404 }))
      .mockResolvedValueOnce(new Response('kex=X25519\n', { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    expect(await measureKeyExchange('https:')).toBeNull()
    expect(await measureKeyExchange('https:')).toBeNull()
    expect(await measureKeyExchange('https:')).toBe('X25519')
    expect(fetchMock).toHaveBeenCalledTimes(3)
  })

  it('页面是 http 打开的：没有加密，不发请求', async () => {
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)
    expect(await measureKeyExchange('http:')).toBe(PLAINTEXT_KEX)
    expect(fetchMock).not.toHaveBeenCalled()
  })
})
