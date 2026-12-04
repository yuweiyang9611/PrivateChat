#!/usr/bin/env node
// 生成被控端发布签名用的 ML-DSA-87 钥匙（后量子第 2 期，见 src/PrivateChat.Agent.Core/ReleaseSignature.cs）。只在开发者的笔记本上跑，要 Node 24 以上。
//   node tools/new-agent-release-mldsa-key.mjs <私钥 pem 文件>
// 平时用的放 %USERPROFILE%\.privatechat\agent-release-mldsa-primary.pem，离线备份是 agent-release-mldsa-backup.pem（和 ECDSA 的钥匙放一起）。
// 私钥写成 PKCS#8 PEM，文件已经有了就停下（不覆盖）。屏幕上只打印公钥（SPKI，Base64）：把它贴进 ReleaseSignature.cs 的 MlDsaKeys 对应的位置。
// 私钥不打印、不进仓库、不上服务器。
import { generateKeyPairSync } from 'node:crypto'
import { writeFileSync } from 'node:fs'

const [out] = process.argv.slice(2)
if (!out) {
  console.error('用法：node tools/new-agent-release-mldsa-key.mjs <私钥 pem 文件>')
  process.exit(2)
}
const { publicKey, privateKey } = generateKeyPairSync('ml-dsa-87')
// wx：文件已经有了就报错，不会把一把在用的钥匙盖掉
writeFileSync(out, privateKey.export({ type: 'pkcs8', format: 'pem' }), { flag: 'wx', mode: 0o600 })
console.error(`私钥已写到 ${out}（别给任何人、别进仓库）。下面一行是公钥，贴进 ReleaseSignature.cs 的 MlDsaKeys：`)
console.log(publicKey.export({ type: 'spki', format: 'der' }).toString('base64'))
