// 在真实测试栈上移动按用户运行的 A。B 始终是同一用户的 Debug 开发服务。
const fs = require('node:fs')
const path = require('node:path')
const { setTimeout: sleep } = require('node:timers/promises')
const { startEntry } = require('./agent-update.cjs')

module.exports = async function moving({ work, base, start, stop, until, check, api, confirm, online, deviceList,
  read, cliDirs, results, hasMode, signal, cookie }) {
  const proxy = await startEntry(base)
  const resumeDirs = []
  let browser, releaseManifest
  const closeViewer = () => { void browser?.close().catch(() => {}) }
  signal?.addEventListener('abort', closeViewer, { once: true })
  const config = dir => JSON.parse(read(path.join(dir, 'config.json')))
  const txt = (dir, file) => read(path.join(dir, file))
  const log = dir => txt(dir, 'agent.log')
  const touch = file => fs.writeFileSync(file, '1')
  const session = (id, pin = null) => api('POST', '/api/remote/sessions', { targetDeviceId: id, mode: 'View', pin })
  const end = id => api('POST', '/api/remote/sessions/' + id + '/end')
  async function fixture(label, fail = '', env = {}, server = base) {
    const user = path.join(work, label + '-user'), service = path.join(work, label + '-service')
    const trigger = path.join(user, 'switch-now')
    cliDirs.add(service)
    const args = ['--headless', '--server', server, '--data-dir', user, '--name', '交接测试', '--switch-dev', service,
      '--source', 'pattern', '--dry-input', path.join(user, 'input.jsonl'), '--consent', 'wait', '--pretend-version', '0.0.1']
    const launch = (failure, extra) => start(args, service, failure, { PRIVATECHAT_AGENT_TEST_SWITCH: 'adopt',
      PRIVATECHAT_AGENT_TEST_SWITCH_TRIGGER: trigger, ...extra })
    const proc = launch(fail, env)
    const id = await confirm(await until(() => txt(user, 'device-code.txt'), '按用户运行的设备码'))
    await online(id)
    const sealed = config(user).DeviceTokenProtected
    if (!sealed) throw new Error('原程序没有保存配对')
    touch(path.join(user, 'autostart-initialized'))
    touch(path.join(user, 'autostart-enabled'))
    return { id, user, service, proc, trigger, sealed, launch, go: () => touch(trigger) }
  }
  const done = f => until(() => f.proc.exitCode !== null, '原程序退出')
  const saved = f => config(f.user).DeviceId === null && config(f.user).DeviceTokenProtected === ''
    && !fs.existsSync(path.join(f.user, 'switch-pending.json')) && !fs.existsSync(path.join(f.user, 'autostart-initialized'))
    && !fs.existsSync(path.join(f.user, 'autostart-enabled'))
  try {
    const release = path.join(work, 'release-service')
    const approve = path.join(work, 'approve-move')
    const held = await fixture('hold', '', { PRIVATECHAT_AGENT_TEST_SWITCH_HOLD: release, PRIVATECHAT_AGENT_TEST_SWITCH_PREVIEW: approve })
    held.go()
    await until(() => txt(held.service, 'preview.json'), '安装窗口取得预览')
    check('等待管理员确认时无界面原设备仍在线，尚未开始交接', (await online(held.id)).online
      && !log(held.user).includes('开始断开原来的远程连接') && !fs.existsSync(path.join(held.user, 'switch-pending.json')))
    touch(approve)
    await until(() => txt(held.service, 'payload-received'), 'B 等待提交')
    const before = txt(held.user, 'config.json')
    const second = held.launch('', {})
    await until(() => second.exitCode !== null, '第二个实例退出')
    check('交接中双击只遇到单实例锁，原配对和自启仍在', second.exitCode === 1 && before === txt(held.user, 'config.json')
      && config(held.user).DeviceTokenProtected === held.sealed && fs.existsSync(path.join(held.user, 'autostart-enabled')))
    touch(release)
    await done(held)
    const f = await fixture('active')
    const original = await online(f.id)
    const configured = await api('PATCH', '/api/devices/' + f.id, { pin: '246810', trustedControllers: [original.ownerId] })
    const first = await session(f.id, '246810')
    await until(() => log(f.user).includes('远程会话开始：' + first.id), 'A 已经开始远程')
    const ids = (await deviceList()).map(d => d.id).sort().join()
    browser = await require('playwright').chromium.launch({ channel: 'msedge' })
    const viewer = await browser.newPage()
    await viewer.context().addCookies(cookie.split('; ').map(pair => {
      const equal = pair.indexOf('=')
      return { name: pair.slice(0, equal), value: pair.slice(equal + 1), url: base }
    }))
    const began = performance.now()
    f.go()
    await done(f)
    await until(() => txt(f.service, 'service.log').includes('已连接服务器'), 'B 的连接')
    const row = await online(f.id)
    const old = await api('GET', '/api/remote/sessions/' + first.id)
    const next = await session(f.id, '246810')
    await viewer.goto(base + '/remote/' + next.id, { timeout: 10000 })
    await viewer.waitForFunction(() => {
      const canvas = document.querySelector('[data-testid=remote-canvas]')
      if (!canvas?.width) return false
      const [r, g, b] = canvas.getContext('2d').getImageData(canvas.width / 4, canvas.height / 5, 1, 1).data
      return r > 215 && g < 40 && b < 40
    }, undefined, { timeout: 10000 })
    const elapsed = performance.now() - began
    const stamp = (s, msg) => s.split(/\r?\n/).find(l => l.includes(msg))?.slice(0, 23)
    check('A 结束原会话，B 十秒内用原 PIN 开始新的远程', elapsed >= 0 && elapsed <= 10000
      && old.state === 'Ended' && next.state === 'Active' && next.consent === 'Unattended')
    await end(next.id)
    const a = log(f.user), b = txt(f.service, 'service.log')
    const left = stamp(a, '已断开服务器，准备交接'), joined = stamp(b, '已连接服务器')
    check('同一设备保留 PIN、免同意名单，交接完成后清理 A', saved(f) && row.hasPin && row.trusted
      && row.trustedControllers.includes(original.ownerId) && configured.trustedControllers.includes(original.ownerId)
      && ids === (await deviceList()).map(d => d.id).sort().join() && !!left && !!joined && left <= joined)
    if (hasMode || 'agentMode' in row) check('移交后的设备报告系统服务模式', row.agentMode === 'service')
    else { console.log('SKIP  设备 API 尚无 agentMode'); results.push({ name: '移交后的 agentMode', skipped: true }) }
    let stable = true
    for (let i = 0; i < 20; i++) {
      await sleep(1000, undefined, { signal })
      stable &&= (await deviceList()).some(d => d.id === f.id && d.online)
    }
    check('二十秒内 B 一直在线，A 没有重连', stable && log(f.user) === a)

    const consent = await fixture('consent', '', { PRIVATECHAT_AGENT_TEST_SERVICE_CONSENT: 'accept' })
    const asked = await session(consent.id)
    await until(() => log(consent.user).includes('同意窗口打开'), 'A 等待同意')
    consent.go()
    await done(consent)
    await until(() => txt(consent.service, 'service.log').includes('远程会话开始：' + asked.id), 'B 接到补发的同意请求')
    check('A 关闭同意窗口，只有 B 开始这次会话', log(consent.user).includes('同意窗口关闭')
      && !log(consent.user).includes('远程会话开始：' + asked.id))
    await end(asked.id)

    for (const choice of ['decline', 'accept']) {
      const other = await fixture('other-' + choice, '', {
        PRIVATECHAT_AGENT_TEST_CONSOLE_SID: 'S-1-5-21-9-8-7-1002',
        PRIVATECHAT_AGENT_TEST_SERVICE_CONSENT: choice,
        PRIVATECHAT_AGENT_SERVICE_SWITCH: choice === 'accept' ? '1' : '0',
      })
      const expected = choice === 'accept'
      await until(() => log(other.user).includes('上报安装入口：'), '原程序的功能报告')
      const userRow = await online(other.id)
      check('按用户运行时只在入口开放时上报 serviceSwitch（' + choice + '）',
        log(other.user).includes('上报安装入口：' + (expected ? 'serviceSwitch' : '无'))
        && (!hasMode || userRow.agentFeatures?.includes('serviceSwitch') === expected))
      await api('PATCH', '/api/devices/' + other.id, { pin: '246810' })
      other.go()
      await done(other)
      await online(other.id)
      const pin = await session(other.id, '246810')
      const started = () => txt(other.service, 'service.log').includes('远程会话开始：' + pin.id)
      if (expected) await until(started, '当前账户同意 PIN 远程')
      else await until(async () => (await api('GET', '/api/remote/sessions/' + pin.id)).state === 'Ended', '当前账户拒绝 PIN 远程')
      check('另一账户登录时 PIN 远程等本机回答（' + choice + '）', started() === expected
        && txt(other.service, 'service.log').includes('等待当前账户同意：' + pin.id))
      if (expected) await end(pin.id)
    }

    const early = await fixture('early', 'before-payload')
    early.go()
    await until(() => log(early.user).includes('测试交接结果 5'), '取配置前失败')
    check('取配置前失败，A 保持在线和原配对', early.proc.exitCode === null && !log(early.user).includes('已断开服务器')
      && (await online(early.id)).online && config(early.user).DeviceTokenProtected === early.sealed)
    await stop(early.proc)

    const rolled = await fixture('rollback', 'after-payload')
    resumeDirs.push(rolled.user)
    rolled.go()
    await done(rolled)
    await until(() => txt(rolled.user, 'resumed') && log(rolled.user).split('已连接服务器').length >= 3, 'A 重新上线')
    check('回退后新进程用同一设备恢复，自启保留', (await online(rolled.id)).online && log(rolled.user).includes('没装成系统服务')
      && config(rolled.user).DeviceTokenProtected === rolled.sealed && fs.existsSync(path.join(rolled.user, 'autostart-enabled'))
      && !fs.existsSync(path.join(rolled.user, 'switch-pending.json')))

    const stuck = await fixture('stuck', 'stuck')
    resumeDirs.push(stuck.user)
    stuck.go()
    await done(stuck)
    const stoppedPid = Number(txt(path.join(stuck.service, 'service-state'), 'installed'))
    await until(() => {
      try { process.kill(stoppedPid, 0); return false } catch (error) { return error.code === 'ESRCH' }
    }, '开发服务进程结束')
    const priorConnections = log(stuck.user).split('已连接服务器').length
    const restarted = stuck.launch('', { PRIVATECHAT_AGENT_TEST_SWITCH: '' })
    await until(() => restarted.exitCode !== null, '服务仍有登记，普通启动退出')
    check('没有本次交接凭证时，已停止的服务仍阻止普通启动', restarted.exitCode === 0
      && log(stuck.user).split('已连接服务器').length === priorConnections && config(stuck.user).DeviceTokenProtected === stuck.sealed
      && fs.existsSync(path.join(stuck.user, 'autostart-enabled')) && !!txt(stuck.user, 'switch-pending.json'))

    await stop(restarted)

    const stopped = await fixture('stopped', 'stop-before-connect')
    resumeDirs.push(stopped.user)
    stopped.go()
    await done(stopped)
    await until(() => txt(stopped.user, 'resumed') && log(stopped.user).split('已连接服务器').length >= 3,
      '已停止的开发服务让原设备上线')
    check('本次交接尚未联网，服务停止后原设备自行上线', (await online(stopped.id)).online
      && config(stopped.user).DeviceTokenProtected === stopped.sealed && !!txt(stopped.user, 'switch-pending.json')
      && fs.existsSync(path.join(stopped.user, 'autostart-enabled')))

    const lost = await fixture('lost', 'after-save-no-result', { PRIVATECHAT_AGENT_TEST_SWITCH_UPDATE: 'after' }, proxy.url)
    const beforeUpdate = proxy.state.manifestHits
    const newer = await (await fetch(proxy.url + '/downloads/PrivateChat.Agent.json', { signal: AbortSignal.any([AbortSignal.timeout(10000), ...(signal ? [signal] : [])]) })).json()
    lost.go()
    await done(lost)
    check('回执丢失，从本次提交恢复并清理', saved(lost) && (await online(lost.id)).online)
    check('有新版清单时，退出中的 A 不再进入安装或换包', newer.version !== '0.0.1' && log(lost.user).includes('交接后检查更新：正在交给系统服务')
      && proxy.state.manifestHits === beforeUpdate + 1 && !log(lost.user).includes('开始下载'))

    proxy.state.nextManifestGate = new Promise(resolve => { releaseManifest = resolve })
    const previousHits = proxy.state.manifestHits
    const busy = await fixture('busy', '', { PRIVATECHAT_AGENT_TEST_SWITCH_UPDATE: '1' }, proxy.url)
    await until(() => proxy.state.manifestHits > previousHits, '手动检查正在等清单')
    busy.go()
    await until(() => log(busy.user).includes('测试交接结果 5'), '检查更新时拒绝移交')
    releaseManifest()
    await until(() => log(busy.user).includes('手动检查结果'), '检查更新结束')
    check('手动检查持锁时拒绝切换，A 在线、自启和配对都在', busy.proc.exitCode === null
      && log(busy.user).includes('正在检查或安装更新，请稍后再试') && !log(busy.user).includes('已断开服务器')
      && (await online(busy.id)).online && config(busy.user).DeviceTokenProtected === busy.sealed
      && !fs.existsSync(path.join(busy.user, 'switch-pending.json')))
  } finally {
    releaseManifest?.()
    signal?.removeEventListener('abort', closeViewer)
    await browser?.close()
    proxy.close()
    for (const dir of resumeDirs) {
      touch(path.join(dir, 'stop-resumed'))
      const pid = Number(txt(dir, 'resumed'))
      if (pid) await until(() => {
        try { process.kill(pid, 0); return false } catch (error) { return error.code === 'ESRCH' }
      }, '重开的测试进程结束')
    }
  }
}
