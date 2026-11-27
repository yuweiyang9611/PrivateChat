// 服务交接：普通用户跑 Debug 被控端。--local 只验拒绝交接和模拟安装失败；完整测试复用远端测试栈。
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const net = require('node:net')
const { randomUUID } = require('node:crypto')
const { once } = require('node:events')
const { spawn, execFile } = require('node:child_process')
const runFile = require('node:util').promisify(execFile)
const { setTimeout: sleep } = require('node:timers/promises')

const root = path.resolve(__dirname, '../..')
const exe = path.join(root, 'src/PrivateChat.Agent/bin/Debug/net11.0-windows/PrivateChat.Agent.exe')
const read = (file) => fs.existsSync(file) ? fs.readFileSync(file, 'utf8').trim() : ''
async function poll(fn, label, signal) {
  const deadline = Date.now() + 35_000
  do {
    signal?.throwIfAborted()
    const value = await fn()
    if (value) return value
    await sleep(100)
  } while (Date.now() < deadline)
  throw new Error(label + '超时')
}

async function run(localOnly = false, base = process.env.E2E_BASE, signal) {
  const until = (fn, label) => poll(fn, label, signal)
  if (!localOnly && !base) throw new Error('请设置 E2E_BASE 为测试栈地址')
  const work = fs.mkdtempSync(path.join(os.tmpdir(), 'pc-agent-switch-'))
  const children = new Set()
  const servers = []
  const sockets = new Set()
  const devices = new Set()
  const results = []
  const cliDirs = new Set()
  const cliDir = path.join(work, 'cli')
  let cookie = ''
  function check(name, ok) {
    console.log((ok ? 'PASS  ' : 'FAIL  ') + name)
    results.push({ name, ok: !!ok })
  }
  async function api(method, route, body) {
    const r = await fetch(base + route, { method, headers: { Cookie: cookie, 'Content-Type': 'application/json' },
      body: body && JSON.stringify(body), signal: AbortSignal.timeout(10000) })
    const cookies = r.headers.getSetCookie()
    if (cookies.length) cookie = cookies.map(c => c.split(';')[0]).join('; ')
    if (!r.ok) throw new Error('测试 API 返回 ' + r.status) // 轮询地址里有临时凭据。
    return r.status === 204 ? null : r.json()
  }
  const state = (dir) => path.join(dir, 'service-state')
  const marker = (dir) => read(path.join(state(dir), 'device-id'))
  const setup = { v: 1, kind: 'setup', serverUrl: base, accessClientId: 'switch-test',
    accessClientSecret: randomUUID(), deviceId: null, deviceToken: null, ownerSid: 'S-1-5-21-1-2-3-1001' }
  function start(args, dir, fail = '', extraEnv = {}) {
    const proc = spawn(exe, args, { windowsHide: true, stdio: ['pipe', 'ignore', 'ignore'], env: { ...process.env, PRIVATECHAT_AGENT_TEST: '1',
      PRIVATECHAT_AGENT_TEST_SERVICE_STATE: state(dir), PRIVATECHAT_AGENT_TEST_SWITCH_FAIL: fail,
      PRIVATECHAT_AGENT_AUTOUPDATE: 'off', PRIVATECHAT_AGENT_TELEMETRY: 'off', ...extraEnv } })
    children.add(proc)
    proc.once('exit', () => children.delete(proc))
    return proc
  }
  async function stop(proc) {
    if (!children.has(proc)) return
    const gone = once(proc, 'exit')
    proc.kill()
    await Promise.race([gone, sleep(8000, null, { ref: false }).then(() => { throw new Error('测试进程没有退出：' + proc.pid) })])
  }
  async function direct(dir, payload, wrongPid = false, fail = '') {
    const name = 'PrivateChat.Agent.Handover.' + randomUUID().replaceAll('-', '')
    // 只有这个子进程从继承的标准输入读到随机值。连接者证明身份前不交设置，也不接收回执。
    const nonce = randomUUID() + randomUUID()
    let peer = null, boundary = null, calls = 0, result = null, error = null
    function send(socket, msg) {
      const body = Buffer.from(JSON.stringify(msg)), header = Buffer.alloc(4)
      header.writeUInt32LE(body.length)
      socket.write(Buffer.concat([header, body]))
    }
    const server = net.createServer(socket => {
      sockets.add(socket)
      socket.on('close', () => sockets.delete(socket))
      socket.on('error', () => {})
      let pending = Buffer.alloc(0)
      socket.on('data', chunk => {
        try {
          pending = Buffer.concat([pending, chunk])
          while (pending.length >= 4) {
            const length = pending.readUInt32LE()
            if (length === 0 || length > 2 * 1024 * 1024) throw new Error('管道消息长度不对')
            if (pending.length < 4 + length) break
            const msg = JSON.parse(pending.subarray(4, 4 + length))
            pending = pending.subarray(4 + length)
            if (socket !== peer) {
              if (peer || msg.cmd !== 'fixture' || msg.nonce !== nonce) { socket.destroy(); return }
              peer = socket
              server.close()
              for (const other of sockets) if (other !== peer) other.destroy()
              continue
            }
            if (msg.cmd === 'payload' && calls === 0) {
              calls++
              send(socket, { re: msg.id, payload })
            } else if (msg.cmd === 'result' && calls === 1 && !result) {
              boundary = { config: read(path.join(dir, 'config.json')), marker: marker(dir),
                outcome: read(path.join(state(dir), name.split('.').at(-1).toLowerCase() + '.outcome')) }
              result = msg
              if (result.committed) send(socket, { cmd: 'checked' })
              socket.end()
            } else throw new Error('重复的交接消息')
          }
        } catch { if (socket === peer) error = new Error('交接管道消息不对'); socket.destroy() }
      })
    })
    servers.push(server)
    server.listen('\\\\.\\pipe\\' + name)
    await once(server, 'listening')
    const proc = start(['--service-dev', '--data-dir', dir, '--source', 'pattern', '--name', '交接测试电脑',
      '--fixture-auth', '--handover-pipe', name, '--handover-pid', String(process.pid + (wrongPid ? 1 : 0))], dir, fail)
    proc.stdin.on('error', () => {})
    proc.stdin.end(nonce + '\n')
    await until(() => {
      if (error) throw error
      return wrongPid ? proc.exitCode !== null : result
    }, '服务交接')
    if (server.listening) server.close()
    return { result, calls, proc, boundary }
  }
  const cli = (dir, fail) => {
    cliDirs.add(dir)
    const pca = 'PCA1.' + Buffer.from(JSON.stringify({ v: 1, url: setup.serverUrl, id: setup.accessClientId, secret: setup.accessClientSecret })).toString('base64url')
    const proc = start(['--install', pca, '--switch-dev', dir], dir, fail)
    return until(() => proc.exitCode === null ? null : { code: proc.exitCode }, '命令行安装退出')
  }
  const firstRun = (userDir, serviceDir, fail = '', reset = false) => {
    cliDirs.add(serviceDir)
    return start(['--headless', '--server', base, '--data-dir', userDir, '--name', '首次运行测试电脑', '--source', 'pattern',
      '--setup-choice', 'service', '--switch-dev', serviceDir, ...(reset ? ['--reset-setup'] : [])], serviceDir, fail,
    { PRIVATECHAT_AGENT_SERVICE_SWITCH: '1' })
  }
  async function confirm(code) {
    const { deviceId } = await api('POST', '/api/auth/device/confirm', { code })
    devices.add(deviceId)
    return deviceId
  }
  const deviceList = () => api('GET', '/api/devices')
  const online = (id) => until(async () => (await deviceList()).find(d => d.id === id && d.online && d.agentVersion), '设备上线')
  try {
    if (localOnly) {
      // 只验落盘、进程退出和标记。让连接留在本机，不需要 API 或数据库。
      const offline = net.createServer(socket => socket.destroy())
      servers.push(offline)
      offline.listen(0, '127.0.0.1')
      await once(offline, 'listening')
      setup.serverUrl = 'http://127.0.0.1:' + offline.address().port
    }
    const wrongDir = path.join(work, 'wrong')
    const wrong = await direct(wrongDir, setup, true)
    check('管道进程号不符时不取设置，服务拒绝交接', wrong.proc.exitCode === 5 && wrong.calls === 0 && !read(path.join(wrongDir, 'config.json')))
    await stop(wrong.proc)
    const badDir = path.join(work, 'bad')
    const bad = await direct(badDir, { ...setup, v: 2 })
    check('不认识的版本返回 5，服务没有保存配置', bad.calls === 1 && bad.result.code === 5 && bad.result.committed === false
      && !read(path.join(badDir, 'config.json')))
    await stop(bad.proc)
    const empty = path.join(work, 'empty')
    check('取配置前失败，命令行返回 5，目录里没有留下东西', (await cli(empty, 'before-payload')).code === 5
      && (!fs.existsSync(empty) || fs.readdirSync(empty).length === 0))
    if (localOnly) {
      const installed = await cli(cliDir, '')
      const saved = read(path.join(cliDir, 'config.json'))
      check('命令行收到提交回执返回 0，磁盘上只有加密后的密钥', installed.code === 0 && !!JSON.parse(saved).AccessClientSecretProtected
        && !saved.includes(setup.accessClientSecret))
      const lost = path.join(work, 'lost-receipt')
      check('提交后回执丢失，命令行仍能确认本次设置已保存', (await cli(lost, 'after-save-no-result')).code === 0
        && !!JSON.parse(read(path.join(lost, 'config.json'))).AccessClientSecretProtected)
      const localAdopt = () => {
        const deviceId = randomUUID()
        const fields = [deviceId.replaceAll('-', ''), randomUUID().replaceAll('-', ''), '1'].join('.')
        return { ...setup, kind: 'adopt', deviceId, deviceToken: Buffer.from(fields).toString('base64url') + '.dGVzdA' }
      }
      const adoptDir = path.join(work, 'local-adopt')
      const payload = localAdopt()
      const adopted = await direct(adoptDir, payload)
      const oldConfig = adopted.boundary.config
      check('交回执时设备编号已发布，令牌只以密文保存', adopted.result.committed && adopted.result.deviceId === payload.deviceId
        && adopted.boundary.marker === payload.deviceId && adopted.boundary.outcome === '0' && !!JSON.parse(oldConfig).DeviceTokenProtected && !oldConfig.includes(payload.deviceToken))
      await stop(adopted.proc)
      const same = await direct(adoptDir, { ...payload, accessClientId: 'changed', accessClientSecret: 'changed',
        serverUrl: 'https://example.invalid', ownerSid: 'S-1-5-21-4-5-6-1002' })
      check('同一设备沿用已经保存的服务器、密钥和所有者', same.result.code === 8 && same.boundary.config === oldConfig)
      await stop(same.proc)
      const verified = await direct(adoptDir, { ...payload, accessClientSecret: 'ignored' })
      check('同一服务器同一设备由服务解密确认，原配对和凭据保持原样',
        verified.result.code === 0 && Object.entries(JSON.parse(oldConfig)).every(([k, v]) => k === 'Adoption' || JSON.parse(verified.boundary.config)[k] === v) && verified.boundary.outcome === '0')
      await stop(verified.proc)
      const denied = require('node:http').createServer((req, res) => { res.writeHead(401); res.end() })
      servers.push(denied)
      denied.listen(0, '127.0.0.1')
      await once(denied, 'listening')
      const rejectedDir = path.join(work, 'rejected-adoption')
      fs.mkdirSync(rejectedDir)
      const rejectedPayload = { ...payload, serverUrl: 'http://127.0.0.1:' + denied.address().port }
      fs.writeFileSync(path.join(rejectedDir, 'config.json'), JSON.stringify({ ...JSON.parse(oldConfig), ServerUrl: rejectedPayload.serverUrl }))
      const rejected = await direct(rejectedDir, rejectedPayload)
      const rejectedConfig = JSON.parse(rejected.boundary.config)
      const record = path.join(state(rejectedDir), rejectedConfig.Adoption.replaceAll('-', '') + '.proof')
      await until(() => JSON.parse(read(record)).Rejected, '服务记下本次交接的 401')
      check('服务器拒绝本次交接时服务保留原配对', rejected.proc.exitCode === null && !JSON.parse(read(record)).Accepted
        && rejected.boundary.config === read(path.join(rejectedDir, 'config.json'))
        && rejectedConfig.DeviceTokenProtected === JSON.parse(oldConfig).DeviceTokenProtected)
      await stop(rejected.proc)
      const unreadable = { ...JSON.parse(oldConfig), DeviceTokenProtected: 'invalid' }
      fs.writeFileSync(path.join(adoptDir, 'config.json'), JSON.stringify(unreadable))
      const refused = await direct(adoptDir, payload)
      check('服务无法解开已有令牌时拒绝接手，不覆盖原设备凭据',
        refused.result.code === 11 && JSON.parse(refused.boundary.config).DeviceTokenProtected === 'invalid')
      await stop(refused.proc)
      fs.writeFileSync(path.join(adoptDir, 'config.json'), oldConfig)
      const failed = await direct(adoptDir, { ...setup, accessClientId: 'changed' }, false, 'after-publish')
      check('发布后提交前出错，服务先还原配对再报失败', failed.result.code === 5 && failed.boundary.config === oldConfig
        && failed.boundary.marker === payload.deviceId && failed.boundary.outcome === '5')
      await stop(failed.proc)
      const conflict = await direct(adoptDir, localAdopt())
      check('另一个设备的交接返回 8，配置和标记保持原值', !conflict.result.committed && conflict.result.code === 8
        && read(path.join(adoptDir, 'config.json')) === oldConfig && marker(adoptDir) === payload.deviceId)
      await stop(conflict.proc)
      const setupDir = path.join(work, 'first-user'), dest = path.join(work, 'first-service')
      cliDirs.add(dest)
      const firstRun = start(['--headless', '--data-dir', setupDir, '--server', setup.serverUrl, '--switch-dev', dest],
        dest, '', { PRIVATECHAT_AGENT_TEST_SWITCH: 'setup' })
      await until(() => firstRun.exitCode !== null, '首次设置交接')
      check('首次设置通过协调器提交后退出，清理本次记录', firstRun.exitCode === 0
        && read(path.join(setupDir, 'agent.log')).includes('测试交接结果 0')
        && !fs.existsSync(path.join(setupDir, 'switch-pending.json')) && !!read(path.join(dest, 'config.json')))
      const choiceUser = path.join(work, 'choice-user'), choiceService = path.join(work, 'choice-service')
      cliDirs.add(choiceService)
      const approveChoice = path.join(work, 'approve-choice')
      const choice = start(['--headless', '--server', setup.serverUrl, '--data-dir', choiceUser,
        '--setup-choice', 'service', '--switch-dev', choiceService], choiceService, '', { PRIVATECHAT_AGENT_SERVICE_SWITCH: '1',
          PRIVATECHAT_AGENT_TEST_SWITCH_PREVIEW: approveChoice })
      const preview = JSON.parse(await until(() => read(path.join(choiceService, 'preview.json')), '用户仍在等确认'))
      check('确认前只预览服务器和电脑信息，原进程没有开始交接', choice.exitCode === null
        && Object.keys(preview).sort().join() === 'DeviceId,DeviceName,Kind,ServerUrl'
        && preview.ServerUrl === setup.serverUrl && preview.Kind === 'setup' && !!preview.DeviceName
        && !fs.existsSync(path.join(choiceUser, 'switch-pending.json')) && !fs.existsSync(path.join(choiceService, 'config.json')))
      fs.writeFileSync(approveChoice, '1')
      await until(() => choice.exitCode !== null, '首次运行的服务选项')
      check('首次运行选项使用同一协调器，服务保存后不在本地登记', choice.exitCode === 0
        && JSON.parse(read(path.join(choiceService, 'config.json'))).ServerUrl === setup.serverUrl
        && !fs.existsSync(path.join(choiceUser, 'config.json')) && !fs.existsSync(path.join(choiceUser, 'switch-pending.json')))
      const malformed = path.join(work, 'invalid-marker'), missing = path.join(work, 'missing-service')
      fs.mkdirSync(malformed)
      fs.writeFileSync(path.join(malformed, 'switch-pending.json'), '{')
      const normal = start(['--headless', '--data-dir', malformed, '--server', setup.serverUrl, '--switch-dev', missing], missing)
      await until(() => fs.existsSync(path.join(malformed, 'config.json')), '无服务时按用户继续')
      check('损坏的用户记录不会挡住原程序启动', normal.exitCode === null && !fs.existsSync(state(missing)))
      await stop(normal)
      const noSeam = path.join(work, 'marker-without-test-mode')
      fs.mkdirSync(noSeam)
      fs.writeFileSync(path.join(noSeam, 'switch-pending.json'), '{')
      const guarded = start(['--headless', '--server', setup.serverUrl, '--data-dir', noSeam,
        '--switch-dev', missing, '--after-switch', '5'], missing, '', { PRIVATECHAT_AGENT_TEST: '0' })
      await until(() => read(path.join(noSeam, 'state.txt')), '测试开关关闭后进入普通运行')
      check('只有本地标记时不能启动测试重开操作', !fs.existsSync(path.join(noSeam, 'resumed')) &&
        !fs.existsSync(state(missing)) && guarded.exitCode === null)
      await stop(guarded)
      // 模拟调用方在收尾前退出。同一设备标记可以早于本次失败。
      const interrupted = path.join(work, 'interrupted'), restartService = path.join(work, 'restart-service')
      const registry = state(restartService), tx = randomUUID()
      cliDirs.add(restartService)
      fs.mkdirSync(interrupted)
      fs.mkdirSync(registry, { recursive: true })
      const attempt = { Attempt: { Id: tx, Pid: process.pid, Created: 1 }, Kind: 'adopt', DeviceId: payload.deviceId,
        At: new Date().toISOString(), Failed: false }
      fs.writeFileSync(path.join(interrupted, 'config.json'), oldConfig)
      fs.writeFileSync(path.join(interrupted, 'switch-pending.json'), JSON.stringify(attempt))
      fs.writeFileSync(path.join(interrupted, 'autostart-enabled'), '1')
      fs.writeFileSync(path.join(interrupted, 'autostart-initialized'), '1')
      fs.writeFileSync(path.join(registry, 'device-id'), payload.deviceId)
      fs.writeFileSync(path.join(registry, 'installed'), String(failed.proc.pid))
      fs.writeFileSync(path.join(registry, tx.replaceAll('-', '') + '.outcome'), '5')
      const proofFile = fs.readdirSync(state(dest)).find(name => name.endsWith('.proof'))
      fs.writeFileSync(path.join(registry, 'latest'), tx.replaceAll('-', ''))
      const requester = JSON.parse(read(path.join(state(dest), proofFile))).Requester
      attempt.Server = setup.serverUrl
      fs.writeFileSync(path.join(interrupted, 'switch-pending.json'), JSON.stringify(attempt))
      const retryArgs = ['--headless', '--data-dir', interrupted, '--switch-dev', restartService]
      const unbound = start(retryArgs, restartService)
      await until(() => unbound.exitCode !== null, '服务已停但仍有登记，未绑定的原程序退出')
      check('仅有本地交接记录不能绕过已停止的服务登记', unbound.exitCode === 0
        && !read(path.join(interrupted, 'state.txt')) && oldConfig === read(path.join(interrupted, 'config.json')))
      fs.writeFileSync(path.join(registry, tx.replaceAll('-', '') + '.proof'), JSON.stringify({
        Transaction: tx, DeviceId: payload.deviceId, Kind: 'adopt', ServerUrl: setup.serverUrl, Requester: requester }))
      const failedStart = start(retryArgs, restartService)
      await until(() => read(path.join(interrupted, 'agent.log')).includes('正在连接') ||
        read(path.join(interrupted, 'state.txt')), '服务停用时恢复原进程')
      check('停止的服务和旧标记不能清掉发送方的配对和自启', failedStart.exitCode === null &&
        oldConfig === read(path.join(interrupted, 'config.json')) && !!read(path.join(interrupted, 'autostart-enabled')))
      await stop(failedStart)
      fs.writeFileSync(path.join(registry, 'installed'), String(process.pid))
      fs.writeFileSync(path.join(registry, tx.replaceAll('-', '') + '.outcome'), '0')
      const unconfirmed = start(retryArgs, restartService)
      await until(() => read(path.join(interrupted, 'agent.log')).includes('正在等待服务确认本次交接'), '提交后尚未联网')
      check('服务尚未确认时原程序保持等待，保留配对和自启', unconfirmed.exitCode === null && oldConfig === read(path.join(interrupted, 'config.json')) &&
        !!read(path.join(interrupted, 'autostart-enabled')) && !!read(path.join(interrupted, 'switch-pending.json')))
      const proofPath = path.join(registry, tx.replaceAll('-', '') + '.proof')
      fs.rmSync(path.join(interrupted, 'state.txt'), { force: true })
      fs.writeFileSync(path.join(registry, 'installed'), String(failed.proc.pid))
      await until(() => read(path.join(interrupted, 'state.txt')), '等待中的原进程在服务停止后恢复')
      check('未确认的服务停止后，原进程自行恢复连接', unconfirmed.exitCode === null
        && oldConfig === read(path.join(interrupted, 'config.json')) && !!read(path.join(interrupted, 'autostart-enabled')))
      await stop(unconfirmed)
      fs.writeFileSync(path.join(registry, 'installed'), String(process.pid))
      const waiting = start([...retryArgs, '--autostart'], restartService)
      await until(() => read(path.join(interrupted, 'agent.log')).split('正在等待服务确认本次交接').length >= 3, '再次登录后继续等待')
      fs.writeFileSync(proofPath, JSON.stringify({ ...JSON.parse(read(proofPath)), Accepted: true }))
      await until(() => waiting.exitCode !== null, '等待中的原进程看到联网确认后退出')
      const cleaned = JSON.parse(read(path.join(interrupted, 'config.json')))
      check('重开后只凭本次服务联网记录清理原配对和自启', cleaned.DeviceId === null && cleaned.DeviceTokenProtected === ''
        && cleaned.AccessClientSecretProtected === JSON.parse(oldConfig).AccessClientSecretProtected
        && !fs.existsSync(path.join(interrupted, 'switch-pending.json')) && !fs.existsSync(path.join(interrupted, 'autostart-enabled'))
        && !fs.existsSync(path.join(interrupted, 'autostart-initialized')))
    } else {
      await api('POST', '/api/auth/local/login', { usernameOrEmail: 'admin@example.com', password: 'admin123' })
      const paired = path.join(work, 'paired')
      const first = await direct(paired, setup)
      const configPath = path.join(paired, 'config.json')
      const initial = first.boundary.config
      check('服务保存加密配置和所有者后回执已提交', first.calls === 1 && first.result.code === 0 && first.result.committed
        && JSON.parse(initial).OwnerSid === setup.ownerSid && !!JSON.parse(initial).AccessClientSecretProtected
        && !initial.includes(setup.accessClientSecret))
      const id = await confirm(await until(() => read(path.join(paired, 'device-code.txt')), '设备码'))
      const row = await online(id)
      check('服务配对后在线，标记是新设备的编号', row.id === id && await until(() => marker(paired) === id, '设备编号'))
      const schema = read(path.join(root, 'web/src/api/schema.d.ts'))
      const contracts = read(path.join(root, 'src/PrivateChat.Contracts/RemoteControl.cs'))
      const hasMode = 'agentMode' in row || /\bagentMode\??:/.test(schema) || /\bAgentMode\b/.test(contracts)
      if (hasMode) check('网页 API 报告系统服务模式', row.agentMode === 'service')
      else { console.log('SKIP  此版本的设备 API 没有 agentMode'); results.push({ name: 'agentMode', skipped: true }) }
      await stop(first.proc)
      await until(async () => (await deviceList()).some(d => d.id === id && !d.online), '原来的设备离线')

      const pending = await api('POST', '/api/auth/device/code', { name: '交接沿用设备', platform: 'windows' })
      const adoptedId = await confirm(pending.code)
      const poll = new URLSearchParams({ code: pending.code, pollToken: pending.pollToken })
      const { deviceToken } = await api('GET', '/api/auth/device/poll?' + poll)
      const adopt = { ...setup, kind: 'adopt', deviceId: adoptedId, deviceToken }
      const before = (await deviceList()).map(d => d.id).sort().join(',')
      const adoptDir = path.join(work, 'adopt')
      const adopted = await direct(adoptDir, adopt)
      await online(adoptedId)
      check('沿用原设备上线，没有多出设备或明文令牌', adopted.result.committed && adopted.result.deviceId === adoptedId
        && adopted.boundary.marker === adoptedId && adopted.boundary.outcome === '0' && !read(path.join(adoptDir, 'config.json')).includes(deviceToken)
        && (await deviceList()).map(d => d.id).sort().join(',') === before)
      await stop(adopted.proc)
      const previous = read(configPath)
      const other = await direct(paired, adopt)
      await online(id)
      check('已有其他设备时返回 8，继续用原来的配置和设备', other.result.code === 8 && !other.result.committed
        && read(configPath) === previous && marker(paired) === id)
      await stop(other.proc)
      await require('./agent-switch-move.cjs')({ work, base, start, stop, until, check, api, confirm, online, deviceList,
        read, cliDirs, results, hasMode, signal, cookie })
      const installed = await cli(cliDir, '')
      const cliId = await confirm(await until(() => read(path.join(cliDir, 'device-code.txt')), '命令行设备码'))
      await online(cliId)
      check('命令行安装返回 0，开发服务配对上线', installed.code === 0 && await until(() => marker(cliDir) === cliId, '命令行设备编号'))

      const userDir = path.join(work, 'first-run-user')
      const serviceDir = path.join(work, 'first-run-service')
      const source = firstRun(userDir, serviceDir)
      const serviceId = await confirm(await until(() => read(path.join(serviceDir, 'device-code.txt')), '首次运行的服务设备码'))
      const serviceRow = await online(serviceId)
      await until(() => source.exitCode !== null, '首次运行的原进程退出')
      check('首次安装后服务接手，原进程退出且没有配对或自启记录', source.exitCode === 0
        && await until(() => marker(serviceDir) === serviceId, '首次运行的服务标记')
        && !read(path.join(userDir, 'device-code.txt')) && !read(path.join(userDir, 'config.json'))
        && !fs.existsSync(path.join(userDir, 'autostart-initialized')))
      if ('agentMode' in serviceRow || /\bagentMode\??:/.test(schema) || /\bAgentMode\b/.test(contracts))
        check('首次安装后网页 API 报告系统服务模式', serviceRow.agentMode === 'service')
      else { console.log('SKIP  此版本的设备 API 没有 agentMode'); results.push({ name: 'firstRunAgentMode', skipped: true }) }

      const fallbackDir = path.join(work, 'first-run-fallback')
      const failedServiceDir = path.join(work, 'first-run-failed-service')
      const fallback = firstRun(fallbackDir, failedServiceDir, 'before-payload')
      const fallbackId = await confirm(await until(() => read(path.join(fallbackDir, 'device-code.txt')), '退回按用户运行的设备码'))
      await online(fallbackId)
      const token = JSON.parse(read(path.join(fallbackDir, 'config.json'))).DeviceTokenProtected
      check('取配置前安装失败，原进程按用户配对上线', fallback.exitCode === null && !!token && !fs.existsSync(failedServiceDir))
      await stop(fallback)
      await until(async () => (await deviceList()).some(d => d.id === fallbackId && !d.online), '按用户运行的设备离线')

      const resetServiceDir = path.join(work, 'reset-service')
      const reset = firstRun(fallbackDir, resetServiceDir, '', true)
      await until(() => fs.existsSync(path.join(fallbackDir, 'reset-setup.txt')), '重新设置进入设置流程')
      await until(() => read(path.join(fallbackDir, 'state.txt')) === 'Online', '重新设置后按用户上线')
      await online(fallbackId)
      check('已有令牌时重新设置，原进程继续用同一设备上线', reset.exitCode === null && !fs.existsSync(resetServiceDir)
        && JSON.parse(read(path.join(fallbackDir, 'config.json'))).DeviceTokenProtected === token)
    }
  } finally {
    const errors = []
    async function clean(fn) { try { await fn() } catch (error) { errors.push(error) } }
    for (const sock of sockets) await clean(() => sock.destroy())
    for (const server of servers) if (server.listening) await clean(() => server.close())
    await Promise.all([...children].map(proc => clean(() => stop(proc))))
    // CLI 和首次设置的开发服务是孙进程，按路径和启动时间核对后等待退出。
    for (const dir of cliDirs) await clean(async () => {
      const installedFile = path.join(state(dir), 'installed')
      const pid = Number(read(installedFile))
      if (pid > 0 && Number.isSafeInteger(pid)) {
        const script = '$p = Get-Process -Id $env:SWITCH_TEST_PID -ErrorAction SilentlyContinue; ' +
          'if ($p -and $p.Path -eq $env:SWITCH_TEST_EXE -and $p.StartTime.ToUniversalTime() -le (Get-Item -LiteralPath $env:SWITCH_TEST_MARKER).LastWriteTimeUtc) { $p.Kill(); if (!$p.WaitForExit(5000)) { throw "测试进程没有退出：$env:SWITCH_TEST_MARKER" } }'
        try {
          await runFile('powershell', ['-NoProfile', '-Command', script], { windowsHide: true, timeout: 12000,
            env: { ...process.env, SWITCH_TEST_PID: String(pid), SWITCH_TEST_MARKER: installedFile, SWITCH_TEST_EXE: exe } })
        } catch (cause) { throw new Error('未能收起测试进程 ' + dir + '（' + pid + '）', { cause }) }
      }
    })
    for (const id of devices) await clean(() => api('DELETE', '/api/devices/' + id))
    await clean(() => fs.rmSync(work, { recursive: true, force: true, maxRetries: 8, retryDelay: 200 }))
    if (errors.length) throw new AggregateError(errors, "交接测试清理失败：" + errors.map(e => e.message).join("，"))
  }
  const skipped = results.filter(r => r.skipped).length
  console.log(`agent-switch ${results.filter(r => r.ok).length}/${results.length - skipped} passed, ${skipped} skipped`)
  return results
}

module.exports = { run }
if (require.main === module) run(process.argv.includes('--local')).then(results => {
  if (results.some(r => !r.skipped && !r.ok)) process.exitCode = 1
}).catch(err => { console.error(err.message); process.exitCode = 1 })
