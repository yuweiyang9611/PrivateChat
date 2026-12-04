// 本机一个要 NTLM 登录的 HTTP 代理（只做 CONNECT）：给 remote.cjs --agent-tls13 --proxy-ntlm 用。
// 被控端自带的 TLS 经系统代理（这里用 HTTPS_PROXY 环境变量指过来）打通道时，要用 Windows 集成登录（真的 NTLM，见 ProxyTunnel）。
// 不验密码（假代理拿不到域控）：只看三步是不是在同一条连接上走完、第三步里带着一个 Windows 用户名，然后放行、转到目标。
// 记下每条连接的情况，测试据此断言；用户名只记长度，不记内容。
const net = require('net')
const crypto = require('crypto')

/** NTLM 第二步：代理给的挑战（服务器随机数 + 目标信息） */
function challengeMessage() {
  const av = (id, text) => {
    const value = Buffer.from(text, 'utf16le')
    const head = Buffer.alloc(4)
    head.writeUInt16LE(id, 0)
    head.writeUInt16LE(value.length, 2)
    return Buffer.concat([head, value])
  }
  // MsvAvNbDomainName、MsvAvNbComputerName、MsvAvDnsDomainName、MsvAvDnsComputerName、MsvAvEOL
  const targetInfo = Buffer.concat([av(2, 'E2E'), av(1, 'PROXY'), av(4, 'e2e.local'), av(3, 'proxy.e2e.local'), Buffer.alloc(4)])
  const targetName = Buffer.from('E2E', 'utf16le')
  const header = Buffer.alloc(56)
  header.write('NTLMSSP\0', 0, 'latin1')
  header.writeUInt32LE(2, 8)
  header.writeUInt16LE(targetName.length, 12)
  header.writeUInt16LE(targetName.length, 14)
  header.writeUInt32LE(56, 16)
  // UNICODE | REQUEST_TARGET | NTLM | ALWAYS_SIGN | TARGET_TYPE_DOMAIN | EXTENDED_SESSIONSECURITY | TARGET_INFO | VERSION | 128 | 56
  header.writeUInt32LE((0x1 | 0x4 | 0x200 | 0x8000 | 0x10000 | 0x80000 | 0x800000 | 0x2000000 | 0x20000000 | 0x80000000) >>> 0, 20)
  crypto.randomBytes(8).copy(header, 24)
  header.writeUInt16LE(targetInfo.length, 40)
  header.writeUInt16LE(targetInfo.length, 42)
  header.writeUInt32LE(56 + targetName.length, 44)
  header[48] = 10
  header.writeUInt16LE(19041, 50)
  header[55] = 15
  return Buffer.concat([header, targetName, targetInfo]).toString('base64')
}

/** 解开 "NTLM <base64>"：消息类型，第三步再取用户名长度和 NT 应答长度 */
function parse(authorization) {
  const m = /^NTLM\s+(\S+)$/i.exec(authorization ?? '')
  if (!m) return null
  const msg = Buffer.from(m[1], 'base64')
  if (msg.length < 12 || msg.toString('latin1', 0, 8) !== 'NTLMSSP\0') return { type: 0 }
  const type = msg.readUInt32LE(8)
  if (type !== 3 || msg.length < 52) return { type }
  return { type, userLength: msg.readUInt16LE(36), ntLength: msg.readUInt16LE(20) }
}

function start() {
  const seen = { connections: 0, connects: [], tunnels: 0 }
  const sockets = new Set()
  const server = net.createServer((socket) => {
    sockets.add(socket)
    socket.on('close', () => sockets.delete(socket))
    socket.on('error', () => socket.destroy())
    const id = ++seen.connections
    let buffered = Buffer.alloc(0)
    let step = 0
    const onData = (chunk) => {
      buffered = Buffer.concat([buffered, chunk])
      const end = buffered.indexOf('\r\n\r\n')
      if (end < 0) return
      const head = buffered.subarray(0, end).toString('latin1')
      const rest = buffered.subarray(end + 4)
      buffered = Buffer.alloc(0)
      const [line, ...headers] = head.split('\r\n')
      const target = /^CONNECT (\S+) HTTP\/1\.[01]$/.exec(line)?.[1]
      const auth = headers.find((h) => /^proxy-authorization:/i.test(h))?.replace(/^proxy-authorization:\s*/i, '')
      const msg = parse(auth)
      seen.connects.push({ connection: id, target, type: msg?.type ?? null, userLength: msg?.userLength ?? null, ntLength: msg?.ntLength ?? null })
      const reply407 = (authenticate) => socket.write(`HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: ${authenticate}\r\nContent-Length: 12\r\n\r\nlogin needed`)
      if (!target) return socket.end('HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n')
      if (!msg) return reply407('NTLM')
      if (msg.type === 1 && step === 0) { step = 1; return reply407(`NTLM ${challengeMessage()}`) }
      if (msg.type === 3 && step === 1 && msg.userLength > 0 && msg.ntLength > 24) {
        // 放行：后面的字节都是 TLS，原样转给目标
        socket.off('data', onData)
        const [host, port] = target.split(':')
        const up = net.connect(Number(port), host === 'localhost' ? '127.0.0.1' : host, () => {
          seen.tunnels++
          socket.write('HTTP/1.1 200 Connection established\r\n\r\n')
          if (rest.length) up.write(rest)
          up.pipe(socket)
          socket.pipe(up)
        })
        up.on('error', () => socket.destroy())
        socket.on('close', () => up.destroy())
        return
      }
      socket.end('HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n')
    }
    socket.on('data', onData)
  })
  return new Promise((resolve, reject) => {
    server.on('error', reject)
    server.listen(0, '127.0.0.1', () => resolve({
      url: `http://127.0.0.1:${server.address().port}`,
      seen,
      close() {
        for (const s of sockets) s.destroy()
        server.close()
      },
    }))
  })
}

module.exports = { start, challengeMessage }
