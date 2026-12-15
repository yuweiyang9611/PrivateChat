// E2E_CALL_MATRIX=1。仅在本地假 SFU 上使用合成媒体。接收浏览器施加网络限制，
// 不改线上编码器。固定摄像头背景流；采样用麦克风轨道 ID，避免把电脑声音算进语音。
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))

function makeMeasurement(page, cdp, voiceSelector, screenSelector, check) {
  const shape = (packetLoss = 0, downloadThroughput = -1, latency = 0) =>
    cdp.send('Network.emulateNetworkConditionsByRule', { offline: false, matchedNetworkConditions: [
      { urlPattern: '', latency, downloadThroughput, uploadThroughput: -1, packetLoss, packetQueueLength: 100 },
    ] })
  const read = () => page.evaluate(async ([voice, screen]) => {
    const report = await window.__receiver.getStats()
    const inbound = [...report.values()].filter(s => s.type === 'inbound-rtp')
    const micId = document.querySelector(voice)?.srcObject?.getAudioTracks()[0]?.id
    const screenId = document.querySelector(screen + ' video')?.srcObject?.getVideoTracks()[0]?.id
    const mic = inbound.find(s => s.kind === 'audio' && micId && s.trackIdentifier === micId)
    if (!mic) throw new Error('无法按轨道区分语音与电脑声音')
    const video = inbound.find(s => s.kind === 'video' && screenId && s.trackIdentifier === screenId)
    const codec = report.get(mic.codecId)
    return {
      id: mic.id, voiceCodec: codec?.mimeType, fecNegotiated: codec?.sdpFmtpLine?.includes('useinbandfec=1') ?? null,
      received: mic.packetsReceived, lost: mic.packetsLost, samples: mic.totalSamplesReceived,
      concealed: mic.concealedSamples, delay: mic.jitterBufferDelay, emitted: mic.jitterBufferEmittedCount,
      screenId: video?.id, frames: video?.framesDecoded, freeze: video?.totalFreezesDuration,
      nack: video?.nackCount, bytes: video?.bytesReceived, time: mic.timestamp,
    }
  }, [voiceSelector, screenSelector])

  return async profile => {
    for (const [mode, loss, bytes] of [
      ['clean', 0, -1], ['loss5', 5, -1], ['loss10', 10, -1], ['loss20', 20, -1],
      ['limited', 0, 75000], ['burst', 0, -1],
    ]) {
      try {
        await shape(loss, bytes, 100)
        await sleep(2500)
        const a = await read()
        if (mode === 'burst') {
          await shape(100, bytes, 100)
          await sleep(1200)
          await shape(0, bytes, 100)
        }
        await sleep(mode === 'burst' ? 4800 : 6000)
        const b = await read()
        const diff = k => Number.isFinite(a[k]) && Number.isFinite(b[k]) ? b[k] - a[k] : null
        const ratio = (n, d, factor) => n !== null && d > 0 ? Math.round(n * factor / d) : null
        const lost = diff('lost')
        const received = diff('received')
        const elapsed = diff('time')
        const result = {
          profile, mode, voiceCodec: b.voiceCodec, fecNegotiated: b.fecNegotiated,
          received, lost, concealPermille: ratio(diff('concealed'), diff('samples'), 1000),
          bufferMs: ratio(diff('delay'), diff('emitted'), 1000),
          screenKbps: ratio(diff('bytes'), elapsed, 8), frames: diff('frames'),
          freezeMs: ratio(diff('freeze'), 1, 1000), nack: diff('nack'),
        }
        // 静止画面、浏览器没有给出的统计都保留原值。只验证实验真的施加了网络条件和收包连续性。
        check('弱网采样 ' + profile + '/' + mode, a.id === b.id && received > 0 &&
          (!loss || lost > 0) && (profile === 'off' ? !b.screenId : !!b.screenId && b.screenId === a.screenId), result)
      } finally {
        await shape()
        await sleep(1200)
      }
    }
  }
}
module.exports = { makeMeasurement }
