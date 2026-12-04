#!/usr/bin/env node
// 给被控端 exe 附上发布签名（格式见 src/PrivateChat.Agent.Core/ReleaseSignature.cs）。只在开发者的笔记本上跑：私钥不进仓库、不上服务器。
// 默认签第 2 版：ECDSA P-256 + ML-DSA-87 双签名。要 Node 24 以上（自带的 OpenSSL 3.5 才有 ML-DSA）。
//   node tools/sign-agent-release.mjs <exe> <版本号> [--key primary|backup|<pem 文件>] [--key-id N]
//                                     [--pq-key primary|backup|<pem 文件>] [--pq-key-id N] [--format v2|v1] [--test-key]
// 默认钥匙（都在 %USERPROFILE%\.privatechat\ 里）：
//   ECDSA：agent-release-primary.pem（0 号）；backup 是 agent-release-backup.pem（1 号，离线备份，平时不用）。
//   ML-DSA：agent-release-mldsa-primary.pem（0 号）；backup 是 agent-release-mldsa-backup.pem（1 号）。
//   ML-DSA 的钥匙用 tools/new-agent-release-mldsa-key.mjs 生成。--pq-key 不写就跟着 --key 走（primary 配 primary、backup 配 backup）。
// --format v1：只签第 1 版（只有 ECDSA）。只给过渡用的那一个版本：0.8.18 及以前装成服务的电脑只认第 1 版，
//   它们得先升级到一个认得第 2 版、自己又是第 1 版签的版本，之后的版本才能用第 2 版签（见 docs/DESIGN.md"发布签名"）。
// 签之前核对用到的钥匙的公钥都编在 ReleaseSignature.cs 里（不然签出来的程序谁都不认）；--test-key 跳过这一步（单元测试的样本用临时钥匙签）。
// 已经签过的文件（第 1 版或第 2 版）先去掉旧签名再签。最后打印清单（版本、签好的文件的 SHA-256、大小），和服务器上 PrivateChat.Agent.json 一个格式。
import { createHash, createPrivateKey, createPublicKey, sign, verify } from 'node:crypto'
import { readFileSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const MAGIC_V1 = 'PCSIGN01'
const MAGIC_V2 = 'PCSIGN02'
const DOMAIN_V1 = 'PrivateChat.Agent release v1\n'
const DOMAIN_V2 = 'PrivateChat.Agent release v2\n'
const ECDSA_BYTES = 64
const MLDSA_BYTES = 4627
const V1_FOOTER = 12
const V2_FOOTER = 16

const args = process.argv.slice(2)
const option = (name) => {
  const i = args.indexOf(name)
  return i >= 0 ? args.splice(i, 2)[1] : undefined
}
const flag = (name) => {
  const i = args.indexOf(name)
  return i >= 0 ? (args.splice(i, 1), true) : false
}
const keyOption = option('--key') ?? 'primary'
const keyIdOption = option('--key-id')
const pqKeyOption = option('--pq-key')
const pqKeyIdOption = option('--pq-key-id')
const format = option('--format') ?? 'v2'
const testKey = flag('--test-key')
const [exe, version] = args
const usage = '用法：node tools/sign-agent-release.mjs <exe> <版本号，如 0.9.0> [--key primary|backup|文件] [--key-id N] [--pq-key primary|backup|文件] [--pq-key-id N] [--format v2|v1] [--test-key]'
if (!exe || !version || !/^\d+\.\d+(\.\d+){0,2}$/.test(version) || !['v1', 'v2'].includes(format)) {
  console.error(usage)
  process.exit(2)
}
const v2 = format === 'v2'
const named = { primary: 0, backup: 1 }
const keyFile = keyOption in named ? join(homedir(), '.privatechat', `agent-release-${keyOption}.pem`) : keyOption
const keyId = keyIdOption !== undefined ? Number(keyIdOption) : (named[keyOption] ?? 0)
const pqOption = pqKeyOption ?? (keyOption in named ? keyOption : undefined)
if (v2 && pqOption === undefined) {
  console.error('--key 给的是文件时，ML-DSA 的钥匙也要用 --pq-key 指定')
  process.exit(2)
}
const pqKeyFile = v2 ? (pqOption in named ? join(homedir(), '.privatechat', `agent-release-mldsa-${pqOption}.pem`) : pqOption) : undefined
const pqKeyId = pqKeyIdOption !== undefined ? Number(pqKeyIdOption) : (named[pqOption] ?? 0)
for (const id of v2 ? [keyId, pqKeyId] : [keyId]) {
  if (!Number.isInteger(id) || id < 0 || id > 255) {
    console.error(`钥匙编号不对：${id}`)
    process.exit(2)
  }
}

const ecdsaKey = createPrivateKey(readFileSync(keyFile))
if (ecdsaKey.asymmetricKeyType !== 'ec' || ecdsaKey.asymmetricKeyDetails?.namedCurve !== 'prime256v1') throw new Error(`${keyFile} 不是 ECDSA P-256 私钥`)
const ecdsaPublic = createPublicKey(ecdsaKey)
let mlDsaKey, mlDsaPublic
if (v2) {
  mlDsaKey = createPrivateKey(readFileSync(pqKeyFile))
  if (mlDsaKey.asymmetricKeyType !== 'ml-dsa-87') throw new Error(`${pqKeyFile} 不是 ML-DSA-87 私钥`)
  mlDsaPublic = createPublicKey(mlDsaKey)
}

if (!testKey) {
  // 公钥原样（SPKI Base64）出现在 ReleaseSignature.cs 里才签：防止拿错钥匙、或者 ML-DSA 的公钥还没填进去就发布
  const source = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), '../src/PrivateChat.Agent.Core/ReleaseSignature.cs'), 'utf8')
  for (const [name, key] of v2 ? [['ECDSA', ecdsaPublic], ['ML-DSA', mlDsaPublic]] : [['ECDSA', ecdsaPublic]]) {
    if (!source.includes(`"${key.export({ type: 'spki', format: 'der' }).toString('base64')}"`)) {
      console.error(`${name} 钥匙的公钥不在 src/PrivateChat.Agent.Core/ReleaseSignature.cs 里：签出来的程序不会认它。先把公钥填进去（或者拿对钥匙）。`)
      process.exit(1)
    }
  }
}

let data = readFileSync(exe)
// 去掉已有的签名（第 1 版、第 2 版都认；格式不对就停下，不猜）
for (;;) {
  const magic = data.length >= 8 ? data.subarray(data.length - 8).toString('latin1') : ''
  let trailer
  if (magic === MAGIC_V1 && data.length >= V1_FOOTER) {
    trailer = data.readUInt16LE(data.length - V1_FOOTER) + ECDSA_BYTES + V1_FOOTER
  } else if (magic === MAGIC_V2 && data.length >= V2_FOOTER) {
    const at = data.length - V2_FOOTER
    trailer = data.readUInt16LE(at) + data.readUInt16LE(at + 2) + data.readUInt16LE(at + 4) + V2_FOOTER
  } else {
    break
  }
  if (trailer > data.length) throw new Error('文件末尾的旧签名坏了，没法去掉')
  data = data.subarray(0, data.length - trailer)
}

const versionBytes = Buffer.from(version, 'utf8')
let signed
if (v2) {
  // 两个签名签同一段内容："PrivateChat.Agent release v2\n{版本号}\n" + 原 exe 的 SHA-512
  const message = Buffer.concat([Buffer.from(`${DOMAIN_V2}${version}\n`, 'utf8'), createHash('sha512').update(data).digest()])
  const ecdsaSignature = sign('sha256', message, { key: ecdsaKey, dsaEncoding: 'ieee-p1363' })
  const mlDsaSignature = sign(null, message, mlDsaKey) // 纯 ML-DSA，上下文为空
  if (ecdsaSignature.length !== ECDSA_BYTES) throw new Error(`ECDSA 签名长度不对：${ecdsaSignature.length}`)
  if (mlDsaSignature.length !== MLDSA_BYTES) throw new Error(`ML-DSA 签名长度不对：${mlDsaSignature.length}`)
  // 签完自己先验一遍
  if (!verify('sha256', message, { key: ecdsaPublic, dsaEncoding: 'ieee-p1363' }, ecdsaSignature) || !verify(null, message, mlDsaPublic, mlDsaSignature))
    throw new Error('签完自己验不过')
  // 版本号 | ECDSA 签名 | ML-DSA 签名 | 三个长度（各 2 字节小端）| ECDSA 钥匙编号 | ML-DSA 钥匙编号 | "PCSIGN02"
  const footer = Buffer.alloc(V2_FOOTER)
  footer.writeUInt16LE(versionBytes.length, 0)
  footer.writeUInt16LE(ecdsaSignature.length, 2)
  footer.writeUInt16LE(mlDsaSignature.length, 4)
  footer.writeUInt8(keyId, 6)
  footer.writeUInt8(pqKeyId, 7)
  footer.write(MAGIC_V2, 8, 'latin1')
  signed = Buffer.concat([data, versionBytes, ecdsaSignature, mlDsaSignature, footer])
} else {
  const message = Buffer.concat([Buffer.from(`${DOMAIN_V1}${version}\n`, 'utf8'), createHash('sha256').update(data).digest()])
  const signature = sign('sha256', message, { key: ecdsaKey, dsaEncoding: 'ieee-p1363' })
  if (signature.length !== ECDSA_BYTES) throw new Error(`签名长度不对：${signature.length}`)
  if (!verify('sha256', message, { key: ecdsaPublic, dsaEncoding: 'ieee-p1363' }, signature)) throw new Error('签完自己验不过')
  const tail = Buffer.alloc(V1_FOOTER)
  tail.writeUInt16LE(versionBytes.length, 0)
  tail.writeUInt8(keyId, 2)
  tail.writeUInt8(1, 3)
  tail.write(MAGIC_V1, 4, 'latin1')
  signed = Buffer.concat([data, versionBytes, signature, tail])
}
writeFileSync(exe, signed)
console.log(JSON.stringify({ version, sha256: createHash('sha256').update(signed).digest('hex'), size: signed.length }))
