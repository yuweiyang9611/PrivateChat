// node web/e2e/call-audio-lab.cjs
// 两个独立的 Chromium 上下文，合成音频直接互通。仅测浏览器的冗余编码开销与补偿，
// 不使用应用服务器或真实 Cloudflare，不能据此判定 SFU 是否转发 RED。全程不访问麦克风。
const { chromium } = require('playwright')
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))

async function pair(browser, mode) {
  const red = mode === 'red'
  const sender = await browser.newPage()
  const receiver = await browser.newPage()
  const cdp = await receiver.context().newCDPSession(receiver)
  const shape = loss => cdp.send('Network.emulateNetworkConditionsByRule', { offline: false,
    matchedNetworkConditions: [{ urlPattern: '', packetLoss: loss, latency: 60, downloadThroughput: -1, uploadThroughput: -1 }] })
  await cdp.send('Network.enable')
  await shape(0)
  try {
    for (const page of [sender, receiver]) {
      await page.route('https://lab.invalid/', route => route.fulfill({ contentType: 'text/html', body: '<audio autoplay></audio>' }))
      await page.goto('https://lab.invalid/')
      await page.evaluate(() => {
        const pc = window.pc = new RTCPeerConnection({ iceServers: [] })
        window.local = async () => {
          await pc.setLocalDescription()
          if (pc.iceGatheringState !== 'complete') await new Promise((resolve, reject) => {
            const timeout = setTimeout(() => reject(new Error('ICE gather timeout')), 5000)
            pc.onicegatheringstatechange = () => {
              if (pc.iceGatheringState === 'complete') { clearTimeout(timeout); resolve() }
            }
          })
          return pc.localDescription.toJSON()
        }
      })
    }
    const offer = await sender.evaluate(async preferRed => {
      const audio = window.audio = new AudioContext({ sampleRate: 48000 })
      const dst = audio.createMediaStreamDestination()
      const tone = audio.createOscillator()
      tone.frequency.value = 340
      tone.connect(dst)
      tone.start()
      await audio.resume()
      const tx = window.pc.addTransceiver(dst.stream.getAudioTracks()[0], { direction: 'sendonly' })
      const codecs = RTCRtpSender.getCapabilities('audio').codecs
      const byType = name => codecs.filter(c => c.mimeType.toLowerCase() === 'audio/' + name)
      if (preferRed && !byType('red').length) return null
      tx.setCodecPreferences([...(preferRed ? byType('red') : []), ...byType('opus')])
      return window.local()
    }, red)
    if (!offer) { console.log('SKIP  此浏览器未提供 audio/red'); return }
    const answer = await receiver.evaluate(async ({ sdp, red }) => {
      window.pc.ontrack = e => { document.querySelector('audio').srcObject = new MediaStream([e.track]) }
      await window.pc.setRemoteDescription(sdp)
      if (red) {
        const codecs = RTCRtpReceiver.getCapabilities('audio').codecs
        const byType = name => codecs.filter(c => c.mimeType.toLowerCase() === 'audio/' + name)
        window.pc.getTransceivers()[0].setCodecPreferences([...byType('red'), ...byType('opus')])
      }
      return window.local()
    }, { sdp: offer, red })
    // 只在两端都由实验控制时模拟不请求带内纠错的接收者，应用代码不改写 SDP。
    if (mode === 'no-fec') answer.sdp = answer.sdp.replaceAll('useinbandfec=1', 'useinbandfec=0')
    console.log(JSON.stringify({ mode, redInAnswer: /a=rtpmap:\d+ red\//i.test(answer.sdp),
      fecInAnswer: answer.sdp.includes('useinbandfec=1') }))
    await sender.evaluate(sdp => window.pc.setRemoteDescription(sdp), answer)
    await receiver.waitForFunction(() => window.pc.connectionState === 'connected', null, { timeout: 10000 })
    const read = async () => {
      const sent = await sender.evaluate(async () => {
        const stats = await window.pc.getStats()
        const out = [...stats.values()].find(s => s.type === 'outbound-rtp')
        return { bytes: out.bytesSent, codec: stats.get(out.codecId)?.mimeType }
      })
      const received = await receiver.evaluate(async () => {
        const stats = await window.pc.getStats()
        const s = [...stats.values()].find(v => v.type === 'inbound-rtp')
        return { samples: s.totalSamplesReceived, concealed: s.concealedSamples, lost: s.packetsLost,
          packets: s.packetsReceived, time: s.timestamp, delay: s.jitterBufferDelay, emitted: s.jitterBufferEmittedCount }
      })
      return { ...sent, ...received }
    }
    for (const loss of [0, 5, 10, 20]) {
      await shape(loss)
      await sleep(2000)
      const a = await read()
      await sleep(6000)
      const b = await read()
      if (!(b.packets > a.packets) || (loss && !(b.lost > a.lost))) throw new Error('无有效音频或未观测到预期丢包')
      if (red && b.codec?.toLowerCase() !== 'audio/red') { console.log('SKIP  已请求 RED 但发送统计无法确认，实际报告 ' + b.codec); return }
      const ratio = (k, d, factor) => b[d] > a[d] && Number.isFinite(b[k] - a[k]) ? Math.round((b[k] - a[k]) * factor / (b[d] - a[d])) : null
      console.log(JSON.stringify({ mode, codec: b.codec, loss, received: b.packets - a.packets, lost: b.lost - a.lost,
        kbps: ratio('bytes', 'time', 8), concealPermille: ratio('concealed', 'samples', 1000),
        bufferMs: ratio('delay', 'emitted', 1000) }))
    }
  } finally {
    await sender.context().close()
    await receiver.context().close()
  }
}

;(async () => {
  const browser = await chromium.launch({ args: ['--autoplay-policy=no-user-gesture-required', '--allow-loopback-in-peer-connection', '--disable-features=WebRtcHideLocalIpsWithMdns'] })
  try {
    for (const mode of ['no-fec', 'opus', 'red']) await pair(browser, mode)
  } finally {
    await browser.close()
  }
})().catch(e => { console.error(e); process.exitCode = 1 })
