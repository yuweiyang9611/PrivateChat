# PrivateChat · 家庭私有通讯平台设计稿

| | |
|---|---|
| 版本 | v0.4 |
| 日期 | 2026-11-11 |
| 状态 | M0–M5 已实现，M6 进行中（搜索已完成）；文档随代码更新 |
| 技术栈 | .NET 11 · ASP.NET Core · SignalR · PostgreSQL 17 · Cloudflare Realtime · Vue 3 · TypeScript · Element Plus · Docker Compose |

---

## 0. 结论先行

1. **后端做成模块化单体**：一个 ASP.NET Core 11 进程承载 REST、SignalR、WebSocket 中继和后台媒体任务；前端静态文件由 nginx 托管。家庭规模不需要微服务，但代码按功能"垂直切片"组织，将来拆得开。
2. **音视频通话/会议用 Cloudflare Realtime SFU + TURN**：媒体 100% 走 Cloudflare，家里不跑媒体服务器、不开任何 UDP 端口；.NET 负责房间编排（调用会话 / 轨道 API）和通话记录。
3. **远程控制必须有原生 Agent**：浏览器只能共享屏幕，无法注入键鼠。用 .NET 写 Windows 被控端 Agent（被控电脑都是 Windows）；传输先走服务器 WebSocket 中继（443 一个端口通吃、不怕 NAT），浏览器用 WebCodecs 解码。Agent 进程内截屏（桌面复制，不能用时 GDI）、用 Media Foundation 的 H.264 编码器编码（显卡的硬件编码器，不能用时 Windows 自带的软件编码器；两样新的都要这台电脑上探测验证过才用），单个 exe，不带外部程序。
4. **存储用本地磁盘卷 + 内容寻址 Blob 表**：聊天附件、网盘文件、动态图片三处引用同一份数据，按 SHA-256 去重；通过 `IBlobStore` 抽象，日后可换 S3。
5. **前端一套 Vue 3 + TS 代码**覆盖桌面浏览器和手机 PWA（可安装、可推送），后期如需后台来电再用 Capacitor 套壳。
6. **入口走 Cloudflare Zero Trust**：服务器不开任何入站端口，cloudflared 建出站隧道，TLS 在 Cloudflare 边缘终结，Cloudflare Access 做身份门禁，应用直接信任 Access 签发的身份、不再维护密码。nginx 托管前端静态文件并反代 API。必需容器 4 个（cloudflared、web、api、postgres），`docker compose up -d` 一键。

---

## 1. 目标与范围

### 1.1 使用场景

- 一个家庭 5–20 人，可能跨城市 / 跨国；设备混杂：iPhone、安卓、Windows、Mac、长辈的平板。
- 多数成员非技术用户，"安装"门槛要尽量低：浏览器打开即用、添加到主屏幕即可。
- 部署在自家 NAS / 小主机 / 一台云服务器上，由家里的"技术担当"维护。

### 1.2 功能范围与优先级

| 优先级 | 功能 | 说明 |
|---|---|---|
| P0 | 账号、家庭、邀请码、角色 | 关闭公开注册 |
| P0 | 文字 / 图片 / 语音 / 视频 / 文件消息，群聊，已读，撤回，表情回应，引用回复 | 核心 |
| P0 | 离线推送（Web Push）、PWA | 收不到消息就没人用 |
| P1 | 云盘：断点续传上传、目录、共享、回收站、相册时间线 | 与聊天共用存储 |
| P1 | 1:1 音视频通话、多人会议、屏幕共享、常驻"客厅"会议室 | Cloudflare Realtime |
| P2 | 动态（SNS）：发动态、评论、点赞、相册、那年今天 | 家庭朋友圈 |
| P2 | 远程控制（被控端为 Windows） | 帮爸妈修电脑 |
| P3 | WebDAV 挂载、搜索、长辈模式、原生 App 壳 | 打磨 |

### 1.3 明确不做

- **端到端加密**：服务器是自家的，且缩略图、转码、搜索都需要明文。后期可为 1:1 对话单独加 MLS，架构不排斥。
- 公开注册、多租户、商业化。
- 自研 SFU、自研 TURN、自研视频编解码。
- 横向扩展：单机即可。SignalR 若将来多实例只需加 Redis backplane，协议不变。

---

## 2. 技术选型

### 2.1 总表

| 层 | 选择 | 理由 | 备选 |
|---|---|---|---|
| 运行时 | .NET 11（STS，支持到 2028-11） | 本机已装 SDK 11.0.100 | .NET 10（LTS） |
| Web 框架 | ASP.NET Core MVC Controller（`[ApiController]` + 特性路由）+ SignalR | 按资源分组清晰，自动模型校验、过滤器做统一异常与审计；实时推送内置 | Minimal API |
| ORM / 数据库 | EF Core 10 + PostgreSQL 17 | JSONB 存消息载荷；`pg_trgm` 做中文子串搜索；只要一个容器 | SQLite（并发写弱）、MySQL |
| 对象存储 | 本地磁盘卷 + 内容寻址 + `IBlobStore` 抽象 | 零额外组件，ffmpeg 直接读，备份就是拷目录 | S3 兼容（Garage / RustFS / 云 OSS） |
| 大文件上传 | tus 协议（`tusdotnet` + `tus-js-client`） | 断点续传，手机弱网必需 | 自研分片 |
| 媒体处理 | ffmpeg（容器内）+ Magick.NET | 视频转码 / 封面；HEIC → JPEG、EXIF 方向 | ImageSharp（商用授权限制） |
| 音视频 | Cloudflare Realtime（SFU + TURN，REST API 编排） | 媒体 100% 走 Cloudflare，家里零媒体端口、零媒体带宽；每月前 1 TB 免费 | LiveKit 自建（需公网端口或 WARP）、RealtimeKit 托管 SDK |
| 远程控制 | 自研 .NET Agent + WebSocket 中继 + 浏览器 WebCodecs 解码 | 全程走 443，无 NAT 问题 | RustDesk 自托管（兜底）、WebRTC P2P（v3） |
| 推送 | Web Push（VAPID） | iOS 16.4+ / Android / 桌面全覆盖，无需厂商通道 | Capacitor 原生推送（后期） |
| 认证 | Cloudflare Access 签发的身份（JWT 头）→ 应用按邮箱自动建号；Agent 用 Access 服务令牌 + 应用设备令牌 | 身份、验证码、多因素都交给 Cloudflare，应用不存密码 | 应用内密码登录（局域网直连备用） |
| API 契约 | 内置 OpenAPI + Scalar → `openapi-typescript` / `openapi-fetch` | 端到端类型安全 | 手写 DTO |
| 前端 | Vue 3.5 + TypeScript 5 + Vite 7 + Pinia + Vue Router + VueUse | 用户指定 | — |
| UI 库 | Element Plus + Tailwind CSS 4 | 组件全、中文文档与社区成熟、unplugin 按需自动导入 | Naive UI |
| 本地缓存 | Dexie（IndexedDB） | 消息离线缓存、冷启动秒开 | — |
| PWA | vite-plugin-pwa | 手机"安装"、推送、Share Target | Capacitor（后期套壳） |
| 入口 | Cloudflare Tunnel（cloudflared）+ Cloudflare Access | 零入站端口、零证书管理、自带 WAF 与身份门禁 | Caddy / Traefik 自签证书直连 |
| 前端托管 / 反代 | nginx | 静态文件 + 反代 API / SignalR；内网明文 HTTP，TLS 在 Cloudflare 边缘 | Caddy |
| 部署 | Docker Compose（4 个必需容器） | 一键 | k3s（过度） |

### 2.2 三个关键决策

#### 决策 A：音视频用 Cloudflare Realtime SFU，不自建

| 方案 | 优点 | 缺点 | 结论 |
|---|---|---|---|
| 浏览器 P2P mesh | 零服务端 | N 人会议每人要上传 N−1 路，手机 4 人就卡；无法录制 | 仅适合 1:1，不选 |
| **Cloudflare Realtime**（SFU + TURN） | 媒体 100% 走 Cloudflare 任播网络，家里零媒体端口、零媒体带宽；与 Tunnel / Access 同一个账号；每月前 1 TB 免费 | 没有"房间"概念，要自己编排会话与轨道；无服务端录制；产品较新 | **选** |
| LiveKit 自建 | 功能最全、SDK 成熟 | 媒体 UDP 过不了 Cloudflare 隧道，必须开公网端口或让家人装 WARP，与"全走 Cloudflare"冲突 | 不选 |
| Jitsi Meet | 功能全 | 5+ 容器，同样要开媒体端口 | 不选 |
| RealtimeKit（Cloudflare 托管 SDK） | 几乎不用写通话代码 | 按分钟计费、UI 难深度定制 | 备选 |

.NET 侧做的事：按参与者创建 Cloudflare 会话、转发 SDP、增删轨道、签发 TURN 凭据、维护房间与参与者状态并经 SignalR 广播。浏览器只用原生 `RTCPeerConnection`，App Secret 永远不下发。

#### 决策 B：存储用本地磁盘 + 内容寻址，不上对象存储

- MinIO 社区版 2025 年起转为仅提供源码、不再发布预编译二进制与镜像，已不是"随手拉一个"的组件；Garage / RustFS / SeaweedFS 可用，但对家庭场景是多余的一层。
- 家庭规模（几百 GB 到几 TB 照片视频）一块盘或 NAS 卷足够，备份就是 rsync / restic 一个目录。
- 代码里定义 `IBlobStore`（Put / OpenRead / Delete / Exists），v1 实现 `FileSystemBlobStore`，路径为 `/data/blobs/{sha256 前 2 位}/{次 2 位}/{sha256}`；将来 `S3BlobStore` 可无痛替换。
- 所有媒体按 SHA-256 去重，形成"**一份存储，三处引用**"：同一张照片在聊天里发过、又放进网盘、又发了动态，磁盘上只有一份。

#### 决策 C：远程控制用"Agent + 服务器中继"，不用 P2P，也不可能纯浏览器

- 浏览器只能 `getDisplayMedia` 共享屏幕，**无法注入键鼠**，所以被控端必须装原生程序。
- WebRTC P2P 需要 STUN / TURN；国内手机网络多为对称 NAT / CGNAT，大概率还是要走 TURN 中继。既然都要中继，不如直接用自家服务器做 WebSocket 中继：**443 一个端口通吃**，穿墙无忧，实现最简单。
- 视频流：Agent 产出 H.264 Annex-B 裸流 → WebSocket → 浏览器 `VideoDecoder`（WebCodecs）→ canvas。局域网延迟 <100 ms，公网 150–300 ms，足够"帮爸妈点鼠标、装软件"。
- 分三步走：v1 进程内 GDI 截屏 + Media Foundation 软件 H.264 编码（Windows 自带，关键帧可按需，单文件 exe），以当前用户运行；v2 桌面复制 + 硬件编码、SYSTEM 服务解决 UAC / 锁屏；v3 可选 WebRTC P2P 再降延迟。
  （桌面复制 + 硬件编码后来提前做了：GDI 截屏一帧就要十几到三十毫秒，是卡的大头。探测验证过才用、出错就退回 GDI / 软件编码器，见 4.8 的"截屏和编码器怎么选"；v2 剩下 SYSTEM 服务。）
  （原计划 v1 用 ffmpeg 子进程；实测 Media Foundation 编码 1080p 每帧 2–3 ms，省掉随包分发 100 MB 的 ffmpeg 和 GPL 的 libx264，就直接做了进程内。）
- RustDesk 自托管作为过渡与兜底（compose 里一个可选 profile），网页里记录成员的 RustDesk ID 一键唤起。
- 入口换成 Cloudflare Tunnel 后这个选择更顺：隧道只代理 HTTP / WebSocket，中继方案原样可用；WebRTC P2P 反而要另开端口。
- 后来（被控端 0.8.0）加了第二条线路：中继方案的画面要在家里的宽带上来回绕，实际用起来慢。画面和声音可以改经 Cloudflare Realtime（通话已经在用的 SFU）从被控端直接到浏览器，走 UDP、不回家里；键鼠等控制帧仍走中继。走哪条线路由用户选（默认新的这条），两条之间不自动互换。服务器照样不用开端口。见 4.8 的"快速线路"。

---

## 3. 总体架构

### 3.1 组件图

```mermaid
flowchart LR
  subgraph clients["家庭成员设备"]
    web["Vue 3 PWA<br/>桌面 / 手机浏览器"]
    agent["远程控制 Agent<br/>.NET 11 托盘程序"]
  end
  subgraph cf["Cloudflare"]
    edge["边缘：TLS 终结 · WAF<br/>Access 身份门禁"]
    rt["Realtime SFU + TURN<br/>通话媒体"]
  end
  subgraph host["家庭服务器 · docker compose（零入站端口）"]
    cfd["cloudflared<br/>出站隧道"]
    nginx["nginx<br/>静态前端 · 反代"]
    api["PrivateChat.Api<br/>REST · SignalR · WS 中继<br/>后台媒体任务 · 通话编排"]
    pg[("PostgreSQL 17")]
    blobs[("Blob 卷<br/>/data/blobs · /data/derived")]
  end
  web -- "HTTPS / WSS" --> edge
  agent -- "HTTPS / WSS + 服务令牌" --> edge
  web -- "WebRTC 媒体" --> rt
  edge -- "隧道（由服务器出站建立）" --> cfd
  cfd --> nginx
  nginx -- "/api /hubs /ws /s" --> api
  api -. "REST：会话 / 轨道 / TURN 凭据（出站）" .-> rt
  api --> pg
  api --> blobs
```

### 3.2 运行时组件

| 组件 | 容器 | 职责 |
|---|---|---|
| Cloudflare 边缘 | 无（云端） | TLS 终结、证书、WAF、Access 身份门禁；服务器不需要任何证书 |
| Cloudflare Realtime | 无（云端） | SFU + TURN，通话媒体不进家庭网络；api 通过 REST 创建会话、增删轨道、签发 TURN 凭据 |
| cloudflared | `cloudflared` | 向 Cloudflare 建出站隧道，把 `chat.example.com` 的流量送到 nginx |
| nginx | `web` | 托管 Vue 静态文件；反代 `/api` `/hubs` `/ws` `/s` 到 api |
| PrivateChat.Api | `api` | REST（Controller）、SignalR、远程控制 WebSocket 中继、通话编排、后台媒体任务（同进程 HostedService） |
| PostgreSQL | `postgres` | 全部结构化数据 |
| 数据卷 | `data` | `/data/blobs` 原件、`/data/derived` 缩略图与转码产物、`/data/keys` 自动生成的密钥、`/data/tus` 上传临时区 |
| Agent | 不在容器内 | 安装在家庭成员电脑上的托盘程序，带 Access 服务令牌经隧道连回服务器 |

### 3.3 三条核心数据流

**发一张照片**

1. 前端用 Web Crypto 流式算出 SHA-256，`POST /api/blobs/precheck`；已存在则秒传拿到 blobId。
2. 否则走 tus 协议分片上传到 `/api/uploads`（断网可续），完成后服务端校验哈希、落盘、写 `blobs` 行。
3. 前端通过 SignalR `SendMessage` 发送消息（带 clientMessageId + blobId）；服务端在事务里给会话 seq +1、写 `messages`，向会话成员广播 `MessageReceived`，离线成员入队 Web Push。
4. 后台任务生成 320 / 1280 缩略图（HEIC 转 WebP），完成后广播 `MessageUpdated` 补齐缩略图字段。

**发起视频通话**

1. A 点"视频" → `POST /api/calls` → 创建 `call_sessions`，SignalR `IncomingCall` + Web Push 让其他成员响铃，60 s 无人接听记为未接。
2. 每个加入者先拿到麦克风 / 摄像头，再 `POST /api/calls/{id}/join`：api 登记参与者并返回 ICE 服务器（含 24 h 有效的 TURN 凭据）；第二个人加入的那一刻算接通。媒体直接到 Cloudflare 的任播节点，不经过家里。
3. 发布：浏览器在"发布连接"上生成 offer → `POST /api/calls/{id}/publish` → api（第一次时先 `sessions/new`）调 `tracks/new` 拿到 answer 回传，写 `call_tracks`，广播 `TrackPublished`。
4. 订阅：其他端收到 `TrackPublished` → `POST /api/calls/{id}/pull`（只给参与者 Id + 轨道名）→ api 换成对方的 Cloudflare 会话去 `tracks/new` → 返回带新轨道的 offer → 浏览器在"订阅连接"上回 answer → `POST /api/calls/{id}/renegotiate`。
5. 挂断、关页面（sendBeacon）或 35 s 没有心跳 → api 强制关闭该参与者的轨道、广播 `ParticipantLeft`；单聊里一方离开即结束，群聊等最后一人离开，结束时在会话里插入一条"通话"消息。

**远程控制爸爸的电脑**

1. 爸爸电脑上的 Agent 带 Cloudflare Access 服务令牌穿过门禁，再用设备令牌连接 `/hubs/agent`（与网页的 `/hubs/chat` 分开：Agent 连着不算爸爸"在线"），上报版本、系统、显示器。
2. 我在"设备"页点"远程控制" → `POST /api/remote/sessions`；服务端校验角色与设备策略，经 SignalR 通知 Agent。
3. Agent 弹窗"XX 请求远程控制（30 s）"，爸爸点同意；或者我输入该设备的无人值守 PIN。
4. 双方各自连接 `/ws/remote/{sessionId}/agent` 与 `/controller`，服务端按消息原样转发（只看模式下丢掉控制端发来的输入帧）；Agent 推 H.264 帧，我这边每解出一帧回一个确认、把鼠标 / 键盘事件发回去。
5. 被控端屏幕顶部有红色常驻条"正在被 XX 远程控制 [断开]"；任一方点结束、或断开超过 30 秒即结束，服务端写审计记录（谁、何时、多久、流量、结束原因）。

---

## 4. 后端设计

### 4.1 代码结构

```
PrivateChat/
├─ PrivateChat.slnx
├─ Directory.Build.props / Directory.Packages.props   # 统一包版本（Central Package Management）
├─ src/
│  ├─ PrivateChat.Api/                 # 唯一的服务进程（模块化单体）
│  │  ├─ Program.cs                    # 组装：AddControllers / MapControllers、Access 认证、SignalR、OpenAPI、tus、HostedService
│  │  ├─ Features/                     # 垂直切片：每个功能自带 Controllers / Hub / Service / Dto
│  │  │  ├─ Auth/            Cloudflare Access 身份映射、局域网密码登录、设备码登录
│  │  │  ├─ Family/          家庭、成员、邀请码、角色
│  │  │  ├─ Chat/            会话、消息、ChatHub、已读、撤回、表情回应
│  │  │  ├─ Calls/           Cloudflare Realtime 会话 / 轨道编排、TURN 凭据、通话记录、"客厅"常驻房间
│  │  │  ├─ Drive/           节点、共享、tus 上传、流式下载、回收站、WebDAV（后期）
│  │  │  ├─ Moments/         动态、评论、点赞、相册、那年今天
│  │  │  ├─ Remote/          设备注册、会话协商、同意流程、WebSocket 中继
│  │  │  ├─ Notifications/   Web Push 订阅与发送、站内通知
│  │  │  └─ Search/          pg_trgm 搜索
│  │  ├─ Domain/             实体与值对象（无框架依赖）
│  │  └─ Infrastructure/     AppDbContext、FileSystemBlobStore、FfmpegMediaProcessor、
│  │                         DbJobQueue、WebPushSender、CloudflareRealtimeClient、CloudflareAccessAuthHandler
│  ├─ PrivateChat.Contracts/           # Api 与 Agent 共享的协议（远程控制帧格式等）
│  └─ PrivateChat.Agent/               # 远程控制 Agent（net11.0-windows，仅 Windows；托盘 + 后台 Worker）
├─ web/                                 # Vue 3 + TS
├─ deploy/                              # docker-compose.yml、nginx.conf、Dockerfile.api / .web、init-env.sh
├─ docs/
└─ tests/
   ├─ PrivateChat.Api.Tests/            # xUnit + Testcontainers（真 Postgres）
   └─ web：vitest + playwright
```

约定：

- 一个 Feature 目录 = 按资源划分的若干 `[ApiController]` 控制器（`[Route("api/[controller]")]`，如 `ConversationsController`、`MessagesController`）+ 服务类。控制器只做参数绑定、鉴权特性和调用服务，业务逻辑全在服务类里；统一异常、审计日志用全局过滤器。跨 Feature 只通过服务接口或领域事件调用，不互相翻对方的表。
- 所有主键用 `Guid.CreateVersion7()`：时间有序，B-Tree 索引友好。
- 时间统一 UTC `timestamptz`，前端按用户时区显示。
- 配置走 Options 模式，环境变量用 `App__PublicUrl` 这种双下划线映射，方便 compose 注入。
- 首次启动自动生成设备令牌签名密钥与 VAPID 密钥对，存到 `/data/keys`，`.env` 里不用填。

### 4.2 数据模型

**身份与家庭**

| 表 | 关键字段 |
|---|---|
| `users` | id, email（Access 身份映射键）, username, display_name, avatar_blob_id, password_hash（仅局域网备用登录）, role（Admin / Member / Child）, elder_mode, created_at, disabled_at |
| `families` | id, name。v1 单家庭，表保留给未来 |
| `invites` | email（允许自动建号的家人邮箱）, code（局域网模式用）, created_by, role, expires_at, used_by |
| `devices` | id, user_id, kind（Browser / Agent）, name, platform, push_subscription jsonb, token_hash, last_seen_at, remote_capable, unattended_pin_hash, pin_failures, pin_locked_until, allowed_controllers jsonb, trusted_controllers jsonb（免同意名单）, agent_version, os, revoked_at |
| `refresh_tokens` | id, user_id, device_id, hash, expires_at, revoked_at |

**聊天**

| 表 | 关键字段 |
|---|---|
| `conversations` | id, type（Direct / Group / Family）, title, avatar_blob_id, last_seq, created_at |
| `conversation_members` | conversation_id, user_id, role, last_read_seq, muted_until, joined_at |
| `messages` | id, conversation_id, **seq**, sender_id, client_message_id, type（Text / Image / Video / Audio / File / Sticker / Call / System）, body, payload jsonb, reply_to_id, forwarded_from_id, created_at, edited_at, deleted_at |
| `message_attachments` | message_id, blob_id, kind, meta jsonb（width, height, duration, name, size, thumb / poster 变体） |
| `message_reactions` | message_id, user_id, emoji, created_at |

唯一约束：`(conversation_id, seq)`、`(sender_id, client_message_id)`。索引：`(conversation_id, seq desc)`，`body` 上 `gin_trgm_ops`。

**存储**

| 表 | 关键字段 |
|---|---|
| `blobs` | id, sha256（唯一）, size, mime, storage_key, created_by, created_at |
| `derived_blobs` | blob_id, variant（thumb-320 / thumb-1280 / poster / play-720p / audio-m4a）, storage_key, meta jsonb, status |

**网盘**

| 表 | 关键字段 |
|---|---|
| `spaces` | id, type（Personal / Family）, owner_user_id, quota_bytes |
| `drive_nodes` | id, space_id, parent_id, name, is_folder, blob_id, size, mime, created_by, created_at, updated_at, deleted_at |
| `node_shares` | id, node_id, grantee_user_id（可空）, link_token（可空）, permission（Read / Write）, password_hash, expires_at |

同一目录下文件名唯一（排除已删除）。

**动态**

| 表 | 关键字段 |
|---|---|
| `posts` | id, author_id, text, visibility（Family / Private）, created_at, deleted_at |
| `post_media` | post_id, blob_id, sort, meta jsonb |
| `comments` | id, post_id, author_id, reply_to_comment_id, text, created_at, deleted_at |
| `reactions` | target_type（Post / Comment）, target_id, user_id, emoji |
| `albums` / `album_items` | 相册标题、封面；条目引用 blob，带 taken_at |

**通话与远程**

| 表 | 关键字段 |
|---|---|
| `call_sessions` | id, conversation_id, type（Audio / Video / Meeting）, room_slug（常驻会议室）, started_by, started_at, answered_at, ended_at, end_reason（Completed / Missed / Declined / Cancelled）, scheduled_at, egress_bytes_estimate。同一会话只允许一条未结束的记录（部分唯一索引） |
| `call_participants` | id, call_id, user_id, cf_session_id（发布用的 Cloudflare 会话）, cf_pull_session_id（订阅用的）, mic_on, cam_on, joined_at, last_seen_at（心跳）, left_at |
| `call_tracks` | id, participant_id, track_name, kind（Audio / Video / Screen）, mid（发布会话里的 mid，强制关闭用）, published_at, unpublished_at |
| `remote_sessions` | id, controller_user_id, target_device_id, mode（View / Control）, consent（Prompt 点了同意 / Unattended 输了 PIN / Trusted 在免同意名单里）, state（Pending / Active / Ended）, started_at, expires_at（等同意的截止）, accepted_at, ended_at, end_reason（declined / timeout / controller / agent / stopped / revoked / disconnected / replaced）, bytes_relayed。一台设备只允许一条未结束的记录（部分唯一索引） |
| `device_telemetry` | device_id（主键，外键 → devices，级联删）, reported_at（服务器收到的时间）, agent_version, data jsonb（被控端上报的硬件和能力，清理过）。每台电脑一行，每次上报覆盖；不放在 devices 上，那一行每个设备令牌请求都要整行读 |
| `remote_session_telemetry` | session_id（主键，外键 → remote_sessions，级联删）, device_id, updated_at, agent jsonb（被控端这边的汇总）, viewer jsonb（控制端浏览器这边的汇总）。每次远程一行，两边各自覆盖自己那列（结束汇总不被秒数不比它多的中途汇总覆盖）；updated_at 超过 90 天的删掉。见 4.8"远程协助遥测" |

**通知与任务**

| 表 | 关键字段 |
|---|---|
| `notifications` | id, user_id, type, payload jsonb, created_at, read_at |
| `jobs` | id, type, payload jsonb, status, attempts, run_after, locked_until, last_error |

### 4.3 实时通信（SignalR）

Hub 路径 `/hubs/chat`，浏览器走 Cookie 认证，Agent 走 Bearer。

- 连接建立时服务端把连接加入 `user:{id}` 组和该用户所有 `conv:{id}` 组，并标记在线；客户端随后调用 `Sync` 补拉缺失消息。
- 客户端 → 服务端：`SendMessage(dto)`、`Typing(conversationId)`、`MarkRead(conversationId, seq)`、`Sync(Dictionary<convId, lastSeq>)`。
- 服务端 → 客户端：`MessageReceived`、`MessageUpdated`、`MessageDeleted`、`ReactionChanged`、`ReadReceipt`、`Typing`、`Presence`、`ConversationUpdated`、`IncomingCall`、`CallUpdated`、`CallDeclined`、`ParticipantJoined`、`ParticipantLeft`、`ParticipantUpdated`、`TrackPublished`、`TrackUnpublished`、`DriveChanged`、`PostChanged`、`AlbumChanged`、`Notification`、`RemoteSessionChanged`。

可靠性约定：

- **幂等**：客户端为每条消息生成 `clientMessageId`（GUID v7），重发不会重复入库。
- **顺序**：`conversations.last_seq` 在同一事务里 `UPDATE … RETURNING` 自增，`messages.seq` 严格递增；客户端按 seq 排序、按 seq 补洞。
- **重连**：`withAutomaticReconnect` 后调用 `Sync`，服务端返回每个会话 `since seq` 之后的消息（上限 500 条 / 会话，超过提示整页刷新）。
- **离线推送**：收件人没有活跃连接时入队 Web Push，去抖 3 s，静音会话不推。
- 单实例不需要 Redis backplane。
- Cloudflare 对空闲连接约 100 s 超时，SignalR 默认 15 s 一次 keep-alive 已覆盖；远程控制中继的 WebSocket 也要每 15 s 发一次心跳帧。

### 4.4 文件与媒体管道

上传：

1. 客户端先算 SHA-256 → `POST /api/blobs/precheck {sha256, size}`：已存在则秒传返回 blobId。
2. 否则 tus 上传到 `/api/uploads`（`tusdotnet`，分片 8 MB，元数据带 sha256 / 文件名 / mime / 用途）。Cloudflare 免费版单个请求体上限 100 MB，分片保持 8 MB 即可，大文件靠多次 PATCH。
3. 上传完成回调里校验哈希、移入 `/data/blobs/{ab}/{cd}/{sha256}`、写 `blobs` 行、入队派生任务。

派生产物（后台任务）：

- **图片**：Magick.NET 读取（含 HEIC / HEIF、EXIF 方向；是否去除 GPS 可配置）→ WebP 320 / 1280 两档缩略图，原图保留。
- **视频**：ffprobe 取元数据（宽高按旋转纠正、时长、拍摄时间优先用 `com.apple.quicktime.creationdate`）；ffmpeg 在 1 秒处抽帧生成与图片相同的 320 / 1280 封面缩略图；若不是"MP4 / MOV 容器 + H.264 + 8 bit 4:2:0 + 长边 ≤ 1920"，生成 `play-720p`（长边 1280）H.264 / AAC MP4（`-movflags +faststart`），否则删掉这条登记、直接播原件。iPhone 的 HEVC / HDR 视频靠这一步才能在安卓和桌面浏览器播放。
- **两条队列**：快队列（探测、缩略图、视频封面、音频转码，秒级）与转码队列（视频转 720p），各自串行。快的部分做完先保存并广播（封面、时长马上可见），转码完成再广播一次；一段长视频在转码时，后面的照片和语音消息不用等。ffmpeg 超时按失败记下，不会每次重启重试。只补做了媒体信息（消息里看不到变化）时不广播 MessageUpdated；前端收到 MessageUpdated 只更新本地已有的消息，不插入。
- **媒体信息**：图片读 EXIF 的 DateTimeOriginal（有 OffsetTimeOriginal 就用，否则按家庭时区 `App:TimeZone`，默认 Asia/Shanghai），宽高按 EXIF 方向纠正；写入 `blobs.taken_at / width / height / duration_seconds`。启动时补做存量。
- **语音**：浏览器 MediaRecorder 的产物在 Chrome 是 webm / opus，在 Safari 是 mp4 / aac，统一转为 m4a（AAC）并生成波形峰值 JSON。
- 超大视频可选 HLS 切片（后期）。

下载与访问控制：

- `GET /api/blobs/{id}?v=thumb-320`：同源 Cookie 鉴权，`<img>` / `<video>` 标签直接可用，前端不用管 token。产物未就绪时：图片缩略图、`play-720p`、`audio-m4a` 回退原件（`no-store`，生成后经 MessageUpdated / DriveChanged 让前端重取）；视频缩略图返回 404（不能拿原视频当图片）。已确定不会有这一档时（视频探测过、不需要转码；本来就是 m4a 的音频），回退原件照常长期缓存。
- 权限判定：用户对任意引用该 blob 的消息 / 网盘节点 / 动态有读权限即可读。
- 支持 Range、ETag，`Cache-Control: private, max-age=31536000, immutable`（内容寻址，永不变）。
- 外部分享链接 `/s/{token}` 走 `node_shares` 校验，可带密码与过期时间。

配额与回收：每用户配额可选；回收站保留 30 天；夜间 GC 删除引用数为 0 且创建超过 24 h 的 blob。

限制：nginx `client_max_body_size 64m`，Kestrel `MaxRequestBodySize` 同样放宽到 64 MB，两者都大于分片大小、小于 Cloudflare 的 100 MB 上限。

### 4.5 通话与会议（Cloudflare Realtime）

**模型**：Cloudflare Realtime SFU 没有"房间"概念，只有会话（session，对应一个 PeerConnection）和轨道（track）。房间、成员、谁该拉谁的轨道全部由 api 维护，这正是 `call_sessions` / `call_participants` / `call_tracks` 三张表的用途；状态变化通过 SignalR 广播。

**接入方式**：浏览器永远不拿 App Secret，也不知道任何 Cloudflare 会话 Id；所有 Cloudflare REST 调用由 api（`CallsController` → `CallService` → `CloudflareRealtimeClient`）转发。接口形状按官方 OpenAPI（`realtime-api-2024-05-21.yaml`）核对过（2026-11）：

| api 接口 | Cloudflare 调用 | 说明 |
|---|---|---|
| `POST /api/calls/{id}/join` | `POST turn/keys/{keyId}/credentials/generate-ice-servers` | 登记参与者；返回 ICE 服务器数组（去掉浏览器会拦的 53 端口地址）。没配 TURN 或签发失败时退回公共 STUN。此时**不建** SFU 会话：没用过的会话会过期 |
| `POST /api/calls/{id}/publish` | `POST sessions/new`（首次）+ `POST sessions/{sid}/tracks/new`（location = local，带 offer、mid、trackName） | 轨道名由服务端生成；HTTP 200 里可能带单条轨道的错误，逐条检查，成功的才登记并广播 `TrackPublished`，answer 无论如何交回浏览器 |
| `POST /api/calls/{id}/pull` | `POST sessions/new`（首次）+ `tracks/new`（location = remote，带发布者的 sessionId + trackName） | 客户端只给"参与者 Id + 轨道名"，服务端校验是同一通通话里还在发布的轨道后换成对方的会话；返回 offer + 每条轨道在订阅连接上的 mid；源还没出媒体的那条带错误码，客户端稍后重试 |
| `POST /api/calls/{id}/pull/reset` | 刷新 ICE 配置，旧订阅轨道交清理队列 | 必须同时提供 participantId 和 pullGeneration，原子作废旧代，返回新代号和 iceServers。发布会话、轨道、参会身份不变 |
| `POST /api/calls/{id}/renegotiate` | `PUT sessions/{sid}/renegotiate` | 订阅连接的 answer；Cloudflare 收下才算这次订阅完成 |
| `POST /api/calls/{id}/unpublish` | `PUT sessions/{sid}/tracks/close`（带 offer，force = false） | 停止共享屏幕等；返回 answer，广播 `TrackUnpublished` |
| `POST /api/calls/{id}/pull/close`、离开 / 结束 / 超时清理 | `PUT sessions/{sid}/tracks/close`（force = true） | 不需要协商；失败无妨，连接关闭 30 s 后 Cloudflare 自行回收 |

**每个参与者两条连接**：一条只发布（浏览器出 offer），一条只订阅（Cloudflare 出 offer），各自一条串行队列——官方 video-room 示例的做法。Cloudflare 要求同一会话上的变更严格串行（上一个 offer 没回 answer 就发新的变更会被 406 拒绝），而"有人加入""有人发布"这些事件随时并发到达；两个方向分开后互不打架。6 人会议每人发布 2–3 条、拉取 5 人的轨道。

**呼叫与状态**：

- `POST /api/calls` 在会话里发起（新建返回 201；会话里已有进行中的通话则返回它，200，部分唯一索引兜底；发起人自己没能进去——没有麦克风、加入失败——时客户端用 `end?ifUnanswered=true` 把这次新建的通话取消，对方不会空响；服务器在通话锁里判断，已经有人接通（群聊里别人先接起来聊上了）或发起人在别的设备上进去了就不结束；拨号按钮在建会话、建通话期间就置灰，防连点）→ 其他成员收到 SignalR `IncomingCall`，并向他们的**所有设备**发 Web Push（不看在线状态：在线只说明某一台设备开着页面，手机照样要响；页面正在前台的那台由 Service Worker 判断，不重复弹通知）。响铃推送 TTL 45 s；Chrome / 安卓带接听 / 拒绝按钮，iOS 点通知打开应用后在页面里接。静音的会话不推送、不响铃。
- 第二个人加入的那一刻记 `answered_at`（接通）。接听者的其它设备收到一条 `call-answered` 推送，把还挂着的响铃通知收掉（只在真的响过铃时：没静音、还在响铃时间内）。
- **响铃通知一定收得掉**：通话以任何原因结束时，响过铃却没进来的人都会收到同 tag 的推送——未接 / 取消换成"未接来电"，接通后结束 / 被拒接则是一条短 TTL 的收尾推送，原地替换后自动关闭；群聊里拒接的人自己其它设备上的响铃也这样收掉。页面里收到通话结束、被接走、拒接时，同时关掉这台设备上的系统通知。
- **每条推送都显示通知**：iOS 上推送事件里没显示过通知会被记为"静默推送"，几次之后整个订阅被收回（之后消息、来电都收不到）；Chrome 则在推送事件结束时数还显示着的通知，没有又没有可见页面就自己弹"网站已在后台更新"。所以页面在前台时显示一下马上关掉；否则显示一条安静的说明（同一个 tag，顺带替换掉响铃），推送事件结束后过几秒再关。判断"应用窗口"时不算同源的 PDF 标签页、外链分享页。
- 点开消息、未接来电、动态的通知时应用已经开着：Service Worker 把地址交给页面用路由跳转，不整页重新加载，正在进行的通话不会断。
- 结束原因：接通后挂断 `Completed`；60 s 无人接听 `Missed`；单聊里对方拒接 `Declined`（群聊里拒接只广播 `CallDeclined`，通话继续）；接通前发起人挂断 `Cancelled`。单聊里一方离开即结束，群聊等最后一人离开；发起人或管理员可以 `end` 整通通话。
- 结束时在会话里插入一条 `Call` 类型消息（幂等键 = 通话 Id，载荷含类型、原因、时长、参加者），按用户组广播；参加了的人不算未读。`Missed` / `Cancelled` 时给没接的人补一条"未接来电"推送，与响铃推送同一个 tag / Topic，原地替换。
- **在场以心跳为准**：每次加入或重连取得新席位立即发一次 `POST heartbeat`，随后每 10 s 一次。发布、订阅、协商成功和设备状态同步也会给相应席位续期。35 s 未见活动按离开处理，因这一原因结束整通时，记录和聊天消息标为 `TimedOut`（`CallMaintenanceWorker` 每 5 s 扫一次，同时负责响铃超时）；关页面时用 `sendBeacon` 立即离开（网盘还有没传完的文件、会弹"确定离开？"时只靠 pagehide，免得点了"留下"通话却已挂断）。没有用 SignalR 连接状态判断在场：手机切后台时 SignalR 常断而通话还在。api 刚启动、刚从数据库故障或主机休眠里恢复时，停机期间心跳本来就送不进来：恢复满 35 s 之后才按心跳判掉线，免得把媒体其实一直好好的通话挂断。
- 通话页被动检查本浏览器的来电推送订阅。已有订阅时隐藏提示，其他状态提供开启通知、查看设置或重新检查的入口。只有用户主动点击开启时才申请权限。
- **按设备，不按人**：加入返回的参与者 Id 是这台设备的身份，之后的心跳、发布、订阅、协商、离开、状态都带上它（查询参数 `participantId`，sendBeacon 也能带），服务器只对这一份操作——同一个人换了设备后，旧设备迟到的请求不会落到新设备的 Cloudflare 会话上，关掉旧设备页面也不会把新设备上的通话挂断。
- **同一个人只有一份在场**：再次 `join`（换设备接听、断线重进）会把旧的那份顶掉（`ParticipantLeft` reason = replaced），旧设备本地收场。旧设备如果睡着了没收到这个事件：醒来后心跳返回 410 且 detail = `replaced`，或者对账时发现自己不在、别的设备上的自己在，就地收场；重连时 `join` 带上原来的参与者 Id（`replacing`）：这个人别的设备还在通话里、或在这一份掉线之后进来过（换到那台设备上、又在那边挂了），就返回 410 replaced，而不是反过来把那台设备顶掉、或者带着麦克风自己回到通话里；这台设备上一次重连响应丢了留下的那一份（记着它顶替的是谁）不算别的设备。只有一台设备、被按掉线清理的，410 不带 replaced，客户端重新加入。
- 离开（含被顶掉、超时、结束）时，除了强制关闭这份发布的轨道，也关闭它订阅会话里正在接收的轨道（服务器记下每次拉到的 mid）：Cloudflare 不会因为应用状态里删了就停止转发，被顶掉的设备如果还连着，会一直收到大家的音视频。
- 这些强制关闭不在通话锁里、也不在 HTTP 请求里等：入队后由后台任务执行（4 路并发、每条 5 s 超时，慢的记 Information 日志）。实测 Cloudflare 关闭"浏览器刚关掉的连接上的轨道"时一直不返回，同步等会把同一通通话里别人的加入、离开拖住十秒；连接已经没了的轨道 Cloudflare 本来也会自己回收。浏览器自己要求不再接收的那几条仍同步关（订阅会话还在用，要和之后的订阅变更保持先后），但不在锁里。
- 客厅永不结束，每次进出都留一行参与者：离开超过一小时的由清理任务删掉，免得每次进出都加载几个月的历史。
- **仅重建订阅**（第四批实验）。部署参数 `CALL_SUBSCRIPTION_REPAIR` 默认 false，隔离测试栈显式开启。开启时 join 返回初始 pullGeneration 0。pull、renegotiate 和 pull/close 均携带该代号与原参与者身份。缺代号的旧版只能使用第 0 代。用户订阅操作单独串行，在通话状态锁内只做本地变更，迟到请求返回 409，原身份已离开返回 410。更新数据库增加 call_participants.pull_generation，默认 0，关开关不需要删列。
  - 只处理曾连通过、仍需收轨、发布连接正常的订阅端传输故障。断开宽限仍为 5 秒。每次加入最多一次单侧修复，6 秒内未连通、重置被拒或发布同时异常立即走完整重连。旧事件和排队任务作废，新连接按最新需求同步，继续使用原心跳和本地采集。订阅操作结果不明时不盲目重放 SDP。
  - 重建明细里的 repair 区分 pending / ok / fallback / cancelled，缺失表示整体重建。一次局部失败再整体恢复是两条尝试，不能当两次独立掉线。ok 仅指新连接连通，首个语音包、首个视频解码帧另记。pubState、subState 取故障时刻，两侧包计数的 before / after 是相邻采样的增量有无，缺失不能当零；本机发包不能证明对端收到。path.segments 保留最近八段选中的本地候选类型和协议，仅累计连续有效观测的时长。轨道清理按进程累计批次、成功和超时数。
- **共享画面提示**。前台仅一个屏幕发布源时，接收方连续 16 秒每个有效窗口至少 20 包、丢包率至少 5% 才发送 ReportScreenReception。服务端核对当前通话、参与者与在发的屏幕轨道，每连接每分钟最多一次，仅向发布者发送 ScreenReceptionPoor。共享者每条轨道最多看到一次建议，已选弱网档时不提示。不传输丢包数、接收者姓名，不改变用户选择。
- **隔离实验**。测试栈运行 web/e2e/calls.cjs，设置 E2E_PULL_REPAIR=1 会额外断开订阅连接并检查对端持续收音。设置 E2E_CALL_MATRIX=1 测无共享及三档共享，各测正常、5% / 10% / 20% 丢包、限速和短断网，摄像头保持开启。两个选项只对假 SFU 生效。node web/e2e/call-audio-lab.cjs 单独对比 Chromium 合成音频，验证 RED 偏好和 Opus 带内纠错协商，不代表真实 SFU 能力。

- **整体重连**：未启用或不满足上述条件时，ICE 失败、对端关闭传输、协商结果不明（Cloudflare 报错 / 超时）时，客户端重新 `join` 换一对新会话，本地采集的轨道接着用，重新发布、重新订阅；别人看到的是短暂离开又回来。切到后台超过 25 s 回来、而且确实被暂停过（采集被系统静音，或页面被冻结——心跳定时器停过，占位画面也跟着停），发布的轨道多半已被 Cloudflare 回收，也走一次重连重新发布；桌面切到别的标签页时采集和心跳都照常，只对账不重连。麦克风换新的失败后再点开麦，会重新拿麦克风并重新发布。加入 / 重连的快照可能比这期间经 SignalR 收到的事件旧，进入后再对一次账；对账也负责补上漏掉的"已接通"。
- **设备变化**：麦克风被拔掉（AirPods 收进盒子、USB 耳机拔了）时轨道会 ended，客户端换一个麦克风接着发，拿不到就标记为静音并提示；摄像头被拔掉则换成黑画面占位、标记为关闭。开关 / 切换摄像头期间按钮置灰，连点不会多开一个摄像头；换源排在发布队列里，首次发布没完成时点了关摄像头也不会落空。拉不到的轨道（对方还没开始发媒体）先快速重试 8 次，之后每 10 s 再试，不放弃。快速重试的间隔是 0.3 s、0.7 s，第三次起 1.5 s（2026-12-12 改；以前固定 1.5 s——线上对方每次重连后第一次拉流都失败，白等 1.5 秒才有声音）。
- **重连遥测**（2026-12-12 加）：通话断了以前只能翻 nginx 日志猜是谁、为什么。现在网页把这台设备在这通通话里的累计报给服务器（`PUT /api/calls/{id}/telemetry?participantId=`，JSON、最多 64 KiB，只能写自己的参与者行；每次重连完成、重连后等到对方媒体、离开时各发一次，关页面时用 `fetch keepalive`，失败只吞掉）：通话秒数、重连总次数、每种原因的次数、最近 32 次重连的明细（原因、先坏的是发布还是订阅那条连接、第几秒、结果、`join` 试了几次和耗时、重新发布耗时、到重新发布成功 / 到收到对方第一条媒体各多久、期间拉流重试几次）、拉流重试总次数、怎么离开的。原因是固定代码：`ice-failed` / `ice-disconnected`（断开 5 秒宽限到了）/ `transport-closed` / `publish-error` / `subscribe-error` / `first-publish` / `background` / `server-removed` / `server-timeout` / `server-left` / `mic-restored`；离开方式 `hangup` / `unload` / `ended` / `replaced` / `lost` / `setup-failed` / `dispose`（两边的取值在 `PrivateChat.Contracts/CallTelemetry.cs` 和 `web/src/features/calls/telemetry.ts`，一起改）。服务器进库前清理（不认得的原因并成 `other`、数字夹到范围内），存在 `call_participants.telemetry`（jsonb）的 `client` 里；服务器自己另记 `server`：这一行是怎么离开的（`left` / `timeout` / `replaced` / `ended`），`leave` 带的 `via=unload` 也记在这里。两部分各写各的、都在通话锁里，关页面时遥测和离开谁先到都不要紧。重连会换一行参与者，网页每次带的是整通累计，所以一台设备最新的那一行就是完整历史。只有代码和数字，没有地址、候选、设备名；管理员可在通话页复制诊断数据，每次上报也写一行 Information 日志。断开宽限仍是 5 秒：要不要加长，等这份数据里 `ice-disconnected` 占多少再定。
- **通话质量报告**（2026-12-12 加，和重连遥测是同一份上报、同一列）：重连遥测只回答“重连了几次”，回答不了“声音断没断、是谁的网差、走没走中转、打过去多久才有声音”。网页每隔一会儿读两条连接的 `getStats()`，在浏览器里算成少量数字（`web/src/features/calls/callStats.ts`，纯函数；统计用远程协助那个 `Series`，只报样本数 / 平均 / 最小 / p10 / p50 / p90 / 最大），追加在 `CallTelemetryReport` 的可空字段里：
  - `env`：浏览器牌子和大版本、系统、网页构建时刻（`APP_BUILD`，`vite.config.ts` 注入的 yyyyMMddHHmm）、是不是从主屏幕打开。
  - `startup`（只记这台设备第一次进入）：怎么进来的（`caller` / `dialog` 应用内来电窗 / `notification` 点通知 / `notification-answer` 点通知上的接听 / `room` 客厅；加入别人进行中的通话是 null）、拿麦克风 / `join` / 第一次发布各花多久、两条连接各自多久连通、多久收到对方第一条轨道 / 第一个音频包 / 开始出声、主叫等对方接听多久。
  - `path` 保留最后选中的候选类型和协议，以及往返延迟。`publishDisconnects`、`subscribeDisconnects` 分别按本端发送和接收包的增量统计断开期间的活动，发包不能证明对方收到了。首次加入和每轮重建单列发布完成、发布和订阅连接建立、首次观测到远端语音包和首个解码视频帧（摄像头或共享）的耗时。浏览器的播放事件与采样观测到包的时刻可能不同。
  - `audio`（收到的说话声音，共享屏幕带的电脑声音不算）：丢包‰、丢包补偿‰（有声补偿的样本占比，“听着卡、发闷”最直接的数）、抖动缓冲、断流次数 / 总时长 / 最长一次。稳定连接的断流在“已经收到过包、整个采样窗口一个包都没来、而且有声补偿在涨”时才算（防 Opus DTX 误判）。 重建期间另计等待恢复收音的 `rebuildGapMs`，并计入断流总时长。
  - `video` / `screen`（收发过才有；关摄像头时发的黑画面占位不算）：收到的帧率、高度、浏览器自己判定的卡住次数和时长；发出的帧率、高度、被带宽 / 被 CPU 限制的秒数、降分辨率次数。 另记收发码率、接收丢包率、NACK、PLI、FIR 和重传包数。
  - `capture`：这通通话里麦克风采到过声音没有（`media-source.totalAudioEnergy`；2026-12-03 那次“默认麦克风是别的软件的虚拟设备、采到全零”有它就能直接看出来）、麦克风开着却连续 15 秒以上没有能量的最长一次、麦克风 / 摄像头被拔和恢复成没成功的次数。`playback.blocked`：自动播放被浏览器拦的次数。`page`：在后台的秒数和次数、定时器迟到 15 秒以上（页面被冻结）的次数、后台被系统静音的次数、心跳失败次数和最大间隔。
  - 怎么采：页面在前台每 2 秒一次，任一连接 `disconnected` 时每秒一次，在后台每 5 秒一次；按实际间隔算增量，隔了 15 秒以上（页面被冻结过）的窗口不进比率；重连换了连接从新连接的第一个样本重新起算。浏览器拿不到的字段报 null，不用 0 冒充。不用 `requestVideoFrameCallback`、不用 WebAudio 量音量（省电）。采集和上报出任何错都吞掉，收场时不为了补采最后一拍让关连接变慢。
  - 什么时候报：第一次接通完成（第一次发布成功且收到对方第一个音频包，或进入满 15 秒）立刻报一次，之后每 60 秒一次，加上原来的几个时机——没断过的电话页面被系统杀掉也留得下数据。单份不超过 8 KB（超了从最早的重连明细开始扔）。离开方式多三种：`update` / `stale-chunk` / `reauth`（页面是被我们自己刷新 / 跳走的，见 5.3“更新”）。
  - 不收：地址、端口、SDP、候选字符串、设备名、音量曲线（那等于“谁什么时候在说话”）。**这些数只给人看，不用来自动做任何决定。**
  - 服务器：`CallTelemetrySanitizer` 按白名单清理；`joined_at` 满 90 天的遥测置空（`CallMaintenanceWorker` 每小时一次，通话记录本身不动）。客厅的参与者行离开 1 小时就删（加入时正是靠“行没了”挡住睡了很久的设备悄悄回来，所以不能改成留着），删之前把带遥测的行搬进 `call_participant_archive`（同一条 SQL 里删和搬），通话逻辑不读这张表，同样留 90 天。
  - 来电推送结果：响铃推送发完后按通话记一份（`call_sessions.diagnostics` 的 `ringPush`：几个人、几台设备、送出 / 失效 / 失败各几台、按推送服务归类的台数——只看 endpoint 的主机名归类，endpoint 本身不存——和用时），按通话开始时间保留 90 天，同时写一行日志；用单条 UPDATE 只并进这一个键，通话已经结束（秒拒、没人接）也照记。“打了没响”先看这里。没做 Service Worker 的“收到了”回执。
  - 怎么看：`GET /api/telemetry/calls?limit=20`（只有管理员，设备令牌不行）给最近的通话，每台设备一份（同一台设备重连产生的多行按 `replaces_id` 折叠，给最新的累计，各行怎么离开的都列出来），带来电推送结果；用户只给 Id 和显示名。通话页管理员那块有“复制通话诊断数据”按钮，把这份 JSON 放进剪贴板。弹窗界面等有了真实数据再做。
- 流量估算：一条轨道下线时，同一次操作里一起离开的人也算接收方（一方挂断导致通话结束时，另一方的轨道不再被记成零接收）。
- 常驻会议室"客厅"是一条 `room_slug = living-room`、永不结束的 `call_sessions` 记录，第一次访问时创建；全家可进，不响铃、不产生通话记录，进出事件广播给全家（通话页实时显示谁在里面）。管理员可以清场。
- 同一通通话的状态变更（加入、离开、结束、清理）用进程内分段锁串行化（单实例部署）。孩子账号也可以打电话（因此允许孩子发起单聊，但不能建群）。

**媒体细节**：

- 静音 = `track.enabled = false`（仍在发静音帧，轨道不会被回收）；关摄像头 = 真的停掉摄像头（指示灯熄灭），把发布的轨道 `replaceTrack` 成每秒两帧的黑画面占位——不能换成 null，Cloudflare 30 s 收不到包会回收这条轨道。开关都不重新协商；别人看到的图标来自 `POST state` → `ParticipantUpdated`。
- 屏幕共享是同一条发布连接上的第三条轨道，停止时协商式关闭。iOS Safari 没有 `getDisplayMedia`，按钮不显示。
- 观看共享屏幕（`CallOverlay` + `ScreenStage`，摆法在 `stageLayout.ts`）：画面按真实比例尽量大，宽的窗口人像让到右边一列、窄的放到下面（看哪种画面更大）；"谁在共享"按人算、以服务器说的轨道为准：自己重连时画面位置不消失，只显示"正在接收…"；共享的人重连（换了新身份、要过一会儿才重新发布）时位置也留着，最多等 10 秒，看的人不会被踢出全屏。点画面或"全屏"进入大图：整页全屏（`document.documentElement`，来电窗和提示照样看得见），安卓顺带锁横屏，iPhone 没有网页全屏就在页面里铺满；手机横过来自动进大图。只有大图里能放大（放大 / 缩小 / 还原大小按钮，也可以双击、双指、Ctrl + 滚轮）和拖动，退出就还原；按钮放在画面用不上的那一边，一直显示。大图里摄像头变成浮在画面上的小窗（`FloatingCams`），能拖到四个角、收成圆形浮动图标。浏览器支持画中画的话还有"小窗"按钮，把共享的画面放进系统小窗（切到别的应用也浮在最上面）。共享的人看到一条提示，旁边就是"停止共享"；不显示自己屏幕的预览（会套娃）。
- 共享屏幕默认带上电脑的声音（2026-12-03 加的）：`getScreenShare`（`rtc/media.ts`）向浏览器要画面的同时要声音，拿到了就多发布一条轨道，种类 `ScreenAudio`（和麦克风的 `Audio` 分开；服务器只是多认一种种类，一次最多发布 4 条，数据库里种类存的是文字，不用迁移）。画面和声音一次协商里一起发布、停止共享时一起撤掉（`RealtimeSession.unpublish` 可以一次撤几种）；声音自己先断了就只撤声音。对方那边每人最多两个播放器（`CallAudio`，`data-source` = voice / screen），互不打断。自己这边的提示条照实说："你正在共享屏幕和电脑的声音"，没有声音时还是原来那句。
  - 能带声音的情况由浏览器决定：Windows 上的 Chrome / Edge 共享标签页带那个标签页的声音；共享整个屏幕带整台电脑的声音，选择窗口里有勾选框，不想带可以在那里取消。Firefox、Safari 给不出声音，照常只共享画面。
  - 回声：整台电脑的声音里有通话里别人说话的声音，原样发回去对方会听到自己。Chrome / Edge 141 起有 `restrictOwnAudio`（把本页面放出来的声音从里面去掉）：`getSupportedConstraints()` 里有这一项才提供整台电脑的声音（`systemAudio: include`），没有就 `exclude`，只剩标签页的声音（通话所在的标签页本来就选不到）。应用窗口的声音先不要（`windowAudio: exclude`）：选到通话所在的浏览器窗口同样会有回声，`restrictOwnAudio` 管不管得到它没有文档说明。
  - 声音不是人声：要的时候关掉回声消除、降噪、自动增益，`contentHint = music`，上行最高 96 kbps（没有改 SDP 开立体声，是单声道）。
  - 还没在真浏览器的真实选择窗口里验过（e2e 里的 `getDisplayMedia` 是替身：一块画布加一路 660 Hz 的音）；`restrictOwnAudio` 实际去不去得掉回声，要两个人真通一次话才知道。
- 最小化后是一个能拖到四个角的浮窗：有人共享就放共享的画面，不然放对方的摄像头，下面是计时和挂断；点画面回到通话。浮窗停在哪个角记在这台设备上。
- 共享屏幕的画质由用户选择，当前浏览器保存选择。默认清晰（1080p、30 fps、2.5 Mbps），可在共享前或共享时切到流畅（720p、15 fps、1 Mbps）或弱网（540p、10 fps、500 kbps），保持画面比例。换档更新发送参数，重连沿用。支持优先级的浏览器优先发送麦克风语音。旧浏览器无法设置缩放、帧率时尽量保留码率限制。
- 上行：摄像头 720p、最高 30 帧、最高 1.2 Mbps；清晰档屏幕最高 30 帧、2.5 Mbps、`contentHint = detail`（带宽 / CPU 不够时先降帧率、不降分辨率，文字保持清楚）。约束写 `frameRate: { ideal: 30, max: 30 }`：Chrome / Edge 按 ideal 定实际帧率（以前摄像头写 24 就丢帧到 24、屏幕写 15 就按 15 帧采）；不写 min / exact（暗处摄像头会自己降帧，写死了打不开；共享屏幕不接受）。全项目的帧率上限都是 30。**不开 simulcast（分层发送）**，2026-11-22 在真实 Cloudflare 上实测后决定的：
  - 能用：发布端三层（`sendEncodings` rid f / h / q = 原尺寸 / 一半 / 四分之一，VP8）Cloudflare 都接受；订阅时带 `simulcast { preferredRid, priorityOrdering: asciibetical, ridNotAvailable: asciibetical }` 0.1 秒出第一帧；`PUT tracks/update` 换层不用协商、换的过程中不卡；再发共享屏幕、摄像头关着时的占位画面都不影响。
  - 不能接受的：换层要等 Cloudflare 向发布端要那一层的关键帧，`tracks/update` 之后 4–10 秒才发（重复发也一样）；更要紧的是发的人上行不够、浏览器自己停掉最上面一层时，正看着那一层的人画面停 6–12 秒才被退到下一层。现在只发一层时，这种情况只是画质慢慢降。家里的通话大多是一对一、常有人用手机流量，所以不开。
  - 怎么测的（临时脚本，没进仓库）：两个浏览器页面，接口经服务器转发给 Cloudflare；发布三层、订阅一条，反复 `tracks/update`，按订阅端每一帧的尺寸（`requestVideoFrameCallback`）量多久换过去、发布端各层什么时候收到 FIR；再让发布端用 `setParameters` 停掉 f，量订阅端停了多久。Cloudflare 换层变快了可以照这个再测。
- 通话需要安全上下文：局域网 8080 明文直连时没有通话（界面有说明）。

**没有的东西**：服务端录制（Realtime SFU 不提供，RealtimeKit 才有）、webhook（参与者状态靠 api 自己维护）。

**成本**：媒体出站每月前 1 TB 免费，之后 0.05 美元 / GB。6 人 720p 会议约 13 GB / 小时，1 TB 够每月 70 多小时。api 在每条轨道下线时按"时长 × 码率 × 当时在场的其他人数"累加估算值（`egress_bytes_estimate`），`GET /api/calls/usage` 给管理员看当月合计（通话页底部），实际以 Cloudflare 控制台为准。

**测试**：后端集成测试用一个按官方形状应答的假 Cloudflare（HttpMessageHandler）+ 真实 SignalR 连接；端到端测试用 `web/e2e/fake-sfu.cjs`——一个 headless Chromium 页面充当 SFU、真实转发媒体，接口与约束（串行、406）同官方。真实 Cloudflare 上的通话需要填好凭据后实测。

`web/e2e/calls.cjs` 支持 `E2E_REAL_CF=1`：使用本地 compose api 已加载的真实 SFU / TURN 配置，不启动假 SFU、不重建 api；保留双向音视频、共享屏幕、来电和客厅等流程，只将七项依赖假 SFU 观测 / 强制断线的断言明确计为跳过。两种模式均限本地测试库，有活动通话时退出；真实模式缺配置时在产生测试数据前退出。CLI 配置检查用 `npm run test:e2e-cli` 验证并纳入 CI；运行步骤见 README。真实 Cloudflare 和手机真机仍须实测。

### 4.6 网盘与共享

- 两类空间：个人空间（每人一个）与家庭共享空间（全员可写，Child 可配置为只读）。首次访问网盘时自动创建。
- 节点树用 `parent_id` 邻接表，路径由服务端拼；移动 / 重命名只改一行（跨空间移动时整棵子树换 `space_id`）。同一目录（含空间根目录）下名称唯一，新建 / 上传重名自动编号"照片 (1).jpg"，改名重名返回 409。
- **权限**：空间级——个人空间主人 Owner、家庭空间成员 Write（孩子在只读设置下 Read）；节点级——共享给某人的节点及其整棵子树 Read / Write。修改一个文件夹的内容要对**这个文件夹**有写权限，所以被共享的人能改共享文件夹里面的东西，但不能删除 / 改名 / 移走共享文件夹本身；管理共享、跨空间移动需要空间级写权限（被共享的人不能转共享）。
- 共享三种方式：对成员共享（Read / Write）、生成链接（256 bit token，可密码 / 1–365 天过期，只读，孩子不能建）、"发送到聊天"（创建引用同一 blob 的消息，零拷贝）；反过来聊天里的附件也能"保存到网盘"。
- 外链页 `/s/{token}` 由 api 直接渲染极简 HTML，不依赖前端应用：密码解锁后发 12 小时、路径限定的加密 Cookie，密码错误 15 分钟超过 10 次锁定；只能访问共享节点及其子树；严格 CSP、noindex、no-referrer。
- 回收站：删除时整棵子树标记 `deleted_at` 与 `trash_root_id`（这次删除的根），回收站只列根；还原回原位置（原文件夹已不在则回到空间根目录，重名自动编号）；30 天后整批彻底删除。同名覆盖（Replace）时旧文件进回收站。管理回收站项目要对所在空间有空间级写权限；自己删的，也要现在对原来所在的文件夹仍有写权限（共享收回后就不能再还原 / 清除）。跨空间移动文件夹时，里面已经删进回收站的东西留在原空间。
- **并发**：同一空间的目录树修改（新建、上传登记、改名移动、删除、还原、彻底删除）在事务里先拿该空间的 advisory lock，再做存在性、权限、配额检查；跨空间移动按 id 顺序拿两把锁。不会出现挂在已删除文件夹下的活节点，配额也不会被并发上传绕过。
- 配额：空间可设 `quota_bytes`（管理员），回收站里的也计入，超出返回 413。
- **内容持有凭证**（`blob_claims`）：内容去重后 blob 只有一个创建者；后来上传同一文件（或秒传命中）的人登记凭证，才能在消息 / 网盘里引用它。凭证也是垃圾回收"7 天内还有人要"的依据。
- 垃圾回收：每小时一次，删除没有任何消息 / 网盘节点（含回收站）/ 动态 / 相册 / 头像引用、创建超过 7 天且 7 天内无人登记凭证的 blob 及其派生产物（宽限期留给离线发件箱里传完还没发出的消息）；删除语句内再判断一次引用，避免与并发引用竞争。
- **相册时间线**：按拍摄时间（EXIF / 视频元数据）聚合所有图片与视频 blob，不区分来源。聊天里发的照片也出现在时间线上，这是家庭用户最想要的功能。
- WebDAV（后期，`NWebDav`）：Windows 资源管理器 / Finder / 手机文件 App 直接挂载。
- 聊天文件传输统一走"上传到服务器 → 消息引用"，不做 P2P。局域网大文件直传可后期用 WebRTC DataChannel 实现。

### 4.7 动态（SNS）

- 动态 = 文本（≤ 5000 字）+ 至多 9 张照片 / 视频 + 可见范围："家人"（全家可见、可评论点赞，孩子也一样）或"仅自己"（私密日记，只有作者能看到它和里面的照片）。照片 / 视频必须是发布人本来就持有或能看到的（不能借动态转发自己看不到的文件）。
- 评论支持回复（显示"X 回复 Y"，被回复的评论删了也保留是谁）；动态和评论都能表情点赞（同一表情再点取消，规则与消息表情回应相同）。
- 删除：动态由作者或管理员删，媒体引用一并去掉（别处没人用的内容由垃圾回收清理）；评论由评论者、动态作者或管理员删。
- 时间线按 (created_at, id) 游标分页；每次评论 / 点赞 / 删除后接口直接返回整条动态，前端替换。实时：SignalR `PostChanged`（家人可见的发给所有人，私密的只发给作者），前端 300 ms 内合并后重新取那一条；重连后合并最新一页。
- 那年今天：往年同月同日（家庭时区）的照片 / 视频（复用相册时间线的"我能看到的"集合，每年最多 9 张另给总数）和动态，按年从近到远。家庭规模的数据量实时计算即可，没有做凌晨预计算。
- 相册：手动相册全家共享——每个人都能看、都能往里加自己能看到的照片（加进来就等于分享给了全家）；改名、设封面、删相册由创建人或管理员，移出某一项由加它的人、创建人或管理员。没指定封面时用最近加入的一项。删相册不删照片。自动按月相册不落库，就是时间线按月份（家庭时区）分组。
- 相册时间线的来源加上了动态（家人可见的 + 自己私密的）和相册。
- 推送：有人评论、回复、点赞你的动态或评论时推给当事人；只推给当前不在线的人（在线的页面会实时刷新），同一条动态的通知互相替换。
- 不做算法推荐流、公开页、关注关系，家庭不需要。

### 4.8 远程控制

**组成**

- Agent（被控端）：.NET 11 WinForms 托盘程序（`net11.0-windows`），Windows 10 / 11，随用户登录自启（`HKCU\…\Run`，不需要管理员权限）。被控电脑全部是 Windows，不做 Linux / macOS。
- 控制端：浏览器页面（Vue，`/remote/:id`），无需安装；手机上也能用（触摸当鼠标，中文用"输入文字"框）。
- 服务端 `Remote` 模块：设备与策略、会话状态机、Agent 的 SignalR 通道 `/hubs/agent`、数据面中继（原生 WebSocket `/ws/remote/{sessionId}/{agent|controller}`）。

**设备注册（设备码登录）**

1. 在网页"设备 → 添加电脑"里下载 Agent（web 镜像构建时交叉编译的单文件 exe，`/downloads/PrivateChat.Agent.exe`）。点击下载时网页也尝试复制"配置串"（`PCA1.` + base64url JSON：服务器地址，以及 .env 里配了的话 Access 服务令牌）。首次打开会从本机剪贴板尝试填入配置串，没填上就手动复制粘贴。
2. Agent 第一次运行要配置串，然后带上计算机名申请 8 位设备码（`POST /api/auth/device/code`，10 分钟有效，过期自动换新），每 2 秒轮询 `/poll`。匿名接口防刷：同一来源最多同时 5 个码，全局 200 个，满了挤掉最早的未确认码（被挤掉的 Agent 轮询拿到 404 自动换新码）。
3. 网页输入设备码，先查到电脑名核对（`/lookup`），再确认（`/confirm`）；管理员可以替家人添加（设备归家人）。默认远程名单是除主人外的所有管理员。
4. Agent 拿到长期设备令牌，与 Access 服务令牌密钥一起用 DPAPI 加密保存。按用户运行时用自己的 Windows 账户保存在 `%LOCALAPPDATA%\PrivateChat\Agent`；装成服务时由 SYSTEM 加密后放在受保护的服务数据目录里。
5. 设备令牌只能用于远程相关的接口（`/hubs/agent`、`/ws/remote`、`/api/remote/sessions`、`/api/remote/agent`）：被控电脑上的令牌万一泄露，也拿不到主人的聊天和网盘。请求同时带 Access 头和 Bearer 时优先认设备令牌（Access 服务令牌的 JWT 没有邮箱）。设备令牌认出来的身份带着**主人的用户 Id 和角色**，所以这些前缀下面给人用的接口都要自己拒绝设备（`User.DeviceId()` 不为空，如发起远程、审计列表、控制端的遥测）；`/api/devices`（改名、名单、PIN、吊销都没有拦设备）和管理员看的接口（如 `/api/telemetry`）不能放进这个名单。`/api/remote/agent` 下面只放被控端自己用的接口（遥测上报）。

**会话建立**

1. 控制端 `POST /api/remote/sessions {targetDeviceId, mode, pin?}`。服务端校验：请求者是 Admin / Member（孩子不行），是设备主人或在白名单里，设备在线；锁住设备行后检查没有别人的未结束会话（同一个人再点一次就顶掉自己之前那次）。
2. 没带 PIN：会话 Pending（30 秒），经 `/hubs/agent` 通知 Agent 弹窗"XX 想远程控制这台电脑"（默认焦点在"拒绝"上，回车不会误同意）；Agent 回 `/consent`。带了 PIN（设备主人设置的无人值守 PIN，6–12 位数字，PBKDF2 哈希）：在设备行锁里校验，直接 Active；连错 5 次锁 15 分钟。请求的人在这台电脑的**免同意名单**里（`trusted_controllers`，按锁里读到的为准）：不带 PIN 也直接 Active，`consent = Trusted`。发给 Agent 时 Trusted 按 Unattended 说——已经装出去的 Agent 不认识新值，而它只看 `active` 决定要不要弹窗，所以加这个模式不用重装 Agent。
3. Active 后双方各自连接 `/ws/remote/{sessionId}/agent` 与 `/controller`；控制的人和设备主人都收到 SignalR `RemoteSessionChanged`（主人的网页会弹提醒）。
4. 被控端顶部常驻红色条"正在被 XX 远程控制 [断开]"，本地按 Ctrl+Alt+Shift+Q 立即断开；托盘图标变红。
5. 状态迁移都是带条件的 UPDATE（WHERE 还在等同意 / 还没结束），同意、超时、挂断同时发生也只有一个生效。维护任务每 5 秒：等同意超时的结束（timeout），进行中但任一端断开超过 30 秒的结束（disconnected）。服务重启后两端各自重连，会话照常继续。
6. 主人或管理员可以在网页上替电脑挂断（stopped）、移除电脑（吊销令牌，先通知 Agent 再作废，在设备行锁里改，Agent 回到设备码登记）。
7. 权限一变就生效：把人移出名单、移出免同意名单（凭名单进来的会话）、改 / 清 PIN（凭旧 PIN 进来的无人值守会话）、成员被降为孩子或停用，正在进行的会话立即结束（stopped）；中继每次接受连接都按当时的权限再查一遍。
8. Agent 每次连上 `/hubs/agent` 都补发这台设备未结束的会话（等同意的再弹窗，进行中的直接连数据面），请求恰好发到旧连接上也不会丢；倒计时用服务器给的相对秒数，被控电脑的时钟不准也不影响。
9. Agent 处理通知不排队：同意窗口开着的时候，照样马上处理后面的通知——对方取消了就收起窗口，对方改用 PIN / 免同意名单直接开始的，也把还挂着的旧同意窗口收起来。（0.6.0 及更早的版本里，SignalR 的处理函数把整个"等同意"的 Task 交了回去，后面的通知要等窗口被点掉或 30 秒超时才轮到：误点后取消窗口不关，再用 PIN 连也要干等。）
10. 被控端的长连接熬过 90 秒以内的断网（被控端 0.8.21 起，用户 2026-12-05 定的；起因是一台家里电脑的抓包：到 Cloudflare 下行丢两成、往返 230 毫秒，还会整段断 20 秒到 3 分钟）。被控端：每条到服务器 / 代理的 TCP 连上后设 `TCP_MAXRT` = 90 秒（`TcpConnector`；Windows 默认重传约 19 秒就掐连接，建立连接的超时不变），SignalR 的 `ServerTimeout` 90 秒（Ping 仍 15 秒一次）。服务器：`/hubs/agent` 的 `ClientTimeoutInterval` 90 秒，被控端的两条 WebSocket（`/hubs/agent`、`/ws/remote/{id}/agent`）等 pong 90 秒（`AgentKeepAlive`，按路径分两个互斥的 `UseWebSockets`），网页的照旧 30 秒。代价是被控电脑真没了时服务器要多等一会儿：最多 90 秒才显示离线，进行中的远程最多 90 秒才算数据通道断开（之后再过 30 秒结束会话）。`/hubs/agent` 只用 WebSocket、不先协商（`SkipNegotiation`）；超时、断网不退到 SSE / 长轮询（那种网络上它们更糟），只有 WebSocket 握手被明确拒绝（收到不是 101 的回应，401 / 403 / 404 / 3xx 除外）时下一次连接才先协商、允许退回（`HubTransportPolicy`，每次连接按上一次的结果定）。

**数据面**（帧格式定义在 `PrivateChat.Contracts`，浏览器那份在 `web/src/features/remote/protocol.ts`，详见附录 C）

- WebSocket 二进制消息，一条一帧：1 字节类型 + 载荷。中继按消息转发、不解码不落盘，只看第一个字节：只看模式下丢掉控制端的输入帧（Agent 也再丢一遍）。对端连上 / 断开时中继给另一端发一条文本消息 `{"type":"peer","connected":…}`，Agent 据此开始 / 暂停采集。服务端 15 秒发一次 ping、收不到 pong 就断开（手机掉线、笔记本合盖没有 FIN，不设超时的话会话会一直挂着）：控制端 30 秒，被控端 90 秒（见上面第 10 条）。
- **弱网流控**。控制端解出画面后用 `FrameAck` 回传该帧的时间戳，收到 Agent 的 `Ping` 就立即回 `Pong`。Agent 分别估计线路往返时间和画面解码确认耗时，遇到持续排队就降低目标码率，线路恢复且画面需要时再逐步上调。"持续"按时间算（被控端 0.8.4 起）：确认至少连着两次、而且持续 100 ms 以上都比基准晚过阈值才降——以前按"连着两次"算，30 fps 时两次确认只隔 33 ms，控制端处理一帧偶尔慢一下就会连成两次，码率被一次次冤枉地往下压（模拟里同一台偶尔卡 100 ms 的控制端，十组随机数里码率最低点的中位数：以前 20 fps 时 272 kbps、30 fps 时 140；按时间算以后分别是 340 和 618）。**线路空着时不降**（被控端 0.8.18 起，用户 2026-12-05 定的）：该降的时候先看最近一秒实际发了多少（画面加声音），不到目标码率的四分之一就不降、只记一次 `IdleHolds`——这时确认晚是线路自己的起伏，不是发多了。起因是线上遥测：一条往返 0.4–0.8 秒、常有几百毫秒抖动的线路上，画面基本不动时每秒只发几 kbps，目标码率却一次次被压到 100 kbps 的下限、自动档一半时间停在 960×540，画面一动就又糊又小。画面在动、发得多时照样按原来的规则降（`RemoteRateControlTests` 里两种都有）。画面和声音共用发送预算，预算用尽或有太多画面在途时暂停采集新画面。工具栏显示实际码率和往返时间；自动档因为网络慢降了分辨率，或者目标码率低于上限的四成而且不到 2 Mbps 时提示“网络较慢”（上限调高以后，5 Mbps 不算慢）。
- **系统声音**。控制端从 `VideoConfig` 得知 Agent 支持声音，当浏览器能解码 Opus 且声音开关打开时发送 `SetAudio`。Agent 通过 WASAPI 环回采集 Windows 默认播放设备，以 48 kHz 双声道、每包 20 ms 编码 Opus，和画面走同一条 WebSocket。音频目标码率随网络调整为 32 或 64 kbps。持续静音时停止发包，关掉声音或控制端离线会释放采集设备。控制端用 `AudioDecoder` 解码、用 Web Audio 播放。开关默认打开，选择保存在本机浏览器里。浏览器限制自动播放时，点击声音按钮即可开始播放。
- 控制端用 `VideoDecoder`（H.264，Annex B，codec 字符串取自关键帧里的 SPS，`optimizeForLatency`）解码到 canvas（object-fit: contain）；解码出错就丢掉解码器、请求关键帧。键盘按物理键位（`e.code` → 扫描码集合 1，0xE0xx 为扩展键；SendInput 按扫描码注入时 NumLock 是不带扩展的 0x45，Pause 发不了）发送，与两边的输入法、布局无关；中文等文字用"输入文字"框发 `Text` 帧（Agent 用 `KEYEVENTF_UNICODE`）。Mac 的 ⌘ 当 Ctrl 发。
- 剪贴板：只在控制模式下同步，单次最多 1 MB（浏览器发送前截断在字符边界上）。控制端 Ctrl+V 时先把本机剪贴板的文字发过去再发按键，Agent 写好剪贴板之后才处理后面的键鼠（不然会粘出旧内容）；被控端会话开始后新复制的文字发回控制端（会话前剪贴板里已有的不发，可能是密码）。
- 普通托盘会话识别到锁屏或 Windows 安全提示时（被控端 0.8.12 起），网页遮住最后一帧，被控端暂停键鼠、文字和双向剪贴板。回到普通桌面后恢复，锁定期间复制的文字和先前排队的输入都会丢弃。控制端换窗口或重连时，被控端会重新确认桌面状态。
- 失焦、切到后台时控制端发 `ReleaseAll`；Agent 记住按下没松开的键和鼠标键，控制端断开、会话结束时全部松开。鼠标键按 `PointerEvent.buttons` 位图同步（同时按两个键也不会卡住一个）；点在画面外的黑边上不发点击；Mac 上按住 ⌘ 时的键浏览器不发 keyup，按下后立刻补松开。
- 同一个人在别的窗口 / 设备上打开同一次远程会顶掉这边的连接（4000）：这边显示"已在别处打开"，可以点"在这里继续"抢回来，离开页面时不结束会话。
- 解码器报错后等关键帧期间丢掉的帧也回确认，Agent 收到请求关键帧时清空在途窗口，画面恢复只要一个往返。
- 被控端 0.8.23 的标准线路在持续拥塞时单次降速最多一半，确认字节不足时只降两成。空闲保护不再延迟恢复，及时确认的小帧在一个调节周期累计达到预算的四分之一也可试探升速。控制端重连时清空旧线路样本和网络降档，保留 CPU 保护。
- 控制端跟不上时请被控端少发（被控端 0.8.4 起）：中继上 Agent 靠"画出来才确认"控制发多快。控制端解码、画画慢（旧手机、旧平板）时确认越来越晚，Agent 看着和网络堵了一样，会把码率越压越低——可帧变小了控制端照样解不过来，画面只会越来越糊。所以由控制端自己看（`FrameRateGovernor`），只看本机的两样东西，网络慢不算在里面：每 100 ms 往自己的消息队列里投一条，看主线程排了多久才轮到它（解出来的帧、收到的消息都在这条队里排）；解码器里压着几帧。这一秒里"最好的时候"主线程也排着 50 ms 以上的队（不随帧率放宽：Agent 看到确认晚 60 ms 以上就当网络堵），或者解码器里一直压着 2 帧以上，连续 1 秒、而且这一秒里确实在出画面，就发 `MaxFps` 请 Agent 每秒最多发它这一秒实际解出来的八五成。看"最好的时候"是为了不把网络抖一下、一次送来一批帧当成跟不上。改了之后等排着的帧消下去（最多 10 秒）再看要不要接着降。之后连续 15 秒都很轻松（主线程几乎不排队、解码器里最多一帧；画面不动时也算）就放开两成；放开前看一眼量到的解一帧要多久，按新的帧率解不过来（超过帧间隔的八成）就不放。在哪个帧率上跟不上过记 2 分钟，往上放开时不再试到那么高；一帧解得比半个帧间隔还快时这个记录作废。Agent 收到更低的上限时，把最近 5 秒里因为确认晚降的码率补回来（那是控制端在排队，不是网络），之后 3 秒里确认晚也不降、也不往上加，让排着的帧消下去。页面刚回到前台、刚建解码器时先缓 2 秒；换到快速线路、对面换了连接时上限作废。
  - 新网页一连上就发一个 `MaxFps(0)`，意思是"我跟不上时会说"。Agent 收到过它才按画质设置的帧率（最高 30）发；没收到过（还没更新的旧网页，PWA 要用户点了更新才换）就照旧按以前的帧率发：画面长边不超过 1280 时 20 帧、再大 15 帧（就是以前流畅 / 清晰两档的）——旧网页在慢设备上跟不上 30 帧又说不出来。老版本 Agent 不认识 `MaxFps`，直接忽略。

**Agent v1 实现**

- 截屏：桌面复制（DXGI Desktop Duplication，显卡上缩放并转成 NV12）或 GDI（`BitBlt` / `StretchBlt` 把屏幕按物理像素采到 32 位 DIB，使用 HALFTONE 缩放并画入鼠标指针），怎么选见下面"截屏和编码器怎么选"。Agent 将画面分块比较（桌面复制会说哪些区域变了，只比那几块），根据变化面积、最近几帧的实际大小和剩余预算选择编码质量。大面积变化先发出操作结果，画面停下后再用空闲带宽逐步补清文字。
- 编码：显卡的硬件 H.264 编码器（异步 MFT）或 Media Foundation 软件 H.264 编码器（`CLSID_CMSH264EncoderMFT`，同步 MFT），都接收系统内存里的 NV12（BT.709、16–235），使用 Main profile、低延迟、无 B 帧。优先按质量编码（硬件编码器不能按质量的，在固定 QP 下逐帧给 QP），都不支持时退回固定码率。控制端连上、请求刷新或切换显示器 / 画质时发送关键帧，关键帧前带 SPS / PPS。
- **截屏和编码器怎么选**：
  - 为什么：GDI 截屏在开发用的笔记本上一帧 17–33 ms（30 帧时一帧的时间全花在这上面），桌面复制 1–2 ms；软件编码器整屏在动时弱一点的电脑赶不上 30 帧，Intel Quick Sync 编 1080p 一帧约 4.5 ms。只要 Windows 10 起；硬件编码要支持到 NVIDIA Pascal（GTX 1050 Ti / 1080）、AMD Polaris（RX 580）、Ryzen 7840HS（Radeon 780M）和 Intel 核显。全是手写的互操作（D3D11 / DXGI / 视频处理器、Media Foundation），不加 NuGet 包。
  - 桌面复制（`Video/Dxgi/`）：在这块显示器所在的那张卡上建 D3D11 设备（双显卡笔记本上必须是那张卡），`IDXGIOutput5.DuplicateOutput1` 只要 8 位 BGRA（没有就 `IDXGIOutput1.DuplicateOutput`）。每次采集 `AcquireNextFrame(0)`：有新画面就拷进自己留着的纹理，`ID3D11VideoProcessor` 一步缩放 + 转成 NV12（BT.709、16–235，和编码器的输入类型一样；屏幕旋转也在这里转回来），读回系统内存。画面里没有鼠标指针：按 `GetFramePointerShape` 的形状（单色、彩色、带掩码的彩色）在 CPU 上按原始大小画进 NV12（和 GDI 的 `DrawIconEx` 一样大），只动了鼠标时不用新画面也重画（控制端也支持本地画指针时不画，改发 Cursor 帧，见附录 C 的 0x03）。变化区域、移动区域（源和目标都算）缩到编码尺寸、四边多扩 2 个源像素（缩放会渗一点），加上鼠标的新旧位置，换算成 64×64 的块交给采集循环（`CapturedFrame.ChangedHint`），没标的块不比、算没变；没有上一帧时整幅都比。没有新画面（`WAIT_TIMEOUT`）返回留着的那一帧；`ACCESS_LOST`（切桌面、改分辨率、全屏程序）下一次重建复制；`E_ACCESSDENIED`（锁屏、UAC）记成在安全桌面上；设备被移除 / 重置重建一次，再来、`UNSUPPORTED`、`NOT_CURRENTLY_AVAILABLE`（同时复制桌面的程序超过 4 个）、视频处理器建不起来、别的意外错误码，这次远程都退回 GDI。都不抛到采集循环里（那里的异常会结束远程）。列显示器还是 `Screen.AllScreens`（编号、坐标和 GDI 一样，多了 `\\.\DISPLAYn` 的名字，桌面复制靠它找对应的输出），每帧都调、不碰 DXGI；构造很便宜（第一次采集才建设备），列显示器上报时也用它。
  - 硬件编码器（`HardwareH264Encoder`）：设置和软件编码器一样（低延迟、无 B 帧、GOP 很长、Main profile——快速线路的 SDP 写死了 4d001f），系统内存里的 NV12 进（零拷贝的显存纹理以后再做）。`Encode` 提交这一帧，等到这一帧的输出（按时间戳对，最多 max(100 ms, 3 帧的时间)）才返回，晚到的前几帧的输出扔掉：采集循环按"这一帧的输出"记账（画质规划学到的大小、控制端确认用的时间戳）。连着 3 次等不到、或者 MF 报错就抛 `EncoderFailedException`。等不到的那一帧（返回 null）采集循环当没发出去：下一轮整幅编一个关键帧重发——那一帧已经记成了"上一帧"，不重发的话画面不动、画质也补到顶了时，中继上这次的变化一直到不了控制端。逐帧质量：能按质量编（Quality + `AVEncCommonQuality`）就照软件编码器那样；不能就看在固定 QP 下能不能逐帧改 `CODECAPI_AVEncVideoEncodeQP`，质量换成 QP：qp = 44 − 质量 ÷ 3.5，夹在 10–51（和软件编码器的"0 ≈ QP 44、70 ≈ QP 24、100 ≈ QP 16"对得上）；都不行用固定码率。建好后先编一帧，500 ms 内没有输出算起不来，接着试下一个。
  - **探测在前**（最要紧的一条）：新的原生路径（D3D11 / DXGI / 视频处理器的 vtable、异步硬件 MFT）写错一个槽位、碰上驱动的毛病就能把进程带崩，而被控端是帮家里人的那个程序。所以每条新路径先在探测子进程（`--probe-hardware`，见下面"远程协助遥测"）里用远程时的同一个类走一遍：每块显示器用桌面复制按原始尺寸采 10 帧、1280×720 采 10 帧，全都尺寸对、没出错才算 `Duplication.Ok`；每个硬件编码器经 `HardwareH264Encoder` 试编 30 帧，每帧都出来了才算。默认（`auto`）时远程只在验证过的显示器上用桌面复制（`ScreenCaptures`），只用验证过、而且能按质量或逐帧 QP 编的硬件编码器（`VideoEncoders`：和抓屏的显示器同一张卡上的优先，挑不上就用软件编码器；编码器按名字挑，同厂商的两张卡——核显加独显——各列一个同名的，所以同名的每一个都试编通过才算，按质量 / 逐帧 QP 也取它们都行的）；别的照旧 GDI + 软件编码器。验证结果是 `HardwareTelemetry.ValidatedOutputs` / `ValidatedEncoders`（内存里，跟着最新的快照，每次建编码器时现问）：
    - 还没探测完（刚装好、换了版本 / 驱动 / 显示器、还在等那 30 秒）、探测没做完（超时、崩溃、退出码不是 0）：什么都不算验证过。没做完的结果也存盘沿用，所以驱动在探测里出过事的电脑，换版本 / 驱动之前一直是 GDI + 软件编码器。
    - 指纹不只在连上服务器时对：每次远程开始前（建截屏、问编码器之前）和显示设置变了时也现算一遍（注册表 + 显示器列表，很便宜），和验证结果所属的那次探测的不一样——连着服务器的这几天里 Windows 更新装了新显卡驱动（不用重启、连接也不断）、插拔了显示器——就当场作废：这次远程用 GDI + 软件编码器，没有远程的时候重探（`HardwareTelemetry.Recheck`）。远程中途作废的，之后重建编码器时就用软件的；已经在用的桌面复制这次远程不换。
    - 锁着屏时的临时结果：编码器算（编码不受锁屏影响），显示器不算（桌面复制被拒）。
    - 探测的做法也算进指纹（`HardwareTelemetry.ProbeMethod`）：做法变了，同一个版本号下存着的老结果作废、重探一次，老做法验证的不能拿来放行。
    - 0.8.11 起，按二维 NV12 的行距逐行读取亮度、色度两个平面并跳过填充。部分 Radeon 驱动返回的 `DepthPitch` 等于亮度平面的跨度，以前据此判定整帧空间不足会错误地回退到 GDI。升级后会重新探测，用诊断里的显示器验证结果和采集耗时确认实际效果。
    - 关了遥测（`PRIVATECHAT_AGENT_TELEMETRY=off`）就不探测，也就一律 GDI + 软件编码器。
  - 远程中途出错不结束远程：桌面复制出错，这次远程退回 GDI（日志"截屏改用 GDI（桌面复制不能用：…）"，遥测里记一条出错、截屏方式跟着改；第一次采集、刚换了显示器时就建不起来的——同时复制桌面的程序太多之类——也记一条，同一个原因只记一次）；硬件编码器出错（`Encode` 抛出，别的异常也一样对待）记一条，`VideoEncoders.MarkFailed` 之后这个进程里不再选它，这次远程之后都用软件编码器，下一轮马上重建、从关键帧开始。出错的那个放到线程池上关（连着超时多半是它卡在驱动里，关它也可能卡住；在采集线程上关就建不了软件编码器、画面停住），5 秒还没关完记一笔。锁屏期间快速线路保活时出错，当场换上同样大小的软件编码器接着保活。
  - 先采这一帧、再（需要时）重建编码器、再比较变化：桌面复制第一次采集才知道这块显示器接在哪张卡上（编码器挑同一张卡上的），日志里写的也是这一帧实际怎么截的。建编码器那一行日志的最后写着编码器和截屏方式，比如 `编码 1280x720 30 fps，码率上限 8000 kbps，显示器 0，画质 自动，编码器 Intel® Quick Sync Video H.264 Encoder MFT（硬件），截屏 桌面复制（Intel(R) UHD Graphics）`（e2e 按前面那一截认这一行，所以只往最后加）。没用上硬件编码器的原因记一行"编码器：…"；探测验证过的硬件编码器这次起不来，也记进遥测的出错。
  - 统计里的两个数现在量的是：采集 = `Capture`（GDI：截屏、缩放、画鼠标、拷出像素；桌面复制：取帧、显卡上缩放转 NV12、读回、画鼠标）+ 比较变化；编码 = 转 NV12（只有 BGRA 的来源要转）+ `Encode`（硬件编码器包括等它出这一帧）。建编码器的时间（硬件的要几十到几百毫秒）不算在里面。
  - 环境变量（排查、测试用；强制的照样出错就退回）：`PRIVATECHAT_AGENT_CAPTURE=auto|dxgi|gdi`（dxgi = 没验证过也用桌面复制）、`PRIVATECHAT_AGENT_ENCODER=auto|hardware|software`（hardware = 没验证过也用硬件编码器：一个都没验证过时把 `MFTEnumEx` 列出的硬件 H.264 编码器挨个试）。
  - 测试：单元测试（纯计算）覆盖变化区域换成块（缩放、边上取整、1366×768 这种尺寸）、只比候选块和 NV12 的比较、挑编码器的顺序和跳过出过错的、质量换 QP；`--selftest --capture dxgi|gdi|pattern --encoder auto|hardware|software` 打出选了哪个编码器、哪种截屏和每帧耗时（桌面复制要解了锁跑）；`web/e2e/remote.cjs --encoder hardware` 用硬件编码器把整套远程用例再跑一遍，并断言"编码 …"那一行写的是（硬件）编码器、中途没换回软件的；`E2E_REAL_SCREEN=1` 那一段打出用的是哪种截屏，`PRIVATECHAT_AGENT_CAPTURE=dxgi` 时断言用上了桌面复制；`remote-lines.cjs` 把这两个环境变量交给被控端，每一段打出编码器和截屏方式。
- **画质**（被控端 0.8.6 起）：工具栏一个"画质"菜单，控制端选了就发 `SetVideo`（档位 + 最大宽高 + 帧率 + 码率上限），选择记在本机浏览器里（`remote.video`）。数以网页发的为准，被控端只夹到范围内（宽 320–3840、高 240–2400、1–30 fps、500–20000 kbps）。分辨率都是等比缩、不放大：
  - 自动（默认，控制端什么都没说时也是它）：最大 1920×1200、30 fps、码率上限 8 Mbps、补清晰补到质量 85，分辨率随网速和这台电脑的性能自动降（见下）。
  - 流畅：最大 1280×800、30 fps、4 Mbps、70；清晰：最大 1920×1200、30 fps、8 Mbps、85；原画：原始分辨率（最大 3840×2400）、30 fps、16 Mbps、90。
  - 自定义：分辨率 原始 / 2560×1600 / 1920×1200 / 1600×1000 / 1280×800 / 960×600，帧率 30 / 24 / 20 / 15 / 10 / 5，码率上限 1 / 2 / 4 / 8 / 12 / 16 / 20 Mbps，补清晰到 85；第一次打开是 1920×1200、30 帧、8 Mbps。不给 60 帧（全项目的帧率上限都是 30）。
  - 码率上限是天花板：网络不好时实际码率照样往下调（上面的弱网流控），只是不超过它。为什么调高：家里到 Cloudflare（大阪）只有几毫秒、不丢包，卡和糊是因为以前的上限太低（流畅 2.5 Mbps、清晰 6 Mbps），翻页、拖窗口这种大变化一来码率预算就花光，只能少发几帧、每帧再糊一点。
  - 只有自动档改分辨率（`AutoResolution`）：在设置的框、1280×800、960×600 三级里选（按屏幕等比缩，不比上一级小的不要：1280×720 的屏幕只有 1280×720、960×540 两级）。网络：目标码率连续 5 秒低于 400 kbps × 这一级像素 ÷ 1280×800 的像素就降一级，连续 10 秒高于 900 kbps × 上一级像素 ÷ 1280×800 的像素升一级（1280×800 上就是以前流畅档的 400 / 900，1920×1200 上是 900 / 2025）；降只在画面在动时算（上一次采集画面变了，或者最近 300 ms 里变过）：画面不动时码率控制没有大帧可看、目标码率不往上涨，刚连上时还停在起步的 600 kbps，比 1920 宽的屏上第 0 级的门槛（810–900）还低，不动的桌面不能因此降；升不管画面动不动。换线路（中继 ↔ 快速线路）时因为网络慢降的退回去重新判断。电脑：用 Windows 自带的软件 H.264 编码器、GDI 截屏时（没有验证过的硬件编码器、桌面复制的电脑上），弱一点的机器整屏在动时赶不上 30 帧——画面持续在动时，采集加编码一帧的时间（指数平均）连续 3 秒占了一帧时间的八成五以上就降一级（量的两帧之间隔了半秒以上说明中间画面停过，从头数；只看在这一级上真量到的帧，换了一级就从头量——从小的一级按像素折算上来的估计，在截屏占大头的电脑上偏高很多，会把不忙的电脑也算成忙；换级后的头两帧不算，头一帧是关键帧、偏重，看降得有没有用时也一样），60 秒内不升回那一级之上；之后往上升（不管为什么升）都要先估：按像素数折算，上一级每帧要用的时间得在一帧时间的六成以内（最近 10 秒画面没动、量不到就先升，真忙不过来会再降）。降了之后在新的一级上量够 2 秒（画面在动的时间，至少 10 帧），每帧没比降之前（忙的那 3 秒里量到的平均；某一刻的指数平均抖得够把结论翻过来）快 15 % 以上就退回去，换屏幕或画质设置之前不再因为电脑忙降：用 GDI 截屏时是按原始尺寸截、缩小时还要 HALFTONE 缩放，这一块不随输出分辨率变小（桌面复制在显卡上缩放，一帧一两毫秒，不会慢在这里），慢在它上面的电脑降了只会更糊、照样卡（控制端照样显示"对方电脑忙不过来"和采集、编码各多少毫秒，看得出慢在截屏）。还没下结论就因为网络换了一级，这次降不算（不留"60 秒不升""升之前先估"）。设置的值或屏幕变了才从最大的一级重新开始：网页每次重连都重发同一份设置，那不算变（之前因为电脑忙降的、"60 秒不升"都留着）；切到别的档再切回自动档算变。
  - 流畅 / 清晰 / 原画 / 自定义的分辨率是固定的，弱网时也不降（以前流畅档弱网降到 960×600 的做法挪进了自动档）。
  - 每秒的 `Stats` 多带三样：平均每编一帧采集（含比较变化）、编码（含转 NV12）各用了多久（桌面复制、硬件编码器时各量的是什么见上面"截屏和编码器怎么选"），和标志（自动档因为网络 / 电脑降了分辨率；这一秒编了至少 5 帧、采集加编码平均占了一帧时间的八成五以上，就是这台电脑忙不过来）。以前看不出卡是网络还是对方电脑，现在控制端据此显示"对方电脑忙不过来"，鼠标放上去看得到每帧多少毫秒，提示调低分辨率或帧率；自动档已经降了的写"已自动降低分辨率"。
  - 和老版本：新网页每次应用设置（用户改了、被控端重连）都先发 `SetVideo` 再发 `SetQuality`（自动、流畅 → 流畅；清晰、原画 → 清晰；自定义的框是原始分辨率或宽于 1280 → 清晰，否则流畅）。0.8.6 起的被控端从现在这个控制端收到过 `SetVideo` 就不再理 `SetQuality`；换了控制端（重连、被别处顶掉）重新看，因为顶掉它的可能是还没更新的旧网页，只会发 `SetQuality`（画质设置本身不变，和以前一样）。中继先通知被控端对端已连上、再转发新控制端的帧，所以新网页的 `SetVideo` 总在重新看之后到。老被控端不认识 `SetVideo`，按 `SetQuality` 换到最接近的档。旧网页按"目标码率低于上限的四成"提示网络较慢，上限 8 Mbps 时 3.2 Mbps 以下都算慢；没发过 `SetVideo` 的控制端在 `Stats` 里看到的上限最多 5000，门槛就和新网页一样是 2 Mbps。`VideoConfig` 里没有"认得 SetVideo"那一位（被控端 ≤ 0.8.5）时，网页照旧显示流畅 / 清晰两个按钮。网页收到 `VideoConfig` 时什么都不回：老被控端每次 `SetQuality` 之后都会重发 `VideoConfig`，回了会来回打转。
  - 测试：`VideoSettingsTests`（档位表、夹范围、老两档的对应）、`AutoResolutionTests`（时间都是传进去的）；被控端的两个钩子（只在测试模式下生效）装成两种慢电脑：`PRIVATECHAT_AGENT_TEST_ENCODE_DELAY_MS=毫秒` 每编一帧多等这么久 × 像素数 ÷ 1280×720（编码慢，降分辨率有用），`PRIVATECHAT_AGENT_TEST_CAPTURE_DELAY_MS=毫秒` 每截一次屏多等这么久、不管截多大（截屏慢，降了没用，自动档应该退回去）。测试画面（`--source pattern` / `busy`）不变的部分按尺寸画一次存着，每帧只改会变的几块：e2e 跑的是 Debug 版，以前逐像素画整屏一帧要 60 多毫秒（1920×1080 一百多），没加钩子自动档也会认定测试的电脑忙不过来；现在 Debug 版 1280×720 采集到编完一帧约 10 ms。
- 30 fps 是上限，而且要网页说过"跟不上时会说"才用（见上面的 MaxFps；旧网页仍是 20 / 15）：画面不动时不发；大面积变化（翻页、拖窗口、视频）时码率预算不够，帧率会自己低于 30；控制端跟不上时按它要的降。（被控端 0.8.4 起；以前是 20 / 15 fps。）采集按小数毫秒排时间（33.3 ms 一帧），不会因为取整跑到 30.3。换显示器用 `SelectMonitor`，输入坐标按所选屏幕换算。
- 注入：`SendInput`（鼠标绝对坐标按虚拟桌面 0..65535 归一化，键盘用扫描码 + 扩展键标志，滚轮 120 一格）。
- 托盘模式只在 WTS 明确报告 `Unlocked`、输入桌面为 `Default`、前台没有系统的 `System32\consent.exe` 时开放采集。这样也能识别仍在 Default 上的锁屏幕布和 UAC 提示。若 `OpenProcess` 受限，按前台 PID 查询映像或进程快照并核对会话。状态无法确认或桌面复制被拒时，按安全桌面暂停画面和操作。
- 服务模式由桌面监控和会话授权决定能看哪一段。只有允许查看的 `SecurePrompt`、`LockScreen` 段可以在 DXGI 被拒或拿不到真画面时临时用 GDI。`Unknown` 保留采集源的 `SecureDesktop` 拒绝状态，继续暂停。恢复后整幅重新比较并发关键帧。暂停时服务模式用黑帧保活，托盘模式仅在上一幅已准许的画面仍有效时复用它。
- 显示器电源请求只在控制端已连接、最近 2 分钟内有键鼠操作且探测到已解锁的普通桌面时生效。只看或持续空闲时，系统照常按本机策略熄屏、休眠或锁定。`SessionDisplayPowerHost` 用同一个持久线程申请和释放请求。断连或结束会话会立即通知该线程释放，采集线程卡住、连续 5 秒没有更新也会释放。在上述活动条件下抓屏被拒，额外的显示器唤醒尝试至少间隔 5 秒。
- 系统仍确认桌面正常而 DXGI 报 `E_ACCESSDENIED` 时，暂停期间每秒试采一次，丢弃试采画面。持续被拒时按 10 秒、30 秒、之后每 60 秒调用 `ReopenForDenial` 请求释放设备并重新枚举输出，断连或恢复后重置退避。被拒后重开时，显示器暂时脱离桌面会继续等待重新接入，保留 DXGI 采集路径。
- 网络：.NET 的 HttpClient / SignalR / ClientWebSocket，跟随系统代理。TLS 默认用 Windows 自带的 Schannel，但 **Windows 10 及更早没有 TLS 1.3**（Windows 11 / Server 2022 才有）：Cloudflare 区域的"最低 TLS 版本"设成 1.3 时，这些电脑用系统 TLS 在申请设备码这一步就连不上（浏览器自带 TLS，网页照常能开）。
- 所以系统没有 TLS 1.3 时，Agent 改用**程序自带的 TLS 1.3**（`AgentTransport`，BouncyCastle），不要求服务器降到 TLS 1.2。环境变量 `PRIVATECHAT_AGENT_TLS=bundled|system` 可以强制（排查、测试用）。
- **后量子（迁移第 1 期，被控端 0.8.18 起）**：自带的 TLS 首选后量子混合密钥交换 X25519MLKEM768（RFC 10024，ML-KEM-768 加 X25519），一开始同时发混合和 X25519 两份密钥（服务器不认混合组也不用多一个来回），套件 AES-256-GCM 在前（`PostQuantumTls`）。Cloudflare 边缘只认混合组里的 X25519MLKEM768（SecP256r1MLKEM768 / SecP384r1MLKEM1024 / 纯 ML-KEM 都不认）。
  - BouncyCastle 2.7.0（2.8 测试版也一样）的协议层会做混合交换，但 `BcTlsCrypto.HasNamedGroup` 不认混合组，默认就被筛掉了：`PostQuantumTls.Crypto()` 按两半各自支不支持来算。2026-12-05 实测这样连 Cloudflare 谈出 X25519MLKEM768（trace 的 kex 也是），测试项目里对着 OpenSSL 3.5 的 SslStream 也谈得出来。
  - Windows 11 的系统 TLS 也有这个组，但默认不开、家里人也不会去开。所以 **Windows 11 只有系统 TLS 开了 X25519MLKEM768 才用系统的，没开就和 Windows 10 一样用自带的**。怎么看：`SystemTlsProbe` 在本机回环上开一个只收不答的口子，让 SslStream（和 HttpClient 同一条路）发一次握手，读 ClientHello 里的 supported_groups（`ClientHelloGroups`），每个进程看一次；看不出来按没开算。例外：系统代理不是 HTTP 代理时自带的这一路用不了它，这时仍用系统的（经典密钥交换，但连得上）。每台服务器在进程里只定一次（处理器和改写后的地址是分开问的，答案中途变了请求会明文发出去）。
  - `PrivateChat.Agent.exe --tls-info https://服务器/` 打印这台电脑的判断：系统有没有 TLS 1.3、系统 TLS 报了哪些组、连这个服务器用哪一种。
- **要登录的系统代理（0.8.18 起）**：代理回 407 时两条路都用 Windows 集成登录，身份是当前登录 Windows 的用户（装成服务时是机器账户），不需要、也不存密码，和浏览器一样。之前两条路都不处理 407（.NET 默认不给代理任何身份），遇到要登录的代理就连不上。
  - 系统 TLS：启动时 `HttpClient.DefaultProxy.Credentials = CredentialCache.DefaultCredentials`，HttpClient 和 ClientWebSocket 都用它；只对系统设置的代理生效，不发给服务器。
  - 自带 TLS：`ProxyTunnel` 自己走 CONNECT。代理报了 Negotiate 先用它（域里是 Kerberos，不在域里 Windows 自己退到 NTLM），不行再用 NTLM（.NET 的 `NegotiateAuthentication`）。NTLM 的几步必须在同一条连接上：407 的正文读掉、连接接着用；代理关了连接就重连、从第一步重来，最多 8 轮。
  - 只认用户名密码（Basic 等）的代理没法自动登录：抛 `ProxyLoginException`，连接说明里写"系统代理要求登录"，告诉家里人问管网络的人或关掉代理；Windows 身份没被接受时也是这一条。
  - 测试：`ProxyTunnelTests` 用按剧本回话的假代理验几步的走法（保持连接、关了重连、只认 Basic、身份被拒）；`remote.cjs --agent-tls13 --proxy-ntlm` 让真的被控端经本机一个要 NTLM 登录的假代理（`e2e/ntlm-proxy.cjs`，不验密码，只看三步走在同一条连接上、第三步带着 Windows 用户名）跑整套远程用例。
  - 只做最少的事：只说 TLS 1.3（服务器不收就连不上，不回退到 1.2）、不带客户端证书；**证书链和域名仍然交给 Windows / .NET 校验**（`X509Chain` + 系统受信任根证书、必须是服务器身份验证用途、`MatchesHostname`），和系统 TLS 同一套规则。
  - 接法：.NET 对 `https://` 一定会自己套一层系统 TLS，所以这一路把地址改写成 `http://` / `ws://`，在 `SocketsHttpHandler.ConnectCallback` 里自己建连接（直连，或经系统代理 `CONNECT`）并握手，再把加密流交给 .NET；每个处理器只给一台服务器用，不跟随重定向。REST、SignalR（协商请求 + 自建 WebSocket）、远程画面的 WebSocket 三条连接都走它。BouncyCastle 的流是阻塞式的，包了一层让读和写各走各的（WebSocket 要一边等着读一边写）。
  - 为什么选 BouncyCastle：纯托管代码（没有内存破坏这一类漏洞，也不用自己写原生互操作），官方 NuGet 包、MIT 许可、一直在维护；2.x 系列的已知漏洞只有 2024 年的 3 个中危（证书解析耗 CPU、Ed25519 死循环、TLS 1.2 RSA 密钥交换的计时侧信道），都在 2.3.1 修复，其中没有影响 TLS 1.3 客户端握手的。备选的 rustls 核心更受推崇，但要随程序带原生 DLL、自己写一层非托管互操作——它 2026-10 的安全公告正是这一层的内存生命周期问题；OpenSSL 没有官方的 Windows 二进制。版本在 `Directory.Packages.props` 里固定，升级前看发布说明和安全公告。
  - 测试：`web/e2e/remote.cjs --agent-tls13` 让 Agent 经本机一个只收 TLS 1.3 的入口（`e2e/tls13-proxy.cjs`，临时自签证书，Agent 靠只在测试模式生效的 `PRIVATECHAT_AGENT_TEST_CA` 信任它）把整套远程用例再跑一遍，并断言三条连接都是 TLS 1.3；这个入口的密钥交换只收 X25519MLKEM768，连得上就说明自带的 TLS 用上了后量子。`PostQuantumTlsTests` 对着 OpenSSL 验握手和 ClientHello 的解析。
- 自动升级（`Updater`，0.6.2 起）：web 镜像构建时在安装包旁边生成一份清单 `/downloads/PrivateChat.Agent.json`（版本、大小、SHA-256）。Agent 启动后约 10 秒检查一次，成功建立新的服务器连接可提前触发；SignalR 短暂断线后的自动重连只刷新设备状态。平时每 6 小时检查，发现高版本便下载安装包、核对大小和 SHA-256，替换原程序并重启。
  - 手动更新（Windows 托盘，0.8.10 起）：右键托盘图标选择「检查更新…」，可查看当前版本。发现新版时，窗口显示版本号和下载大小，点「立即升级」后才开始本次下载。选「稍后」会让当前进程将该服务器的这个版本暂缓自动安装 30 分钟；再次手动检查可以立即升级。手动和自动更新共用文件校验、会话保护与失败回滚。关闭自动检查的用户仍可手动升级发布版。
    - 装成系统服务后（2026-12）托盘里也有「检查更新…」：界面进程经管道发 `checkUpdate`（不带参数，不能指定版本、地址或文件），服务按平常的手动检查查一次、下载、核对签名、经 `ServiceUpdate` 换版本，进度用 `updateProgress` 通知发回托盘窗口，最后回一句结果；不再问「立即升级 / 稍后」（点了菜单就是要升级），正在远程、正在设置时照样推迟；关窗口发 `cancelUpdate` 停下这一次（`ServiceUpdateCheck`）。
  - 0.8.11 的托盘窗口显示首字节等待、下载字节数、近期速度、校验和安装阶段。本机日志区分网络下载与完整缓存命中，并记录网络与校验耗时。
  - 管理员可以在设备的「诊断」里查看最近一次自动或手动检查的时间、受检版本、目标版本、阶段、耗时和失败类别。设备每次检查只上报阶段变化，服务端每台保留一条；设备报告已开始重启后，目标版本重新上线才会确认升级成功。旧设备没有报告时显示未上报。启用遥测的 Agent 会暂存在本机的最后一条待送状态，恢复连接后向原登记站点重试。
  - 信任谁：只信自己配置里的那台服务器，走的是和平时一样的连接（证书照常校验、带 Access 通行令牌）。服务器本来就能让 Agent 不经同意开始远程（PIN、免同意名单都是它说了算），升级没有给它更多的权力；SHA-256 防的是下载坏了、截断了、半路被改了，不是防服务器本身。后量子第 2 期（2026-12）起，核对完 SHA-256 还要核对发布签名（`Updater.VerifySigned`，和服务的自动升级同一个规矩 `ReleaseSignature.VerifyUpdate`）：服务器被人拿下也只能让大家升到签过名的版本；没签名、签名不对的删掉下载的文件、这次不换，管理员诊断里算"签名"。测试栈的安装包没签名，自动化测试设 `PRIVATECHAT_AGENT_TEST_UNSIGNED_UPDATE=1` 跳过（只在 `PRIVATECHAT_AGENT_TEST=1`、而且不是以 SYSTEM 跑时生效；服务的自动升级没有这个开关）。
  - 怎么换：正在运行的 exe 在 Windows 上可以改名，所以先把自己改名成 `.old`，把新文件放到原来的位置（开机自启登记的就是这个路径，不用动），按原来的启动参数启动新版本，等它置位一个命名事件报"我起来了"才退出；新版本等旧进程让出单实例互斥量后接手，用原来的设备令牌重新上线，再把 `.old` 和下载目录清掉。新版本启动不了 / 一启动就退出 / 30 秒没就绪：换回原来的文件接着跑，半小时后再试。
  - 不升的情况：只往高版本升（不降级、认不出的版本号不升）；正在被远程时不换，结束后再换（下好核对过的文件留着直接用）；清单或文件对不上就不动，绝不留下没核对过的文件；开发时直接运行的版本（不是发布的单文件程序）不升；环境变量 `PRIVATECHAT_AGENT_AUTOUPDATE=off` 关闭。程序所在的文件夹不可写时升不了，日志里会说。
  - 0.6.1 及更早的版本没有这个功能，要最后手动装一次 0.6.2 以后的版本。
  - `AgentUpdateManifestTests` 覆盖清单解析、版本比较、文件核对和重启参数。`web/e2e/agent-update.cjs` 用发布安装包验证缓存复用、清单校验失败、启动失败回滚，以及升级后使用原令牌重新上线。
- 连不上时说人话（`ConnectionDiagnosis`）：.NET 对握手失败只在最外层说一句"The SSL connection could not be established"，原因在异常链里层。Agent 把整条链认一遍，给出一句原因 + 该怎么办：系统不支持 TLS 1.3（强制用系统 TLS 时）、服务器不接受 TLS 1.3（用自带 TLS 时）、证书是别的网站的（要先登录的 Wi-Fi）、证书不受信任（HTTPS 扫描，带颁发者）、电脑时间不对、域名解析失败、系统代理没放行、服务令牌失效（403 / 回来的是登录页）等。添加到家庭时连不上会弹出说明窗口（可复制给管理员的详细信息：异常链、系统版本、是否走代理、证书），已添加的电脑只把原因写在托盘上；同一个原因在日志里只记一次全的，之后约 5 分钟一次。
- 自动化测试使用 `--headless --source pattern --dry-input FILE --consent accept`（测试画面、440 Hz 测试音、键鼠写日志，accept 需要 `PRIVATECHAT_AGENT_TEST=1`）。`web/e2e/remote.cjs` 检查浏览器解出的音频及开关效果。弱网测试 `web/e2e/remote-weak.cjs` 使用带采集时间码的画面，在 300 kbps、1 Mbps 及单程延迟 150 ms 的 8 Mbps 线路上统计实际帧率、端到端延迟和最长停顿。
- Agent 的 `--selftest` 编 60 帧并写出 Annex B 文件供 ffprobe 检查，另外打印编码器逐帧调整质量和本机播放设备环回采集的探测结果；`--capture dxgi|gdi|pattern`、`--encoder auto|hardware|software` 选截屏和编码器，打出选中的名字和每帧耗时。
- 按用户运行时到不了 UAC 提示、锁屏、Ctrl+Alt+Del，也点不了管理员权限的窗口；装成系统服务后能跟过去（见下面"远程协助：UAC、锁屏"）。Windows N 版需要安装媒体功能包。
- 以后可以再做零拷贝：桌面复制转好的 NV12 纹理直接交给同一张卡上的硬件编码器，不读回系统内存。
- **远程协助：UAC、锁屏（装成系统服务，进行中）**。普通用户进程到不了安全桌面（UAC 提示、Ctrl+Alt+Del、锁屏都在 winsta0\Winlogon 上），要以 SYSTEM 在控制台会话里跑才截得到、点得到。2026-11-23 定的做法（设计时三个方案两位评审都选了这一个，再从另外两个里取了几条）：
  - 进程分工（同一个 exe，`Service/`）：
    - **服务** `--service`（LocalSystem，会话 0，开机自动启动，崩了 5 秒 / 30 秒 / 2 分钟后重启）：就是原来的 `AgentService`（配置、设备码登记、连 hub、同意的决定、自动升级、遥测），经 `AgentHooks` 换掉几样。数据在固定的 `C:\ProgramData\PrivateChat\Agent` 中（只有 SYSTEM 和管理员能动，设备令牌用 SYSTEM 的 DPAPI）。
    - **工作进程** `--session-worker`（每次远程一个；复制服务的 SYSTEM 令牌、改成控制台会话号，在 winsta0\default 上起，`SessionLauncher.StartAsSystem`）：里面跑的就是原来的 `SessionRunner`；服务这边是个 `ISessionHost` 代理（`WorkerSessionHost`）。服务进程没了、管道断了，工作进程自己收掉退出（会话 0 的作业对象装不了别的会话的进程，只能这样）。
    - **界面进程** `--helper`（以控制台会话里登录的人的身份，`WTSQueryUserToken`）：原来的托盘界面（`TrayUi` 服务模式：没有"退出"和"开机自启"），服务通过管道叫它显示状态、设备码、同意窗口、红条、读写剪贴板，它报"断开"和显示器变化。服务那边是 `HelperBridgeUi`（状态类的记着最后一次，界面进程重连时补发；同意只等选中的控制台会话里的界面进程，重连了接着等，用剩下的时间）+ `HelperSupervisor`（掉了重起、切换用户时换会话）。
    - **硬件探测**也改由服务以 SYSTEM 在控制台会话里起（`TelemetryEnvironment`）：用完整令牌探测桌面复制和硬件编码；显示器指纹用界面进程报的（服务在会话 0 里看不到真显示器）。
    - **装 / 卸 / 重新设置 / 本机上限** `--install` / `--uninstall` / `--configure` / `--secure-desktop`（要管理员，电脑前的人点一次 UAC；`--recover-install` 是安装程序自己用的，把没做完的事务做完或退回）；**换版本** `--apply-update`。
    - 没装服务的电脑照旧是原来的按用户运行的方式（`--headless` 的 e2e 也照旧）；装了服务后，原来的托盘程序一启动就让位退出；交给服务时，等服务确认接手了才清掉自己的配对和开机自启（见下面"把按用户运行的设备交给系统服务"）。
  - 进程间的命名管道只建一个实例，拒绝网络登录，两端核对对方的进程号。每条消息是 4 字节长度和 UTF-8 JSON，最长 2 MB。安装交接时，配置和设备令牌先经过当前用户和管理员可连的一次性管道，再经过只准 SYSTEM 连接的一次性管道。只有 DPAPI 加密后的密钥和令牌写进配置文件。
  - 管理管道 `PrivateChat.Agent.Admin`：只有 SYSTEM 和提权后的管理员能连（连上后以对方身份再核对一次），客户端核对服务端是服务进程本身。服务器地址决定服务以 SYSTEM 装什么版本，所以只能从这里改（安装程序、`--configure`）；托盘的"重新设置"以管理员身份起 `--configure`。
  - **发布签名**（`ReleaseSignature`，用户 2026-11-23 选的"在笔记本上签"）：exe 末尾附一段签名，公钥编在程序里（0 号平时用，1 号离线备份），私钥只在开发者笔记本的用户目录里（`%USERPROFILE%\.privatechat\agent-release-*.pem`，`tools/sign-agent-release.mjs` 签），不进仓库、不上服务器。
    - 第 1 版（`PCSIGN01`，0.8.x）：ECDSA P-256，签"版本号 + 原 exe 的 SHA-256"。
    - 第 2 版（`PCSIGN02`，后量子第 2 期，2026-12）：同一段内容（"PrivateChat.Agent release v2" + 版本号 + 原 exe 的 SHA-512）签两次，ECDSA P-256 和 ML-DSA-87（FIPS 204，纯模式、上下文为空），两个都对才认——哪一种算法单独被攻破都伪造不了。末尾每段都带长度（版本号、两个签名的长度，两把钥匙各自的编号，魔数；最后 16 字节定长），格式写在 `ReleaseSignature.cs` 开头。ML-DSA 的钥匙也是两把（`agent-release-mldsa-primary.pem` / `-backup.pem`，`tools/new-agent-release-mldsa-key.mjs` 生成，只打印公钥）。Windows 10 的 CNG 没有 ML-DSA，程序里用 BouncyCastle 验；笔记本上用 Node 24（OpenSSL 3.5）签。`tools/sign-agent-release.mjs` 签之前核对两把钥匙的公钥确实编在程序里，`tools/build-agent-release.mjs` 签完让新 exe 用 `--verify-signature` 自己验一遍。
    - 先发一个"过渡版"（就是 0.8.19：带着第 2 版的验签和 2026-12-05 生成的 ML-DSA 公钥，自己用第 1 版签）：0.8.18 及以前装成服务的电脑只认第 1 版，第 2 版签的它们会拒装（"没有发布签名"）。所以第一个认得第 2 版的版本自己要用第 1 版签（`node tools/build-agent-release.mjs --format v1`），等装成服务的电脑都升上来（设备页看版本号）再发第 2 版签的；在那之前服务器上不要换成第 2 版签的安装包，不然没赶上的电脑只能手动重装。按用户运行的旧版本不验签，不受影响。
    - 过渡：程序现在两种都认（`ReleaseSignature.AcceptLegacyV1 = true`），因为装着的程序、安装记录里的备份可能还是第 1 版签的。等线上所有电脑都换上了第 2 版签的程序，再发一个改成 `false` 的版本：从那以后只有 ECDSA 的签名就装不进来了（防有人将来伪造 ECDSA 后拿第 1 版的格式降级）。改之前要想到：恢复安装、换回旧版本时也验签，第 1 版签的备份到时候就换不回去了。
    - 网页镜像（`deploy/Dockerfile.web`）认两种魔数，按各自的格式取出签名里的版本号和代码的版本核对。服务的自动升级只装签名有效、签名里的版本和清单一致而且更新的（服务器被人拿下也塞不进别的程序，也不能拿签过名的旧版本冒充新版本）；安装程序先拷进 Program Files 再核对那一份的签名（从"下载"运行时，点 UAC 的工夫里同一个用户的程序能换掉原件）。所以装成服务后的版本要在笔记本上构建、签名，再放到服务器上发布；0.8.12 起线上发布的安装包都是签过名的。
  - 服务的自动升级（`ServiceUpdate`）：服务下载、核对好新版本，起 `--apply-update`（会话 0、SYSTEM，用的是旧版本的 exe）后自己退出；它把 Program Files 里的 exe 换掉、启动服务、等新服务报"起来了"（全局事件）最多 60 秒，新服务没报就停了马上算没起来（日志里分开说"启动后几秒就停了""60 秒没报起来"），起不来就换回旧的、记下这个版本 6 小时内不再试。换版本的进程跑的就是被改名成 .old 的那个 exe：单文件程序之后第一次用到的程序集要按原路径去读，改名后就找不到（0.8.12.2 换回旧版时 `ServiceControl.Stop` 就因此出错、没换回去），所以 0.8.14 起改名之前先把直接引用的程序集都装进来。0.8.12.2、0.8.13 自己的换版本进程还是老样子。
  - 手动升级系统服务（0.8.20 起，2026-12-05 加）：服务的自动升级要一口气下完几十 MB 的安装包，弱网上下不完时以前没有别的办法——双击下载的新版本只说"已经装成系统服务了"就退出，装成服务后托盘里也没有「检查更新」。现在双击时先看装好的是哪一版（`InstalledService.Version`：Program Files 里那个 exe 末尾的发布签名，读不了再看「设置 → 应用」登记的版本），这个程序更新就问"要把系统服务升级到 X 吗"（`SwitchDecision.UpgradePrompt`；一样新、更旧、看不出版本的照旧说装成了系统服务）。点"是"以管理员身份起 `--install`，就是原来的安装窗口：不填配置串 = 只换程序、配对保留，这时按钮叫"升级"、写着从哪一版升到哪一版，焦点在"升级"上。之后走的是上面"覆盖安装"的同一套流程（签名核对、停服务、带入记录、失败还原）。开机自启、无界面、开发测试目录都不问。下载用浏览器（能续传），所以弱网上也能装上。这个入口在新版本里，所以已经装着旧版本的电脑也能用：下载新版双击就行。
  - 服务在打开 service.log 之前（要先处理安装记录、可能要恢复数据目录）写的日志先攒在内存里，打开时补写进去；这之前就退出（按安装记录不接着跑、出错）时，原因连同攒下的几行写进应用程序事件日志（来源还没登记时事件查看器说"找不到描述"，文字照样附在下面）。
  - 安装程序打开时就持有源文件。它核对手里的文件，新建 Program Files 里的副本并写入字节（不携带原文件的下载标记），核对副本的发布签名和版本，换名就位后再核对一次。覆盖安装时停止服务并等 SYSTEM 子进程退出（仅在遇到拒绝访问或读不到令牌时按需启用 `SeDebugPrivilege`），保留原启动类型。换文件失败时尽量还原旧程序；只有数据目录安全时才恢复运行。服务自动更新仍走原来的流程。
    - 安装锁在 Program Files，退出时由 Windows 释放。服务、工作进程、更新、探测和卸载都使用 0.8.13 的固定目录 `C:\ProgramData\PrivateChat\Agent`。更新或换回旧程序都读同一份配对。手动升级先停服务，从核对过身份的旧目录带入记录和已知日志，逐个刷新到随机命名的新树。先换上认得恢复记录的签名程序，从换名到提交收尾，服务单文件程序临时在 SYSTEM 配置文件夹解压；下一次正常启动用固定的 runtime 目录。挪开旧树后立即发布已写完的新树，再核对两个目录的身份。文件占用或读取出错时停止安装。已有服务正在运行时，先核对原目录和解压文件的权限、链接；无法安全重启原服务时，在停服前结束本次升级。
    - 以本机普通用户身份运行的程序可以反复占用目录名，使这次升级失败。它无法让安装程序采用或修改配置。发布失败时按身份把原目录移回，再恢复原服务，返回 9。若原目录仍放不回去，保留它和恢复记录，停用服务并返回 10。下次安装窗口会显示这件事，解除占用后继续恢复。
    - 只有 Windows 已登记本产品的 Program Files 服务命令、旧的两层目录也通过核对时，才从旧文件读取配置、原来的 Ctrl+Alt+Del 策略、更新失败记录和待上报的更新状态。逐个用同一句柄核对并读取：文件只有一个硬链接，所有者可信，SYSTEM 和管理员组以外的账户不能写文件、删除或改权限。安装程序只把认得的数据写进新文件，不能确认来源时按全新安装处理，提示重新添加电脑。沿用核对过的服务、工作进程和更新日志（含轮转副本）。运行库和硬件缓存重新生成。
    - 卸载时核对两层目录和安装记录后才还原策略（未设置或 0 到 3）。卸载程序逐个打开产品自己的目录项并删除，遇到链接、未知文件或无法核对的目录就把剩下的树移到旁边并告知位置。正常升级提交后，对本次核对通过的旁置树按同样规则清理，其余告知位置。
    - 服务把已配对设备的编号写入 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PrivateChatAgent\DeviceId`（REG_SZ，普通用户可读）。服务成功读取配置并发出更新就绪信号后才校正。配置被锁住就不报就绪；换回 0.8.13 后，它的「设置 → 应用」卸载也会删掉这个编号。移除设备或更换服务器后清除。令牌仍由 DPAPI 保护。旧托盘暂时占着 Ctrl+Alt+Shift+Q 时，服务托盘每 5 秒再注册一次，直到成功。
    - 普通账户运行带配置串的安装时，先建管道，再请求 UAC。提权程序另建一条短时管道，让调用方回连并发消息，由 Windows 核对发起账户的 SID；两条管道都核对进程号。窗口显示实际会连接的服务器（协议、主机、端口和非空路径）和 Windows 账户。已有配对时，重新交设置还会说明 Access 凭据可能更换。已经提权的命令行带入配置串也要看清地址并点击，手动粘贴时随输入预览地址。「取消」先取得焦点。点「安装」才开始恢复旧事务或改动机器。确认窗口两分钟内无人操作就取消。管理员考虑期间原设备保持在线，窗口显示电脑名称和设备编号。点安装后先在受保护的记录里预留事务号、发起账户、服务器、设备及安装进程身份，再取配置。许可五分钟到期，导入和提交都要检查。交来的内容必须与预览一致。回退完成就关闭窗口。
    - 已有相同设备编号时保留原服务器、密钥、令牌和归属。归属只认受保护的机器记录；同编号交接和原服务器的直接设置都保留原归属，包括没有归属。发起事务的人可以是另一个账户。服务保存后须用这份凭据连接到相同地址，服务器接受设备身份并答复上报后，SYSTEM 才给这笔事务记下联网确认。
    - **提交点。** 每次操作有新事务号。提权程序在私有记录中写入一次许可（事务、管道、安装进程号及创建时间、是否同意替换），再通过一次 SCM 启动传参。安装程序持有首次服务进程句柄，核对取配置的进程和 SYSTEM 身份。服务先核对并消耗许可，暂存并刷新加密配置，再替换文件、发布设备编号和所有者，最后刷新本次成功记录。此后才能建立网络连接、发成功回执。提交前失败就恢复旧设置；普通启动及故障重启不能使用尚未提交的交接配置。
    - **恢复记录。** 第一次停服或改文件前，安装程序在仅管理员和 SYSTEM 可访问的 `HKLM\SOFTWARE\PrivateChat\InstallRecovery` 中保存事务号、原服务状态 / 启动类型 / 命令 / 环境 / 故障恢复动作、原服务所有者及权限、程序备份位置、核对过的旧记录、SAS 和应用登记的原值和类型、设备编号及所有者。记录新旧数据树和程序的身份。如果必须挪开原来的程序目录，先让 SCM 指向 Program Files 中已核对签名的旧程序副本，期间数据仍在原位。原程序未被替换时核对签名并恢复运行；需要替换时核对备份，再一次改名就位。恢复配对和标记后先登记已恢复的数据目录身份，再处理程序和服务；重复恢复不会把旧配对写回已恢复的目录。放回不认识恢复记录的旧程序前先还原环境、故障动作和权限，关闭公开的 Pending。恢复启动类型和运行状态后另记本次回退完成，发送方等这份结果。未知内容留在旁边。
    - 每次安装、卸载先处理未完事务。已经提交就收尾，未提交就分别还原，确认 SCM 已删新服务后才移除其程序。卸载已进入删除阶段则继续收尾。找不到可信的原 SAS 值时保留现值并告知；可选更新记录损坏只丢该条。恢复不完整返回 10，留下记录供重试。
    - 核对机器记录的所有者及读写权限（`Service/ProductRegistry`，`HKLM\SOFTWARE\PrivateChat` 下的项都从这里建、从这里开，规则在 `RegistryKeyRules`）。只有 SYSTEM、管理员、TrustedInstaller 能改的项不算威胁：权限只是不是安装程序设的那一份（比如 `HKLM\SOFTWARE` 继承来的默认权限，里面有一条只对子项生效的 CREATOR OWNER 和 Users 只读），开它的 SYSTEM 或提权管理员当场改成本来的那一份（恢复记录那一项改成普通用户读不到，再往里写）；普通用户只读着用。所有者不对、或者别的账户有改动类的权限，才不能用：安装、卸载程序先把这样的项删掉重建（删不掉就告诉管理员用哪条命令删）；服务开机时在事件日志里说明、不用安装记录照常运行，归属按"不明"算（谁登录在电脑前都先问）。2026-11-27 虚拟机上的毛病：0.8.14 自动升级后第一次启动用默认权限建了这一项，自己的核对又不认它，之后每次启动都在打开日志之前退出、卸载也卸不掉。普通账户能读 HKLM 的 InstallState。Pending 在事务开始时发布，提交收尾或完整回退后移除。最近 64 笔结果按事务号保留，卸载完成清理产品登记。普通启动遇到恢复记录要核对正式目录身份。已提交就收尾；安装程序消失时，已有服务恢复可信配置、自定义故障动作及事务状态，清除 Pending 后才联网。开机时若运行的已经是核对过的新程序，保留这个版本处理旧配对。首次安装还没提交就撤销新服务；未重启时，首次设置的用户也能经管理员确认恢复并继续按用户设置。服务与安装程序观察外部进程只请求同步和有限查询权限。反向管道只给指定账户读写，发起 SID 仍由 Windows 从连接核对。
    - **把按用户运行的设备交给系统服务。** 先取得单实例。交配置前记下本次事务、提权进程身份和原设备编号，收起托盘和快捷键。正在更新就拒绝并恢复托盘；可以交接时阻止新更新和新会话，取消正在等的同意，结束已有远程，断开并释放原连接后才交出令牌。服务用原令牌连接同一行设备，保留 PIN 和名单。成功沿用后的首次硬件探测可提前，正在远程时仍然推迟。
    - 发起方先核对服务登记，再核对受保护的本次事务、发起账户、地址和设备编号。普通启动遇到已登记的服务就让位，服务停用时也一样。发送方交出配置后保留配对和自启，在后台等候，重新登录后继续等候。服务器确认后才清理并退出；本次凭据被拒、已回退或未确认的服务停止时，仍有原凭据的发送方恢复运行。被拒的服务保留原配对，等待本机重新设置。
    - 首次设置里的主按钮是「装成系统服务（推荐）」，普通账户也一样。只在本机控制台运行已签名的单文件版、程序在本机固定磁盘、没有服务和设备令牌时显示。远程桌面、网络盘、USB、SUBST 盘符和重新设置都不显示。0.8.14 起默认打开；测试时可用 `PRIVATECHAT_AGENT_TEST=1` 配合 `PRIVATECHAT_AGENT_SERVICE_SWITCH=0|1` 覆盖。
    - 首次设置会显示配置串里的服务器地址（包括端口和非根路径）。自动读取剪贴板和检查安装条件都有时间限制。点服务按钮会重新检查条件和整份配置，再收起置顶窗口。Windows 同意之后，在安装窗口核对服务器和发起账户，再点「安装」。
    - 程序用自己的发布签名，没有 Windows 信任的公开代码签名证书，所以管理员确认仍会显示「未知发布者」。已经用同一个账户运行的程序本来就能拿自己的文件弹出这种提示，首次设置不能让替换安装程序变得更容易。启动时以只读共享打开程序文件，用同一个句柄核对发布签名和磁盘。提权前重新打开路径比对卷序列号和文件编号，并在提权程序启动前一直留着原句柄。打不开或对不上就不给安装。
    - 等安装结果时进度窗口不能关闭。交设置时让出托盘和紧急断开键，没确认服务接手就恢复。只有确认没动系统或已经退回，才用原配置串继续按用户配对。安装失败的公开记录可能在恢复前就已写下，须结合安装程序的回执判断。结果不明时请家里管电脑的人处理，原进程退出。提交后由服务助手显示设备码，原进程退出。首次安装不修改发起账户的开机自启。
    - 已配对的按用户托盘在相同的发布开关、签名、本机磁盘和控制台条件下显示「装成系统服务…」，也只有这时才上报 serviceSwitch。服务助手没有这项菜单。点开先显示服务器、电脑上的其他账户；正在远程时点名提醒会断开。问话用自己的对话框，默认"否"，2 分钟没人点、这次远程结束或换了一次都按"否"；问话前先暂停远程键鼠并松开按键（计数的暂停，普通方式和服务模式的键鼠线程都看它），关掉就恢复，预览期间保持连接。按用户程序已用完整管理员权限运行时，正在远程就不提供安装入口。用户同意后仍需管理员确认，使用同一份配对。
    - 有归属账户的服务收到已经开始的 PIN 或免确认请求时，再看物理控制台是谁。另一个账户正在使用电脑时，等他在托盘同意，最多 30 秒。拒绝、无人回答或控制台切换时不开始工作进程，通知服务器结束。始终等所选会话的助手，用同一份剩余时间。无人登录时维持登录界面原规则；另一账户随后登录时先暂停，按会话、账户和登录时间核对同意后才开放桌面；问着的时候服务也一帧都不批、锁屏上不给操作、不按 Ctrl+Alt+Del（见下面"两条线合在一起以后"）。无归属的设备沿用原规则。已断开或拒绝的会话在本机记到服务器确认结束为止，重启收到补发也不能重开。
    - 管理管道重新设置只在配置、设备标记和归属登记核对后答复已保存。服务器地址用规范形式比较。重启时，服务对照磁盘配置收尾上次设置。更新等待事件在创建时只允许 SYSTEM 和管理员访问，已被占用先记下失败版本，再启动原服务，六小时内跳过这次更新。
    - 退出码：0 已保存或完成，1 操作失败，2 参数错误，3 签名不对，4 取消，5 交接失败，6 服务启动失败，7 需要提权，8 未同意替换配对，9 数据目录不安全或占用，10 恢复尚未完成，11 原配对无法使用。
    - **仍有的风险。** 断网、Access 凭据失效或服务令牌被撤销时，服务可能已经保存但无法确认联网，原账户继续保留凭据。普通账户能阻塞升级；受保护的恢复资料仍在，必要时须重新运行安装程序。 已经控制发起进程的程序能读取它持有的凭据，原始命令行及系统转储也可能留有凭据。0.8.13 最初若用过别人准备的目录，本次仍可能沿用那次安装的服务器。系统一直不释放文件或服务句柄时，可能要关闭占用程序或重启后再运行安装或卸载。
  - 开发 / 自动化测试：`--service-dev`（要 `PRIVATECHAT_AGENT_TEST=1`，参数和 `--headless` 一样）不经 SCM，同样的服务流程和子进程，只是都以当前用户普通地起、继承标准输出，界面进程用无界面的 HeadlessUi。`E2E_AGENT_MODE=service-dev node e2e/remote.cjs` 把整套远程用例跑在这个结构上。
  - 分步：① 先在一台真电脑上做个实验（仅 Debug 构建包含 `Diagnostics/SecureDesktopTest`，双击 `PrivateChatDesktopTest.exe` 运行：临时装个服务，以 SYSTEM 在 UAC、Ctrl+Alt+Del、锁屏上截图、注入键鼠、试三种 SendSAS 和去掉特权的令牌、看拿着编码器 / 桌面复制的线程能不能切桌面，做完还原、删掉自己）；② 改成服务，功能和现在一样（上面这些）；③ 已登录时的 UAC、锁屏、Ctrl+Alt+Del（截屏和注入线程跟着输入桌面走、只切到规则允许的桌面；同意窗口多一个"也允许处理管理员确认（UAC）"；装成服务后本机默认允许 UAC 和锁屏，锁屏只给 PIN 和免同意名单，服务器默认跟那台电脑的设置；替人解锁后，解锁前 10 秒内在锁屏上操作过、之后电脑前没人用，结束时才重新锁屏；写 Windows 事件日志、回到桌面提示刚才被谁远程了）；④ 重启后没人登录的登录界面（用户 2026-11-23 定的放第二期）。测试在家里空闲的电脑上做。
  - 2026-11-23 验收记录：普通托盘、普通用户权限下的服务开发模式最终分别通过 80/80 项远程回归，旧版自动升级通过 12/12。真正 Windows 服务的安装、升级、卸载和受保护桌面操作仍待验收。
  - 实验包 2026-11-23 的复查意见已改（2026-11-25）：截到平常桌面一律只存 400×250 缩略图；UAC 只在任务栏上闪时按"没弹出来"处理并提示点一下；每按一次 Esc 等生效再判断；锁屏删字不受超时、停止影响；不再以 SYSTEM 往用户桌面写文件；中途关机后服务只删程序、留下结果，下次运行实验程序时先打包到桌面再清理；打包前检查桌面路径上没有目录联接 / 符号链接。报告里仍有计算机名、打码后的用户名、锁屏截图里的头像和名字，zip 不加密（说明.txt 里写明了）。
  - **实验结果（2026-11-26，虚拟机）**：家里暂时没有空闲电脑，先在小主机上的 Windows 11 专业版 25H2（26200，QEMU，Microsoft Basic Render Driver）虚拟机里跑了三次（结果在 `artifacts/secure-desktop-vm-results/`，不进仓库）。注意装虚拟机的脚本（dockur/windows）默认把 UAC 整个关了（EnableLUA=0），要先改回默认再重启，不然 UAC 那一步没意义。
    - UAC：提示在 Winlogon 桌面上；控制台会话里的 SYSTEM 进程（连同只剩 SeChangeNotifyPrivilege 的去特权令牌）切得过去、GDI 截得到、鼠标移得到位，去特权进程按 Esc 32–80 ms 就把提示关了（提权请求得到 ERROR_CANCELLED）。
    - Ctrl+Alt+Del：只有会话 0 里的服务调 SendSAS 管用（SoftwareSASGeneration 临时设 3，约 185 ms 切到 Winlogon）；工作进程里的三种调法都不行。所以第三步的 Ctrl+Alt+Del 要由服务发。界面 GDI 截得到，Esc 能返回。
    - 锁屏：Windows 11 锁上后先是一层"幕布"——LockApp 在**平常桌面**上、是前台，会话状态是"锁着"（输入桌面只在锁的那一下是 Winlogon，0.7 秒后回到 Default）。按个键（去特权进程也行）110 ms 换到 Winlogon 上的 LogonUI 密码框；Unicode 文字、扫描码、去特权进程打的字都进得去，退格删得掉；闲着三十来秒又退回幕布。所以"锁没锁"要看会话的锁屏状态，不能看输入桌面叫不叫 Default（0.8.12 普通会话的暂停用的是 `HardwareInfo.ScreenLocked`，两样都看，幕布期间也会暂停）；第三步的放行规则要把"锁着 + Default + 前台是 LockApp"也当成锁屏。实验程序第一版就是按"输入桌面不是 Default"判断的，结果幕布上一个字都没打、还误报"已解锁"，已改（`OnCurtain`、解锁只认锁屏状态）。
    - 虚拟机里桌面复制起不来（Basic Render Driver：DXGI_ERROR_UNSUPPORTED），只验证了 GDI；拿着编码器 / 截屏的线程切桌面没问题。桌面复制在安全桌面上的表现、真显卡上的硬件编码，还得在家里的真电脑上补一次。
  - **真装成服务的测试（2026-11-26，同一台虚拟机；修好的问题在被控端 0.8.13 里）**：虚拟机经 docker 网桥上的转发连测试栈；更新用笔记本签名的测试版本号（0.8.12.1–0.8.12.4，只放在测试栈上，比以后真的 0.8.13 小）。
    - 走通了：按家里人的做法下载 → `--install 配置串`（提权一次）→ 拷进 Program Files、核对签名、开 SAS 策略（原来没设 → 3）、装服务（开机自启，崩了 5 秒 / 30 秒 / 2 分钟重启）→ 托盘弹设备码 → 网页输入后上线；远程控制（SYSTEM 工作进程截屏、键鼠、红条、同意窗口都正常）；自动升级（下载、核对签名、`--apply-update` 换文件、新服务报就绪，十秒左右）；没签名的新版本下载后拒装、照常在线（管理员诊断里是"安装阶段失败"）；普通用户从「设置 → 应用」的卸载命令（自己提权）卸载：服务、策略（还原成没设）、登记、数据目录当场删掉，程序文件和目录重启后删掉。
    - 真装才暴露、已改的四个问题（开发模式 `--service-dev` 的 e2e 测不到）：① 安装程序交配置串时服务正在等配置串，`AdminSetup` 又叫了"重新设置"，刚开始登记就被打断、回去干等，一直"正在启动"，要重启电脑才好（改成先叫"重新设置"再交配置串，`AgentService` 在等配置串时"重新设置"什么都不做）；② 界面进程在已经建好托盘（WinForms 同步上下文）的线程上同步等 `PipeChannel.ConnectAsync`，互相等死：托盘一直"正在启动"、不弹设备码、不弹同意窗口（改成放到线程池上连）；③ 升级时用 `File.Move` 把 update 目录里的新 exe 挪进 Program Files，文件带着只有 SYSTEM / 管理员能读的权限，登录用户的界面进程读不了自己的 exe、以 0x800080A0（单文件解包 IO 错误）退出，托盘没了，「设置 → 应用」的卸载也起不来（改成 `File.Copy`，权限跟 Program Files 走）；④ 卸载后留下空的 `Program Files\PrivateChat`（顺手删掉）。另外「设置 → 应用」里的版本号升级后不变，改成服务每次启动时对一下（放在换版本的进程里试过没改成，原因没查清）。
    - 拒装没签名 / 签名不对 / 签名里版本对不上的新版本，管理员诊断里原来是"原因未知"，现在单独一类"发布签名不对，没有安装"（`ReleaseSignatureException` → 错误类别 `signature`）。
    - 还没测：升级后新版本起不来时的回滚（要一个签了名但起不来的版本）、锁屏 / 登录界面上的服务行为（第三步）。
  - **第三步分几小步做**（设计在 `artifacts/step3-design/follow.md`，不进仓库）。**第 1 小步：先堵上 0.8.13 服务模式里的两个口子，不加新功能**（2026-11-26，代码写好了，还没发版）：
    - 管理员权限的窗口：普通模式以登录用户的身份注入，Windows（UIPI）自己就不让它点管理员权限的窗口；服务模式注入的是 SYSTEM 的工作进程，Windows 不再挡——远程能点任务管理器（"特殊键 → 任务管理器"对管理员会自动提权，里面还能"以管理员身份运行新任务"）、提权的命令行，PromptOnSecureDesktop=0 时还能点平常桌面上的 UAC 提示（consent.exe）。现在工作进程自己按普通模式的规矩挡（`Input/InputTargetFilter`）：按下、滚轮、按键、文字、特殊键之前看落在哪个窗口上（`WindowsTargetProbe`：鼠标看光标和最后一次注入的位置，两处都要过；键盘看前台窗口；进程的完整性级别按进程号 + 启动时间记 2 秒），High / System、consent.exe、认不出来的（打不开的进程）一律不给；移动、松开、全部松开照样发，不会有键卡住。挡掉时控制端看到"这是管理员权限的窗口，这次远程不能操作它，请对方在电脑上点"（同一个窗口只说一次，最多 10 秒一次；新旧网页都显示）。普通模式不变。等以后允许处理 UAC 的远程才不挡（现在没有）。
      - 先看窗口、再 SendInput，中间有空子（普通模式没有：UIPI 是 Windows 投递时才查的）。控制端能自己让管理员窗口弹到前台（开一个提权的命令行、点任务栏上闪着的任务管理器），同时连着发按键，弹到前台那一刻正在路上的按键会落到它上面。UAC 提示不靠看窗口：工作进程所在的会话里有 consent.exe 在跑，按下、滚轮、按键、文字、特殊键不管落在哪个窗口上都不给（列进程要几毫秒，记 50 ms；consent.exe 从起来到窗口弹到前台远不止 50 ms），控制端看到"电脑上弹出了管理员确认，处理完之前这次远程不能操作，请对方在电脑上点"。任务管理器、提权的命令行还留着这个空子：每弹到前台一次最多漏过去一两下（文字是一段：最多 32 个字、不带回车和 Tab，或者单独一个回车 / Tab，见第 2 小步），要接着操作得再让它离开前台、再弹一次。
    - 换了用户、被远程桌面接管：工作进程还留在原来的会话里，剪贴板却转给了现在控制台上的人。现在工作进程每秒看一次：控制台不在自己的会话、或者自己的会话断开了（不是 Active 也不是 Connected，问不到也算），连着两次（0xFFFFFFFF 那次不算）就结束远程，控制端先看到"这台电脑换了用户或被远程桌面接管，远程结束了"（新旧网页都显示，管理员诊断里也记一笔；服务器那边只记"被控端结束"，网页显示"对方断开了"）；服务转剪贴板之前也对一下，界面进程、工作进程、现在的控制台三个会话号一样才读写（`Session/ConsoleOwnership`）。
      - 控制台上没人登录（登录界面，自己的会话是 Connected）时不结束，和 0.8.13 一样：PIN、免同意的远程停在"安全桌面"的遮罩上，有人在这个会话里登录后接着远程（登录界面放第二期）。已知：这样接着远程的是后来登录的那个账户，第二期再定。
    - 工作进程的测试钩子（测试画面、键鼠写日志、新加的 `--service-dev --test-elevated right`）只在 `PRIVATECHAT_AGENT_TEST=1`、而且工作进程不是 SYSTEM 时认：机器级的环境变量漏进 SYSTEM 的环境里，真服务也打不开它们。
    - 还没用上的 `DesktopPolicy.Classify` 改成问不到锁屏标志时 Winlogon、Screen-saver 也算认不出来（后面几步从"拿不准就不跟"开始）。
    - 测试：`InputTargetFilterTests`（含 InputController 带着 filter 时的记账）、`ConsoleOwnershipTests`、`DesktopPolicyTests`；`E2E_AGENT_MODE=service-dev node e2e/remote.cjs` 多一段：主显示器右半边是假的管理员窗口，那里的点击、按键、文字、特殊键到不了，移动和松开照样到，提醒只有一次。真机上要看的都在下面的验收清单里。
  - **第 2 小步：服务模式的键鼠换到单独的线程上注入**（2026-11-26，代码写好了，还没发版；功能不变，还是只在平常的桌面上能操作）。以前键鼠在收数据的线程池线程上注入，以后要跟着输入桌面切（`SetThreadDesktop` 只管调用它的那个线程，线程池的线程不能切），所以先挪到一个专门的线程 `remote-input` 上（`Input/InputPump`）。普通模式不变，还在收数据的线程上注入。
    - 收数据的线程只管把键鼠排进队列（带着收到时的代数），从不等；键鼠线程拿着桌面状态那把锁再看一次还能不能发、发出去（只是 SendInput）。换了控制端、进了锁屏、会话收尾时的"全部松开"只设个标志，在锁外说，不等键鼠线程——它注入时也要拿那把锁，拿着锁等它会互相等死。剪贴板还在收数据的线程上写，之后的键鼠等它写完才排进去（Ctrl+V 粘出来的是新内容）。
    - 队列最多 4096 个。满了：移动换掉队尾那个移动；松开变成"排着的处理完以后全部松开"（先松的话，排在前面的按下会在松开之后才按下去，卡住）；按下、滚轮、特殊键丢掉；文字丢掉，控制端看到"对方电脑忙，刚才的字没打完，请再发一次"；一直满着 2 秒（键鼠线程卡住了）就结束远程，控制端看到"对方电脑上的键鼠处理卡住了"。排得深过 32 个时，连着的移动只留最后一个，别的顺序不变。
    - 排着的文字另外最多 100 万个 UTF-16 码元（一段文字最长 1 MB；正在打的那段不算）：控制端发得比这边打得快时，后来的文字也这样丢掉、控制端看到同一句话，不会越排越多把内存占满（以前在收数据的线程上打字，TCP 自己会让对方慢下来）。
    - 文字按最多 32 个字一段发（一对代理项不拆开，回车、Tab 单独一段），段与段之间放开锁、再看一次能不能发；中途不让发了、被挡掉了（管理员权限的窗口到了前台）或者没送进去，剩下的就不发（不留中间缺一截的字）。长文字到对方电脑上时间上会分成几段，顺序不变。
      - 回车、Tab 单独一段是因为第 1 小步说的空子：管理员权限的窗口正好在看完窗口、还没发出去时弹到前台，漏过去的是正在路上的那一段——最多 32 个字、不带回车和 Tab，或者单独一个回车 / Tab。打进去的一行命令自己不会被提交：下一段（回车）发之前看到的是新的前台窗口，挡掉，这段文字剩下的也不发了。要提交得让它再离开前台、再弹一次。
    - 以前不看 SendInput 的返回值，现在看：没全收下（多半是输入桌面刚换了）时记日志（10 秒一条），请 desktop-watch 线程（第 3 小步）马上再看一次是不是进了锁屏 / 安全桌面，不等下一个 50 ms；没锁屏、平常的桌面上也送不进去时遥测里记一笔（Windows 11 锁屏的幕布在平常的桌面上，输入桌面还叫 Default，所以还要看会话是不是锁着；锁着时日志里写"锁着屏"）。没送进去的松开（键、鼠标键、特殊键的组合）还记着，键鼠线程挂在允许的桌面（这一步只有 Default）上时再"全部松开"一次，不留卡住的键；全部松开也只在允许的桌面上发。键鼠线程现在不切桌面（`DesktopFollower` 只用来看输入桌面是不是 Default；键鼠只写日志、测试画面时用不碰 `SetThreadDesktop` 的假的）。
    - 会话收尾：先请键鼠线程全部松开，最多等它 1 秒退出（SendInput 卡住了就不等了）。
    - 测试：`InputPumpTests`（一万个混着的输入顺序不乱、代数对不上的丢掉、拿着锁塞满队列也不卡、满了怎么办、全部松开在下一个输入之前、2 KB 的文字中途不让发就停、挡掉了就停、回车和 Tab 单独一段、排着的文字超过上限就丢掉（正在打的不算）、表情符号不拆开、没送进去的松开回到 Default 后补发、Complete 之后不收）；`E2E_AGENT_MODE=service-dev node e2e/remote.cjs` 多一段 20 KB 的长文字完整、按顺序到（文字的断言改成把连着的几行接起来比）。真机上要看的都在下面的验收清单里。
  - **第 3 小步：服务模式里换了界面马上暂停、说清楚为什么**（2026-11-26，代码写好了，还没发版；还是不跟过去，平常桌面以外一律暂停，和 0.8.13 一样，只是更快、有原因）。普通模式不变（还是采集线程每秒看一次）。
    - 单独一个线程 `desktop-watch`（`Session/DesktopWatch`，没有窗口、不切桌面）每 50 ms 看一次：输入桌面的名字、自己会话的锁屏标志和连接状态（一次 WTS 查询，`ConsoleSession.Info`）、控制台是不是自己的会话、有没有人登录、平常桌面上前台是不是 consent.exe（`Platform/SystemDesktopProbe`）。键鼠没送进系统、桌面复制说被拒时它马上再看一次。"控制台换了会话"那条规则也挪到这里（还是每秒一次、连着两次）。
    - 认界面拿不准就算认不出来（`DesktopPolicy.Classify`）：没人登录是登录界面；控制台不是自己的会话、会话不是 Active 都算认不出来；锁屏标志说锁着是锁屏；Default 上问不到锁屏标志算认不出来，前台是 consent.exe 算 UAC（PromptOnSecureDesktop=0 的时候）；Winlogon、Screen-saver 只在确定没锁时才认。桌面复制说被拒、系统却说是平常的桌面，也先算认不出来（和 0.8.13 一样暂停），采集线程每秒再试一次，采成功了就恢复。
    - 只有一份状态（`Session/DesktopGate`，在桌面状态那把锁里改）：变紧（看不了、操作不了）马上生效；变松要连着两次、隔至少 100 ms 看到同样的（锁屏的那一下输入桌面先换、锁屏标志后到，中间那一刻会被认成 UAC）；两次之间隔了 1 秒以上（睡眠、线程卡住）：等着变松的从头看，安全界面上、有围栏时也算新的一段（平常桌面上不算，见下面的收尾）。从一个能看的界面换到另一个（种类或桌面名变了）：原来那里能看、能操作的马上停，新界面上的也要这样看准了才给；控制端的 ViewerHello 让能给的变多时，也要现在这个界面已经看准了，只看了一次的等下一次。每次生效是新的一段（段号 u16）：之前收到、还排着的键鼠都作废，按着的键请键鼠线程松开（只在平常的桌面上发，不在就等回来）。采集线程只读它：采之前记下段号，采完段号变了、看不了了，这一帧不编不发。剪贴板只在平常的桌面上读写。
    - 能不能看、能不能操作的规矩放在 `Contracts/SecureDesktopRules`（以后服务器也用）：四级 None / UacWhenAsked / UacAlways / LockScreen，取服务器、本机上限、这个版本三样里最低的。这一步工作进程拿到的一律是"什么都不给"（`SecureDesktopGrant.None`），所以平常桌面以外的原因都是"还不支持"。
    - 和网页对上（新帧，老的一方都直接忽略，见附录 C）：新网页每次对端连上都发 `ViewerHello`（0x21，只带"认得 Desktop 帧"那一位）；说过的才收到 `Desktop`（0x0B：在哪种界面上、能不能看 / 操作、停了的原因），暂停的遮罩按原因换提示（这一步只会出现"还不支持""认不出来""没人登录"，都用原来那句）。没说过的老网页在平常桌面以外一律看不了，收到的和 0.8.12 一样只有 Status(SecureDesktop) / Status(Ok)（看不了只说一次）。`DesktopSeen`（0x22）和"围栏"（能看的安全界面上、回到平常桌面的第一段，网页说画出新画面之前点的都不算；输入带着收到时围栏开没开，之后来的 DesktopSeen 放不过之前的点击）已经写好，等以后真能看安全界面时才用得上。只有在 ViewerHello 里还说了"会回 DesktopSeen"（位 1）的控制端才能看、操作安全界面，围栏也只给它开；只说了位 0 的在平常桌面以外一律看不了，只是知道原因。这一版网页还不发 DesktopSeen，也不说位 1：不然以后被控端放开 UAC 时，留在缓存里的这一版页面看过一次 UAC，回到平常桌面后点击会一直被围栏挡着。
    - 测试钩子 `--service-dev --test-desktop 文件`：工作进程每次都读这个 JSON 当作输入桌面（`Platform/DesktopProbe` 里的 `FileDesktopProbe`；和别的钩子一样只在 `PRIVATECHAT_AGENT_TEST=1`、不是 SYSTEM 时认）。
    - 测试：`DesktopPolicyTests`（认界面、这个版本的限制、钩子文件）、`SecureDesktopRulesTests`（看 / 操作、原因、能到哪些界面、改低了要不要结束）、`DesktopGateTests`（变紧马上、变松两次、换到另一个能看的界面先停再等两次、ViewerHello 只在看准了的界面上马上多给、隔 1 秒算新的一段、换控制端、报没发出去下次再发、剪贴板、老网页和不回 DesktopSeen 的网页、围栏只认 DesktopSeen、收到时围栏关着的输入之后也不发）、`RemoteFramesTests`；网页 `protocol.spec`、`RemoteView.spec`、`RemoteClient.spec`。`E2E_AGENT_MODE=service-dev node e2e/remote.cjs` 多一段：装成 UAC 时 0.3 秒内暂停、原因 NotYet，暂停时绕过页面发的键鼠都到不了、按着的 Shift 回来才松开；锁屏（Default + 锁着）、问不到锁屏标志（Unknown）也暂停；回到桌面接着用；装成老网页（不发 0x21）时遮罩没有原因、收不到 0x0B；装成换了用户时远程结束、控制端看到原因。真机上要看的都在下面的验收清单里。
  - **第 3 小步的收尾**（2026-11-26、27，几次复查留下的几条；没有新功能，还没发版）：
    - `ConsoleSession.Info`（WTSSessionInfoEx）问不到时：认界面还是认不出来（先暂停，原因 Unknown），"控制台换了会话"那条规则（第 1 小步加的，0.8.13 没有这条规则）改用单独问的连接状态（`ConsoleSession.ConnectState`，WTSConnectState；`Platform/DesktopProbe` 里的 `SystemSnapshot`）。以前这一种查询出错会被当成"换了用户"结束远程。两样都问不到时（两个都是 WTSQuerySessionInformation，WTS 整个出毛病会一起问不到）还是按第 1 小步定的算断开了：连着两次照样结束远程，控制端看到的原因还是"这台电脑换了用户或被远程桌面接管"。
    - 平常的桌面上、没有围栏时，两次看之间隔了 1 秒以上不再算新的一段：排着的键鼠不丢，也不全部松开（和 0.8.13 一样）。安全界面上（暂停着的也算）、有围栏时照旧换段。
    - gate 记着最近一次看是什么时候：超过 500 ms 没看（desktop-watch 卡住、电脑刚睡醒），采集、键鼠、剪贴板问它时都按认不出来算（这一帧不编不发、键鼠不发、剪贴板不读写），不换段、不报给控制端（控制端那边画面停在上一帧，没有"已暂停"）；desktop-watch 再看一次就恢复。这是保险，平常不该碰到；碰到了要看得见、少丢东西：
      - 日志里记一条（最多 10 秒一条），遥测里每次远程记一笔（哪台电脑上会碰到，服务器上看得到）。
      - 只因为这个没发出去的键鼠当时就处理（`DesktopGate.StaleDropped`）：松开（键、鼠标键）没送到，那个键在对方电脑上还按着，马上全部松开一次，不等 desktop-watch 再看（它要是一直卡着，就一直按着了）；按下、滚轮、文字、特殊键没送到，对方电脑上没留下什么，不松开（拖着的鼠标键、按着的 Shift 不会因为一个移动没发出去就被松开）；移动不管。除了移动都告诉控制端一声"对方电脑忙，刚才的操作没送到，请再试一次"（最多 10 秒一次）。没发出去的不补发：电脑刚睡醒、真换了界面时本来就不该发。
      - 采集线程这时不采不发，也不当成暂停：快速线路保活的那一帧不发（控制端没盖上"已暂停"，那一帧可能是黑的，发了它会看到）；恢复后接着发，不用从关键帧重来。
      - 一直这样 5 秒（采集线程连着 5 秒问到的都是太久没看：desktop-watch 卡死了，或者每次看都慢过 500 ms）：不会自己好。告诉控制端"对方电脑卡住了，这次远程结束了，请重新连接"，遥测记一笔，结束远程（和键鼠线程卡住一样；`DesktopGate.WatchStuck`）。没有做成盖上"已暂停"：那句提示是请对方解锁，这时候不对。电脑睡了一觉刚醒不算（从第一次问到太久没看起算）。
      - 剪贴板正好在这一下同步的那一次会丢：这台电脑上复制的，读回来时正好太久没看，这一次不发（再复制一次才发）；控制端发来的，到的时候正好太久没看，不写。窗口很小、不会多给，先不管。
      - 为了少碰到：desktop-watch 的优先级调高了一档（每次只忙几毫秒）；键鼠线程连着发了 25 ms（长文字一段接一段）就在锁外停 1 ms（`InputPump.GiveWayAfterMs`）——.NET 的锁不排队，刚放开的线程马上又能拿到，等着的 desktop-watch 一次要等一百毫秒上下。模拟里（只留 2 个核，另外 4 个线程占满 CPU）键鼠线程看到的"多久没看"：不停的话最大 340 ms 上下（另一次量到过 460 ms），停了以后 150 ms 上下。模拟里没有真的 SendInput（别的程序装了键盘钩子时会慢）、真的 WTS 查询，真电脑上够不够还要看。
    - 测试：`DesktopWatchTests`（把 `DesktopWatch.cs` 编进测试项目，假的探测、假的钟：截屏被拒马上暂停、不被拒了两次后恢复；每种认不出来的原因只记一次；控制台换了要两次每秒的检查；看的时候出错只暂停、不算一次；WTSSessionInfoEx 问不到只暂停；平常桌面上停顿不换段，这中间有键鼠没发出去也不全部松开；卡住时没发出去的松开当时就说，再看到时照常接着用）、`DesktopGateTests` 多了停顿、新鲜度、只有松开没送到才要全部松开、连着 5 秒太久没看算卡死的用例，`InputPumpTests` 多了连着发一阵就在锁外停一下；`E2E_AGENT_MODE=service-dev node e2e/remote.cjs` 多一段：钩子文件写 `info:false` 时暂停（原因 Unknown），3 秒里不结束，改回来接着用；发 20 KB 长文字的那一段多看一眼被控端日志里没有"太久没看输入桌面"。真机上要看的都在下面的验收清单里。
  - **第 4 小步和安装的第 1 小步**：被控端上报按用户运行还是系统服务。网页设备卡片标出系统服务，电脑设置显示运行方式，按用户运行的电脑暂停时也会说明原因。装成系统服务的托盘提示要等被控端报了 `serviceSwitch` 才显示。这一小步上报的功能列表还是空的；现在按用户运行的报 `serviceSwitch`（入口开放时），系统服务报 `sas`。
    - 只有主人和管理员能查看设备档位和电脑上报的本机上限。设备默认跟那台电脑的设置，新远程的服务器上限是 3。设备档位收紧时，等同意和已开始的远程都取会话原上限和新档位中较低的一档。以后调高设备档位或本机上限，都不能调高这次远程的服务器上限。设置页等电脑报了本机上限才显示档位（第 6 小步起系统服务会报）。
    - 服务器在同一事务里保存设备设置和会话上限，提交后把收紧的上限送给被控端。被控端按本机上限、版本和这次远程的实际授权比较，少了一个原先能到的界面才结束；从未上报安全界面能力的旧版照常继续。等同意的请求保留；点同意时只有控制模式、勾选允许处理 UAC、会话上限至少为 1 三项都满足才记为允许。降到 0 也能同意连接平常的桌面。同意窗口里的这个选项是第 6 小步加的。
    - 首次请求、同意回复和重连时补发的请求（等同意或已开始）都带会话当前上限（整数）和勾选结果。已开始的远程收紧后仍可继续时，通过原有的 `SessionRequested` 通知更新被控端保存的会话，不重新连接。老服务器缺省按 0 和未勾选处理。这版只保存这两个值；第 6 小步启用跟随前，还要把运行中收紧的值交给服务的工作进程。
    - 会话参与者、主人和管理员能看到会话档位、勾选结果和安全桌面汇总。其他有权发起远程的家人能看到谁在用。汇总由被控端在结束时上报（第 6 小步起服务模式会生成）。
    - 两种运行方式用网页端到端测试检查。本小步没有新增真机验证项。
  - **第 5 小步**：每次远程的工作进程用去特权的 SYSTEM 令牌（`DISABLE_MAX_PRIVILEGE`，只留 `SeChangeNotifyPrivilege`），启动时记一次特权数。完整性还是 System，管理员窗口仍由键鼠过滤挡住。工作进程用 Identification 连管道，服务只查它的身份；SendSAS 由会话 0 的服务用自己的身份调用。
    - 完整令牌探测通过的显示器或硬件编码器在工作进程里用不了时，管理员的会话诊断里会记一笔。截屏和编码按原有规则退回 GDI 或软件编码，工作进程始终用去特权令牌。
  - **第 6 小步**。服务模式可以跟随未锁屏会话里的 UAC 和本机按出的 Ctrl+Alt+Del。两种界面都只能看，键鼠和剪贴板暂停。键鼠线程一直留在平常桌面。工作进程仍是 SYSTEM。锁屏、登录界面、认不出来的界面都暂停。
    - 旧服务器没有发档位时，这次远程只能用平常桌面。重连和同意应答保留缺失的档位，网页提示“这个版本还不支持”。服务器明确发了 0 才按主人关闭处理。
    - 网页在安全界面上不发送粘贴，只在对方允许操作且已经发出本段画面的回执后接受其他输入。被控端按收到的整段文字检查长度，平常桌面以外超过 256 个 UTF-16 码元就整段拒绝。真机上要看的都在下面的验收清单里。
    - 新装服务和旧服务第一次升级后服务第一次启动时，如果本机没有设置，写入最高档（管理员确认和锁屏），在 install.json 记一次，并登记应用程序事件源 PrivateChatAgent（安装程序不写，退回、卸载怎么处理见下面"两条线合在一起以后"）。以后缺失或无效的值按关闭处理。托盘设置需要管理员同意，显示已保存的最高档，关闭窗口保留原值。
    - 服务器、本机和版本的上限取最低，本版本最多允许查看 UAC。点同意的控制会话还要勾选；服务记录会话号、模式、写入时间和开机时间，仅在本机同意窗口内、应答成功时使用一次。失败、超时及服务启动时清除，连续运行的会话按内存中的授权收紧。PIN 和免同意会话要本机和服务器都允许免询问。运行中的上限只能降，失去原有权限就结束。当前版本即使服务器被攻破也不能操作安全界面。以后开放操作后，「同意并勾选」档依赖本机的同意。勾选框的保护只和登录用户自己的会话一样强：以该用户身份运行的软件能操纵同意窗口；如果开放操作，这类软件与恶意服务器或控制端配合，在管理员批准模式下可以通过 UAC。「不用问」档信任服务器对 PIN 和名单的判断，被攻破的服务器可以冒充这类连接，在已登录管理员的电脑上取得管理员权限并进一步取得 SYSTEM。最高档在后续版本还会开放锁屏。
    - 采集线程跟随已确认的桌面，清除上一段图像。桌面复制暂时不可用时改用 GDI。应用程序事件日志记录会话、查看 Windows 安全界面的起止和上限变更。遥测汇总只计可看的秒数。
    - 服务把系统策略是否允许 Ctrl+Alt+Del 报成功能名 `sas`。网页上的按钮另外看这次远程 VideoConfig 的功能位；工作进程和服务各自检查当前操作授权和两秒间隔，服务还核对控制台、锁定状态和当前策略。工作进程的管道只准识别身份。这个版本没有授予安全界面操作权，因此实际会话不显示按钮。安全界面可操作的时间从画面回执后起算，服务记录时段，被控端上报 `uacOperateSeconds`。
    - Winlogon 上确认本会话有系统的 consent.exe 才用短等待，否则暂等 2 秒。前台窗口变化后立即暂停并重新确认。服务收到会话锁定通知时同步收紧发帧许可，并通知工作进程至少暂停 3.5 秒。声音按画面权限暂停，切换时丢弃采集缓冲。剪贴板等新桌面的画面回执后才恢复。
  - **第 7–9 小步**（2026-11-27，代码写好了，还没发版；上面第 6 小步里"只能看""锁屏暂停""没有会话用得到 Ctrl+Alt+Del"从这一步起不再成立。工作进程已经去特权，见第 5 小步）。
    - **在 UAC、Ctrl+Alt+Del 界面上操作（第 7 小步）**。这个版本的上限放到"锁屏"那一档，安全界面上也能操作（`SecureDesktopGrant.VersionCap`、`CapOperate`）。谁能操作 UAC：电脑前的人点同意、控制模式、勾了"也允许处理管理员确认"、档位至少 1；PIN 和免同意名单的控制、档位至少 2。只看模式只能看。
      - Winlogon 上只有"最上面看得见的窗口是本会话里以 SYSTEM 跑的 System32\consent.exe 的"才算 UAC 提示（走 100 ms 的确认）。认不出来的 Winlogon（Ctrl+Alt+Del 界面，也可能是锁屏标志还没跟上的锁屏密码框）只给本来就能看锁屏的远程（PIN、免同意、档位 3，要连着看 2 秒），别的一律按认不出来盖住。锁屏标志说锁着、桌面名字却没见过的，也是认不出来。
      - 键鼠线程（`InputPump.Target`）每个输入之前先挂到 gate 现在允许操作的那个桌面上（Winlogon；PromptOnSecureDesktop=0 时就是 Default 上的 consent.exe），挂不上就丢掉；哪里都不让操作时回到原来的桌面。注入之前在锁里最后看一眼：现在的界面、锁屏标志、控制台、Winlogon 上最上面的窗口要和 gate 看准的一样（同一个桌面名字上换了界面也认得出来），不一样就丢掉、请 desktop-watch 马上再看。全部松开挂上桌面以后在锁里再对一次：只在允许操作的那个桌面上、或者 gate 现在确实看到的平常桌面上发，不行就欠着。原来的几道闸照旧：收到时的代数、段号、围栏，安全界面上一次最多 256 个字，调低上限时排着的输入作废。
      - 能在 UAC 上操作的远程，第 1 小步的管理员权限窗口过滤关掉（它本来就能替人点"是"）；每一下注入之前按现在的权限（含下面的租约）重新定。同意窗口的灰字是"勾上后，对方能替你在「你要允许此应用对你的设备进行更改吗？」上点「是」。"；托盘里的本机设置是"可以处理管理员确认"，多一项锁屏。
    - **Ctrl+Alt+Del 按钮（第 8 小步）**：只给控制模式、能在 UAC 和锁屏上都操作的远程（它出来的是 LogonUI，认不出是不是 UAC，所以要档位 3、PIN 或免同意；点同意的勾了也没有）。每次请求带自己的编号（和管道的请求编号分开）、2 秒后过期、按的时候是第几次桌面状态、锁屏第几代。服务按自己的上限再核一遍：过期的（服务也给过期时间封了顶，发之前最后再看一次）、比上次旧的、桌面状态不是最后报的那次或那次不能操作的、锁屏代数不对的都不按；会话锁屏标志问不到的不按，锁着时要这次远程能操作锁屏。等不到回音时网页说"不知道按下去没有"。网页要这一段（包括回到平常桌面那一段）的新画面回过执才显示按钮。
    - **锁屏（第 9 小步）**：只给 PIN、免同意名单，而且服务器档位、本机上限都到"锁屏"（3）。Windows 11 的幕布（Default + 锁着）和密码框（Winlogon 上的 LogonUI）都跟过去、能操作，可以替人解锁。点同意的远程、档位 2 的远程在锁屏上什么都看不到（原因 LockNeedsPin / LocalOff / ServerOff）。网页：紫色的"对方电脑：锁屏"；在 UAC、锁屏上"输入文字"的框都不显示打的字，关上框、换了界面、换了连接状态都清掉没发的字；需要时标签上有 Ctrl+Alt+Del。
      - 电脑前有没有人（让远程停一下）：工作进程里单独一个线程 `remote-presence`（只收消息的窗口，原始输入 RIDEV_INPUTSINK；真键鼠的 hDevice 不是 0，SendInput 注入的是 0），不跟着切桌面。安全界面、锁屏上电脑前的人一动真键鼠，远程的操作停 5 秒（还能看，原因 LocalUser）；平常桌面上不停。LogonUI 上的真键鼠收不收得到没验过。
      - 重新锁屏（用户定的，照字面做）：解锁前 10 秒内远程在锁屏上成功操作过（按键、文字、鼠标键、滚轮、特殊键，真送进去了的才算），而且解锁之后电脑前没人用过，结束时才锁回去；解锁之前电脑前的人动过不算数。都由服务按自己能确认的定（`RelockTracker` 在服务里用）：
        - 许可：工作进程在锁屏上操作之前要先拿服务的许可（`lockOperating`）。服务按自己的上限、自己看到这个会话这一次登录锁着（锁定通知还没确认解锁，或者锁屏标志说锁着）、没暂停、没在收尾才给，先在数据目录记一份（`relock-{远程 Id}.json`，Pending，带版本号）再回答：许可编号和服务定的到期时刻（3 秒，SleepClock，两边共用的含睡眠的时钟）。工作进程到期前 1 秒就换新的，不按自己发请求的时刻算，回得慢也不会把已经批了的字丢掉；没拿到许可的那一下不做，告诉控制端"没送到，请再试一次"（网页不自动重发，3 秒最多说一次）。
        - 送进去了：只算 InputController 真交给系统的（sink 收下了的；零滚动、没按下过的松开、挡掉的不算），带着许可编号报（`lockOperated`，半秒最多一次，quiesce 时报最后一次）。服务按那个许可当时给没给算：在许可有效期里、不早于发许可的时刻；之后调低上限、暂停都不抹掉它（它只会让服务多锁）。
        - 锁没锁是服务自己每 250 ms 看的锁屏标志，单独一个循环（问界面进程的那个循环另外跑，不会拖慢它）；解锁的时刻就是看到的那一刻。看到解锁过 1 秒再判：解锁前 10 秒内有"送进去了"就是远程解的锁（确定）；工作进程已经没了、只有拿过许可的在窗口里，也算（不确定）。之后又锁上、电脑前的人自己解开的，之前那次作废。
        - 电脑前有没有人用：每秒问一次那个会话里的界面进程（登录用户的身份，它自己的原始输入，不算注入的），它报最近一次真键鼠的绝对时刻（SleepClock），不报"多久以前"（睡一觉、回话晚了都会算错）。比服务看到的解锁时刻晚的才算"解锁之后有人用"。有一阵问不到就记在这次的记录上，之后问得到了也不抹掉；远程停下以后再问一次。看不到就按"不知道"算，照样锁回去，留话里说"这台电脑看不出你是不是回来了"。工作进程看到的只用来让远程停一下，不用来决定锁不锁。
        - 锁回去：每次动手之前（每次 LockWorkStation、断开会话之前都是）再读一次那一份记录、再看一次控制台（同一个会话、同一次登录、没锁）、再问一次界面进程解锁之后有没有人用；哪一样说不准就不动手，记录留着。请界面进程 LockWorkStation（它说"好"只是发起了），服务自己看到同一次登录锁上了才算，最多等 5 秒；没锁上再试两次，真服务再试一次断开那个会话（WTSDisconnectSession），要看到同一次登录的连接状态问得到、而且不是 Active 才算断开了。还不行记录留着，后台每 30 秒再试，服务停了下次起来再处理。一次只做一件。
        - 记录只凭确定的事删：锁上了、断开了、换了一次登录、解锁之后电脑前的人用了电脑；Pending 的到那次操作之后 10 秒还没看到解锁。结束时还锁着、但 10 秒之内远程在锁屏上真送进去过的（Enter 已经送进去、Windows 还没解开），交给后台接着看完那 10 秒，这中间看到同一次登录解开了就照常锁回去。写记录一个一个来，带版本号，旧的盖不掉新的。
        - 结束分两步：服务先叫工作进程停下键鼠（quiesce），判完、锁完，再叫它整个停下（stop 里带结果，写进最后的遥测 `unlockedByRemote`、`relocked`）。服务停止时先把正在跑的远程收尾，再停界面进程。
        - 服务重启后：记录按同一次开机（含睡眠的时钟算的开机时刻，按分钟、差一分钟以内）、同一个会话、同一次登录才算数（问不到登录时间的留着下次再看）。Obligation 照样锁回去，界面进程连上以后先看一眼解锁之后电脑前有没有人动过（真键鼠；没起过工作进程时 GetLastInputInfo 变新了也算）。Pending 只在那次操作之后 10 秒还没过时接着看；过了就不知道是谁解的锁，不锁（电脑前的人自己解的不能被锁回去）。时刻都用含睡眠的时钟（GetTickCount64）：.NET 11 的 Environment.TickCount64 在 Windows 上不算睡眠的时间。
      - 给电脑前的人留话（这次远程在锁屏上看过、或者替人解过锁才有；"看了 / 操作了"按服务收到的"送进去了"，拿过许可没送进去的只算"看了"；待了多久按服务自己看到锁着的时间，不到 1 秒也算 1 秒）：服务第一次批锁屏的画面时就先记一段（还不发），收尾时换成结果再发，中途调低上限也照发；服务崩了、停了，下次起来按记下的那段发。一段一个文件（`notice-{Id}.json`），绑着会话和那一次登录，只给那个会话、那一次登录里的界面进程，它说"看过了"（带着这段的编号）才删这一段。说法：替你解了锁、结束时已经重新锁上 / 不确定你是不是回来了、所以重新锁上了 / 这台电脑看不出你是不是回来了、所以重新锁上了 / 你回来用了电脑、所以没有重新锁上 / 还没能重新锁上、会再试。
      - 事件日志：进出 UAC 按服务批了那种界面的画面算，进出锁屏按服务自己看到锁着算；"在上面可操作多久"是工作进程报的（标明了）。
      - 通过"输入文字"打的密码是中继上 TLS 里的一条明文 Text 帧：Cloudflare 的边缘和我们的服务器能读到，哪里都不记日志；被控端、中继解出来以后就把收数据的缓冲清掉，键鼠队列里取走的字也不再留着。
    - **服务和工作进程之间（第 6 小步、f78b、f9、f9b 复查以后）**：
      - 绑哪一次登录：起工作进程时问 WTS 的登录时间，问不到（一时失败、PIN 远程开始时还没人登录）就先空着，之后第一次问到确定的就绑上（登录以后的 PIN 远程接着用）；问不到的一律不算对得上（两边都是空的也不算）。批帧、锁屏许可、Ctrl+Alt+Del 都按它。
      - 租约：服务每秒送一次权限状态（编号、暂停没有、上限第几版、服务定的到期时刻：SleepClock 上 4 秒以后）。工作进程按到期时刻算，不按收到的时刻，晚到的旧租约续不了；上限每调低一次版本号加一，先把带新版本号的租约发过去，工作进程手里的版本旧就先当暂停，等 restrict 用上；注入、批帧之前都对一次。管理管道存上限以后等正在跑的远程用上（工作进程确认了、或者没确认就收掉了这次远程），最多等 5 秒，等到了才回"propagated"。
      - 同意应答：点同意以后问服务器之前记下是第几代连接；应答回来之前断过线的，开始以后照样按旧的一代算（暂停安全界面、锁屏，等重连后的补发）。问服务器这次远程的档位（`SessionLevel`）：服务器说"没有这个方法"（老服务器）才不再问，别的出错下一轮接着问；服务器说这次远程已经不在了（null）就照"远程被结束"收掉。
      - 平常桌面的批帧带着服务看的时刻和那时的锁屏代数：工作进程只在服务看的时刻之后 100 ms 内、锁屏代数没变时用，不按收到回话的时刻算。
      - 键鼠：慢的探测（界面、锁屏标志、控制台、Winlogon 上的窗口、前台窗口和它是不是 consent.exe）在键鼠线程上、锁外、挂上目标桌面以后做；锁里只对这一眼不超过 250 ms、gate 没换代、和 gate 看准的一样、租约和版本号、没在收尾。UAC 要前台窗口是 consent.exe 的（不光是最上面看得见的窗口），对不上就盖住重新确认。安全界面、锁屏（包括 Default 上的 UAC 和幕布）上每一段第一次放进去的输入记下前台窗口，之后换了就丢掉、让 gate 重新确认（段号换掉）。按着鼠标键时的移动也过这道闸。不让发的松开记成欠着，在确认能发的界面上全部松开时再发；全部松开也过同样的闸（围栏、新鲜、没在收尾）。
      - Ctrl+Alt+Del：服务问完 WTS 和策略以后、发之前再对一次没过期、锁屏代数没变、控制台还是这个会话这一次登录。
      - 服务批每一帧画面、声音（平常桌面的也批，平常桌面的结果工作进程记 100 ms）：服务自己看控制台是不是这个会话、Active、还是起工作进程时那一次登录；平常桌面要会话没锁、服务没收到锁定通知（锁着的话要这次远程本来就能看锁屏）；UAC 还要没暂停、能看 UAC；锁屏要没暂停、能看锁屏。
      - 锁定通知：按会话的"按锁屏算"标志，收到锁定通知就按锁屏算，收到解锁通知而且锁屏标志也说没锁才放开；服务刚起来时锁着或问不到也按锁屏算，同样要等解锁通知。代数只增。开发模式的服务按测试文件（或者只用测试画面时一律没锁），不看开发用的电脑自己锁没锁。
      - 和服务器的连接：服务这一级有代数和"暂停"。长连接断了（Reconnecting）新的一代开始，正在跑的远程暂停安全界面、锁屏（之后才建的也继承），只有这一代连接上收到的、这次远程的补发请求用上了才接着来；更早的那一代收到的不算。状态每变一次编号加一经管道送过去，服务每秒再送一次当租约，工作进程 4 秒收不到就当作暂停。跑着远程时被控端每 15 秒问一次服务器这次远程现在的档位（新的 hub 方法 `SessionLevel`，老服务器没有就不再问，老被控端不调），比现在的低就照着调低：连接一直在、推送丢了也补得上。本机上限存好后马上调低正在跑的那一次，再在建远程的锁里补上正在建的那一次。
      - 剪贴板：服务放行时要控制模式、远程还在、桌面状态编号是最后报的那次而且是平常桌面上能操作、服务自己看到控制台是这个会话而且没锁；放行时取作废编号跟着请求走，换界面就换编号（在锁里换），界面进程真读写之前对一次，托盘还要自己看一眼：输入桌面问得到而且叫 Default、会话没锁、前台窗口的程序认得出来而且不是 consent.exe（PromptOnSecureDesktop=0 时 UAC 就在 Default 上），哪一样问不到都不读写。工作进程发给控制端的剪贴板出队时再对一次代数，对代数和交给 WebSocket 和画面一样在 `_mediaLock` 里一起做。
      - 画面、声音：中继队列里的带着段号、出队时再对；交给传输的最后一下和收紧排成一队；收紧时快速线路上留着准备补发的包也作废（自己留的清掉，库自己留的换成空的；换不了的记一次日志）。库在处理重发请求时手里已经拿着的包还会发出去，这个库最多留 1 秒（见下面的空子）。
      - 网页：在 UAC、锁屏上"输入文字"打了没发的字，连接断了、在重连时也清掉；中继不转只看模式控制端发来的文字、剪贴板时也把收数据的缓冲清掉。
      - 无界面的界面进程（`--headless-ui`）只在测试钩子开着、起它的服务进程不是 SYSTEM 时才启动。
    - **威胁模型（现在）**：本机上限是那台电脑的管理员定的边界，网页上的设备档位、点同意时的勾选都只能再往下调。
      - 档位 1（同意并勾选）：服务器被攻破也拿不到管理员，除非电脑前的人对一次自己接受的控制会话勾了选项；勾选只对回答的那个人那一次登录算。以那个人身份跑的程序能替他点同意窗口。
      - 档位 2（PIN 和免同意不用问）：攻破的服务器能伪造一次 PIN / 免同意的控制会话（被控端核对不了 PIN 和名单），在登录着管理员账户的电脑上替人点 UAC 的"是"，拿到管理员、进而 SYSTEM。主人接受了这一点（默认上限是 3）；不想要就在托盘里调到 1 或 0，或者网页上调低。
      - 档位 3（再加锁屏）：再加上看到锁屏（头像、名字）、在密码框里打字（不知道密码或 PIN 解不了锁）、按 Ctrl+Alt+Del（注销、切换用户、改密码、关机都在那个界面上）。点同意的远程、档位 2 的远程永远到不了锁屏，也没有 Ctrl+Alt+Del。
      - 工作进程：去特权的 SYSTEM 令牌（只留一项特权），完整性还是 System；它说的只作参考，服务的批帧、Ctrl+Alt+Del、剪贴板、重新锁屏、留话、事件日志都按服务自己的上限和自己看到的控制台来，它报的只会让服务更小心。它和服务还共用 SYSTEM 身份能访问的数据目录，被攻破的工作进程能改那里的文件（下面的空子）。
      - 主人接受、这一版不再做的（f9b 复查的新 3、早 7 / 新 14、新 15）：① 工作进程还是 SYSTEM 身份（只是没有特权），能写服务的数据目录（重新锁屏的记录、留话），截屏和注入也在它里面；被攻破的工作进程不在这套设计防得住的范围里，服务这边"凭自己看到的定"的规则照旧。② 快速线路的库（SIPSorcery 10.0.19-pre）处理重发请求时先拿到包再发，收紧那一下它手里已经拿着的、批过的包最多在收紧后 1 秒左右还会再发一次（库只留 1 秒）；我们自己留的包收紧时清掉，库的缓冲换成空的。③ 无界面的界面进程只核对起它的服务进程不是 SYSTEM，同一用户身份、开着测试钩子的程序也能起它（装好的 SYSTEM 服务起不了它）。
      - 还剩的空子：服务停着的那一阵（崩了、SCM 停了）远程在锁屏上的操作之后有没有解锁、是谁解的看不准：重启时离那次操作超过 10 秒就不锁回去；被攻破的工作进程能在它被允许的界面上随便注入（它就是注入的那个），也能不报锁屏上的操作（那样服务不会因为它锁回去），能改数据目录里的记录；Winlogon 上"第一个看得见的窗口"只是代表屏幕上显示的那个，同一个窗口里换了内容认不出来；快速线路上切换前的一帧延迟超过 300 ms + 往返时可能在回执后才画出来；平常桌面的画面服务批的结果记 100 ms；已经交给系统的字节收不回；LockWorkStation 之后服务确认的是锁屏标志，和界面进程同一用户身份的程序能干扰它锁屏（那时服务会断开会话）；精确式触摸板的原始输入设备号可能是 0（会被当成没人，偏向锁回去）；任务管理器、提权命令行的窗口检查和 SendInput 之间的空子（第 1 小步）对不能处理 UAC 的远程照旧存在。
    - 测试：`SecureDesktopFollowTests`（操作和锁屏规则、没定义的同意方式、锁屏只给级别 3、按锁屏算时两头都严、认不出来的 Winlogon 只给能看锁屏的、锁着却是没见过的桌面、Winlogon 上最上面的窗口换了、真键鼠停 5 秒、键鼠线程跟到允许的桌面、用户定的重新锁屏规则、记录、留话、勾选绑定、钩子文件的 physical 计数）、`InputPumpGuardTests`（问服务不让就不做、全部松开不允许就欠着、哪里都不让操作先回原来的桌面），`SecureInputEvidenceTests`（只有真交给系统的才算送进去了、不让发的松开欠着、全部松开也过最后那道闸、记录带版本号、Pending 只按送进去的算），`DesktopGateTests`、`DesktopPolicyTests`、`SecureAttentionTests`、`SecureSessionRecordTests`、`DesktopWatchTests` 按新规矩改了；`RemoteTests` 加了被控端问这次远程的档位。网页 `RemoteView.spec`、`DeviceSettingsDialog.spec`。`E2E_AGENT_MODE=service-dev node e2e/remote.cjs`：勾选后在 UAC 上能点能打字、回执前的点击不算；档位 2 的 PIN 没有 Ctrl+Alt+Del；档位 3 的 PIN 的 Ctrl+Alt+Del（菜单和标签上各一次）；锁屏的紫色画面、密码框、远程替人解锁后重新锁屏（开发模式只写日志）和留话、解锁后有人用就不锁、锁着时有人动真键鼠就停；点同意的远程在锁屏上是 LockNeedsPin，档位 2 是 LocalOff。
  - **两条线合在一起以后（被控端 0.8.14，2026-11-27）**：跟进线（UAC、Ctrl+Alt+Del、锁屏）和安装线（安装加固、交接、首次运行窗口、托盘切换、别的账户）合到同一个版本里，下面几处是合并时定的：
    - 功能清单只有一个（`AgentHooks.Features`）：按用户运行的被控端在入口开放时报 `serviceSwitch`，系统服务在策略允许时报 `sas`；上报里同时带本机上限。网页的"装成系统服务"提示只看按用户运行、报了 `serviceSwitch` 的电脑。
    - 本机上限和事件日志来源只由服务启动时写（`ServiceFixups`：没有值、也没记过才写默认的 3，只写一次）。安装程序不写它们；安装事务动手之前记下这两样原来的样子，退回时等服务停了再放回：全新安装退回后不留下，升级退回时管理员设过的上限不动，升级本身也不会改已有的值。卸载时删掉本机上限，事件日志来源留着（见下面"虚拟机第三轮之后"）。安装记录和 SAS 策略由安装事务写（不再用跟进线原来那份 `install.json` 写法）。
    - 别的账户登录在电脑前（不是归属账户，也不是这次远程开始时同意过的那一次登录）：工作进程里的 `LoginProbe` 把画面、键鼠、声音都停住，服务这边也在批帧、锁屏许可、Ctrl+Alt+Del 共用的那道登录核对（`LogonMatches`）里看同一条规则（`SwitchDecision.ConsoleLoginAllowed`），问着的时候一样都不放；同一时间只问一个，答复以服务自己看到的登录为准。答"是"才把这次远程改绑到这一次登录（之后的锁屏留话、重新锁屏、Ctrl+Alt+Del 都对着这个人），上一个人勾的"也允许处理管理员确认"不再算；答"否"、没答就结束。没人登录时照旧不问；归属账户换了一次登录（同一个账户注销又登录）仍按跟进线的规矩不算对得上。
    - 托盘问"会断开，确定吗"时暂停远程键鼠：改成计数的暂停，用 using 拿着（提前返回、出错都会恢复；几个问题叠着时最后一个关了才恢复），普通方式的收数据线程和服务模式的键鼠线程（`InputPump`）都看它。
    - 收尾：安装线让新远程最多等旧的工作进程 15 秒；服务停止（SCM、安装程序升级）时正在跑的远程照样先停键鼠、判锁不锁、锁回去，再停界面进程；15 秒内没做完的，重新锁屏的记录在数据目录里，服务下次起来接着处理。按用户运行的被控端交给服务（托盘切换）时，那次远程到不了锁屏，不会有要锁回去的。
    - 托盘菜单：状态、设备码、连不上的原因、断开、开机自启、检查更新、「装成系统服务…」（按用户运行）、「锁屏和管理员确认时的远程…」（系统服务）、重新设置、打开日志目录、退出。
  - **虚拟机第二轮之后改的（2026-11-27，真装成服务才看得到的几处）**：
    - 按用户运行的被控端起不来（托盘一直"出错，5 秒后重试：拒绝访问"，首次运行窗口不出）：`Elevation` 以前用只要了查询权限的令牌调 `IsInRole`，它要复制令牌，普通账户、没提权的管理员都"拒绝访问"。改成 `CheckTokenMembership`（不用开令牌）加 `TokenElevationType`，从不抛；查不出来按"提权的管理员"算（正在远程时不提供装成服务），记日志。别处判断管理员的也都用它。能不能提供"装成系统服务"的核对出错一律是"不提供"并记日志。
    - 安装、卸载都只显示"未指定的错误"：停服务后等远程协助进程退出用的是 WMI（经 `dynamic` 调 COM），发布出去的单文件程序里枚举结果时报 E_FAIL（笔记本上用同样的发布设置复现过）。改成 Toolhelp 快照 + `QueryFullProcessImageName` + `NtQueryInformationProcess`（启动参数）+ 进程令牌（账户），安装程序提权后打开 SeDebugPrivilege；看不了的进程记一笔、不挡安装。安装、卸载、恢复、重新设置、本机设置里出的错都经 `InstallerFailure`：带堆栈记日志和应用程序事件日志，给人看的是我们写的中文（框架、COM、系统的原话只进日志），并说去事件查看器的哪里看。每种提权后的模式都装了最后一道接异常的（WinForms 线程上、后台线程上的都记下、弹窗），命令行安装没装成时一定弹窗（以前交接失败时提权后的窗口一关就什么都没有了）。卸载也记 install.log（程序目录可信时）。
    - 卸载时"Cannot write to the registry key."：改 `HKLM\SOFTWARE\PrivateChat` 下那几项的权限要按"可写"打开（.NET 不管实际要了什么权限，只看这个），SYSTEM、提权的管理员现在一律按可写打开。手动删掉那一项后它又以默认权限回来：是卸载退回后重新启动的旧 0.8.14 服务写的（那一版还直接建这一项），不是新版本。
    - 点同意并勾了 UAC 的远程看不到 UAC、Ctrl+Alt+Del 界面黑屏点不了：Winlogon 上"最上面那个看得见的窗口"在真 Windows 上一会儿换一个（UAC、LogonUI 都有好几个窗口），按窗口句柄比，每一帧画面、每一下键鼠都被当成换了界面丢掉；consent.exe 的凭据也时有时无。改成从上往下找第一个看得见、有大小、本会话里以 SYSTEM 跑的进程的窗口，记下的是那个进程（换了一个 UAC 提示、换成锁屏都是另一个进程，照样重新确认），每次换了在工作进程日志里记一行"Winlogon 上最上面的是进程…（类名…；从上往下：…）"。Desktop 帧多一位"认出了是 UAC 提示"（位 4，老网页不看）：网页上认出了才写"Windows 安全提示（管理员确认）"，别的写"Windows 安全界面（Ctrl+Alt+Del 等）"。
    - 暂停的遮罩上没有原因：被控端发了原因，但发的是"认不出来"（上一条的毛病），网页又没给"认不出来""登录界面"配话，就显示那句笼统的。现在认不出是 UAC 的 Winlogon 对本来就不能看 UAC 的远程（没勾、本机关了、主人关了）说那条真正的原因；"认不出来""登录界面"也有自己的话。
    - 锁屏留话重启后不显示：留话绑的是那一次登录。改成绑那个 Windows 账户（SID）：他下次登录、解锁时看到（重启以后也是），看过才删；没记账户的旧记录照旧。
    - 扫了一遍只在开发模式跑过的系统调用：去特权的工作进程拿不到 `WTSQueryUserToken`（要 SeTcbPrivilege），以前查电脑前是谁一律得到空的，装服务时记下了归属账户的电脑上，工作进程会把每个人都当成"别的账户"、问不出来就结束远程（虚拟机那台是 0.8.13 装的、没有归属，所以没碰上）；改成拿不到令牌时按会话里的用户名查 SID。
  - **虚拟机第三轮之后改的（2026-11-27）**：
    - 从没提权的一方交设置给提权的安装程序（命令行 `--install 配置串`、首次运行的「装成系统服务（推荐）」、托盘的「装成系统服务…」）全部失败（0x80070522）：提权的一方建给发起方回连的管道时，用 .NET 的 Audit 那一节写"中"的完整性标签，那条路要 SeSecurityPrivilege，提权的管理员没打开它。标签要留着（提权进程建的管道，中完整性的发起方要能往里写），改成建管道时用原生 `CreateNamedPipeW` 加从 SDDL 转来的安全描述符写进去（标签不高于自己时不要特权；笔记本上以没提权的账户验过：老写法同样报 0x80070522，新写法建得起来、连得上、读回来是 `S:AI(ML;;NW;;;ME)`、同名第二个实例建不起来）。其余的管道：发起方建、提权的一方来连的（高往中写，本来就行），服务建给界面进程、工作进程的（没写标签，真电脑上一直能用），管理管道只给管理员，都没改。没装成时一定让人看到原因：没提权的一方以前把提权那一方说的原因丢了，只剩"没能把设置交给系统服务"；首次运行的窗口弹一句"没能装成系统服务（原因），先只在这个账户里运行。"再接着按用户配对；托盘里弹窗说原因（以前是可能被藏起来的托盘气泡）。
    - Ctrl+Alt+Del 界面黑屏、只有鼠标移动到得了：采集、注入之前都要求"前台是 consent.exe"，这是给 UAC 的，Ctrl+Alt+Del 界面是 LogonUI 画的，每一帧、每一下点击和按键都被丢掉（鼠标移动不过这一关）。现在只有认准了的 UAC 提示才这样要求；工作进程的日志里那一段写着"不是 UAC（Ctrl+Alt+Del 之类）"或"UAC 提示"。
    - UAC 提示的标签写成"Ctrl+Alt+Del 等"：网页的连接把收到的 Desktop 帧一项一项抄给页面时漏了"认出了是 UAC 提示"这一位。
    - 留话窗口的「知道了」点了没反应：窗口不是对话框，按钮的 DialogResult 关不掉它，改成点了就关。
    - 设置窗口没从剪贴板预先填配置串：只认网页「添加电脑」里复制的配置串（PCA1. 开头；单独一个网址不填，是有意的）；读剪贴板时被别的程序占着会再试（最多半秒），拿不到 Unicode 文字再拿 CF_TEXT，整个最多等 1 秒（原来 200 ms，虚拟机上不够）；没填的原因记一行日志。
    - 设备码、连不上的原因这些窗口在资源管理器后面：后台程序 Activate() 常常不管用，改成先置顶一下再放开。
    - 卸载时不再删事件日志来源（只有几个值，指向系统自带的 .NET EventLogMessages.dll）：删了以后以前记下的事件在事件查看器里只剩"操作成功完成。"；只有全新安装没装成、退回时才删。
  - **虚拟机第四轮之后改的（2026-11-27）**：
    - 没提权交设置的三条路这回卡在下一步：提权的安装程序在 `RunAsClient` 里（模拟着发起方，Identification 级别）用 `WindowsIdentity` 读对方的 SID，那是第一次要用 System.Security.Claims，模拟着别人时线程打不开单文件程序去装它，`FileNotFoundException`。笔记本上同一个账户、两个进程、发布出来的单文件程序就能复现（同一个程序集、同一个异常）。改成：看管道那头是谁一律走 `Platform/PipeClientIdentity`，模拟着对方的那一小段只调 `ImpersonateNamedPipeClient`、`OpenThreadToken`（按自己的身份开）、`RevertToSelf` 三个 P/Invoke（参数只有句柄和整数），换回自己以后再从令牌句柄上读 SID、查管理员组；第一次用之前把这几个调用都先调一遍、方法先 JIT 好；换不回自己就直接结束进程。`PipeChannel.RunAsClient` 去掉了（只有锁屏实验程序里还直接用 .NET 的那个，它是故意以工作进程的身份调 SendSAS）。用到的三处：服务的管理管道（来的是不是提权的管理员）、安装程序核对来要配置的是 SYSTEM（服务）、安装程序看发起方是哪个账户。
    - 别的权限比平常少的时候第一次跑新代码的地方：键鼠、截屏线程挂到 Winlogon 上只换桌面、不换令牌，读文件不受影响；去特权的工作进程还是 SYSTEM（只是没有特权），读程序文件、解压目录都不要特权；界面进程以登录用户的身份从 Program Files 起，程序文件对用户可读（0.8.13 起拷过去就是这样）；换版本的进程改名前先把引用的程序集装进来（第二轮）。都没有再模拟别人。
    - 没提权的一方弹的"安装没有完成"带上提权那一方说的原因和去事件查看器哪里看，弹到最前面（以前收结果时只按退出码重建，原因丢了；框压在资源管理器后面）。
    - 已经提权直接 `--install`、电脑上有按用户运行的那一份在跑时：照旧会把它关掉、在网页上变成新设备，但安装窗口点"安装"之前就写着这件事，并说想沿用原来的设备要从那份程序的托盘菜单里切换。
  - **虚拟机第五轮之后改的（2026-11-28）**：
    - 没提权装（命令行、首次运行）以后设备码窗口只在任务栏上闪：界面进程是服务开的，没被人点过，Windows 不让它换前台（先置顶再放开也不够，安装窗口一关前台就回到别处）。改成拿着前台的一方把权利让过去：提权的安装窗口装好后开着、还在最前面的那几秒，每 0.3 秒对"这个会话里、程序路径是 Program Files 下装好那份"的进程调 `AllowSetForegroundWindow`（不用 ASFW_ANY）；发起安装的没提权的一方（命令行、首次运行）装好、退出前也让一次。设备码窗口没到前面时每 0.25 秒再试 `SetForegroundWindow`，最多 20 秒。没人让过时（开机、自动升级后）Windows 不答应，和以前一样只闪；让出的权利一有人按键、点鼠标就作废。要在虚拟机上看：两种没提权的装法点「安装」后设备码窗口到最前面；装好前去点别的窗口时不会被抢走。
    - 远程期间从托盘装成系统服务：问过"是"以后、装好或没装成之前，按用户运行的被控端重报一次功能，把 `serviceSwitch` 换成 `serviceSwitching`（结束后再报一次换回来，两次排队发）。网页暂停时看到它就说"对方正在把这台电脑的远程协助装成系统服务。装好后这次远程会断开，过几秒就能重新连接。"，不再叫人去点「装成系统服务…」。服务器原样转功能名；老网页不认识这个名字，只是不显示那句提示。
    - 首次运行没装成时的话分三种说：Windows 的管理员确认没点「是」（没有回执）、安装窗口点了「取消」或放着两分钟自己关了（回执是"已取消"，这两种分不开）、其余用安装窗口自己说的原因；后面接"现在先只在这个账户里运行，远程协助照样能用。以后想再装，可以在屏幕右下角的托盘图标上点右键，选「装成系统服务…」。"
  - **虚拟机第六轮之后改的（2026-11-28，装在已经配好对的服务上、安装中途被打断）**：
    - 双击程序问"上次安装没有完成。要恢复后继续设置这台电脑吗？"、点"是"、UAC 点"是"以后什么都没发生：`--recover-install` 只管首次运行（退回到没有服务）和已经提交删除的卸载，装在已有服务上被打断的那笔一律不动、也不说话。现在电脑前的人提权起的 `--recover-install`（不是 SYSTEM）也退回这一种（`RecoveryRules.RecoverOnRequest`，退回和 `--install` 开头做的是同一个 `RecoverPrevious`），服务停着、没有没做完的安装时启动它，等它跑起来（最多 30 秒），然后一定弹窗说结果：撤回了、又在运行；处理过了但服务没起来（请重启、再不行重新安装）；还没恢复完（附上原因）；出错带原因和去事件查看器哪里看。还有一个安装窗口开着时（等 10 秒还拿不到安装锁）也说。退回成没有服务（首次运行那种）不另外说，那边接着按用户运行。发起的那一方不再两分钟就当没恢复、又问一遍；UAC 点"否"时说一句。恢复完再双击：说"已经装成系统服务了"（以前留着过时的记号，一声不响地退出）。开机时服务起的 `--recover-install`（SYSTEM）照旧、不弹窗。
    - 装在配好对的服务上时确认窗口说"设备编号：尚未配对""继续安装会替换……原来的配对"，其实配对留着：窗口以前看的是给服务的许可（同一个服务器的配置串也要许可，因为 Access 凭据会换），不是装完的结果。现在 `HandoverApproval` 另外带一个结果（`PairingEffect`），和 `ImportRules.Merge` 用同一个条件（`KeepsDevice`：配置串是原来的服务器就留着设备编号、令牌和归属）：留着的写原来的设备编号，说"已经设置过（服务器……），继续安装会更新程序，原来的配对保留，不用重新输设备码"（原来有 Access 凭据的加一句会换成这次配置串里的）；换服务器、换成另一台设备的才说会替换；读不出原来设置的照旧说"如果已经配对，会替换"。已经提权、不填配置串的升级也说一句配对留着。窗口按装的时候真会带过去的那份读（`InstallData.ReadPrevious`，以前只读 config.json），装的时候再核对一次：当时说"留着"的，现在必须还是留着，不然请重新确认。按用户运行的那一份会被关掉、变新设备的提醒（第五轮）没改。
    - 安装程序在停了服务以后被结束：交接启动的服务拿不到设置，停在退出码 5（故障重启是交接时有意先关掉的），直到重启电脑才由开机那套退回。现在服务这一步没成、而且发起这笔安装的进程已经不在了（安装记录里的进程号和启动时间对不上、或者退出了），当场按开机时的规矩处理安装记录（`Installer.RecoverForBoot`，退回、恢复故障重启和原来的服务设置），能接着跑就接着跑，事件日志记一条"安装程序中途退出了：服务已经退回到安装之前的设置，接着运行。"。安装程序还在就照旧退出、由它退回（它拿着安装锁，开机那套也不会动）。退出码 5 不是安装记录不让跑，是交接那一步发现安装程序没了。
    - 没改、还剩的：被结束在"已经停了服务、还没启动交接"之间（第六轮第 2 次，服务停着、退出码 0）时没有进程会去启动服务，要重启电脑或者双击程序恢复（上一条）；交接时先关掉故障重启这个顺序不改（交接只认第一次启动的那个进程）。别的账户发起、被打断的安装，双击时照旧只说"已经装成系统服务了"（查不到是不是他发起的），要重启或重新运行安装程序（第八轮之后改了：也问恢复，见下面）。
    - 每次被打断的安装都留一个 `C:\ProgramData\PrivateChat.<编号>.untrusted`：退回做完时这一笔挪开的原数据目录和提交后一样删掉（原来的记录完整才删），装好、退回做完以后再把以前留下的同名目录清一遍（`InstallData.ClearQuarantine`）：只删不读，名字对得上、所有者和权限和数据目录一样、只删认得的文件，普通用户建的、联接、有不认得的文件的都留着。这一次刚说过"保留在……"的那个留到下次。Program Files 旁边的 `PrivateChat.<编号>.untrusted`（原程序目录权限不对时挪开的）不动。
    - 复查后改的（2026-11-28，四处小的）：①换前台的权利只让给父进程是服务进程、而且比服务晚启动的那个（`ForegroundGrantRules.Targets`；界面进程是服务自己用 CreateProcessAsUser 开的，父进程就是服务），普通用户自己双击 Program Files 里那份程序不算；进程号、父进程、启动时间从系统快照里拿（`ProcessList.Snapshot`，没提权的托盘打不开 SYSTEM 的服务进程），查不到服务进程就谁都不让。②清以前留下的旧数据目录只删当时判定过可以删的：原来的记录完整、这次却没删掉（有文件开着）时在目录里放一个 `disposable.id`（写着目录自己的编号，目录只有 SYSTEM 和管理员能写），以后只删有这个记号的；说过"已保留在……"的（原来的记录不完整，里面可能是旧设置唯一的一份）和以前的版本留下的都不自动删，要手动删。删之前先把整棵树看一遍，有一个不认得的就一个都不删（以前先删认得的）。③电脑前的人起的 `--recover-install` 不再一律启动服务：退回了的只在装之前在跑时启动，没退回的照旧启动，禁用的一律不启动；装之前就停着、被禁用的照实说，不说"没有运行起来"；拿不到安装锁时（可能是服务自己在退回，也可能开着另一个安装窗口，分不清）说"现在有安装、卸载或恢复正在进行，过一会儿再试"。④服务自己退回时程序文件还是新版本（正在跑的就是它，换不掉自己）：事件日志写"已经把设置退回到安装之前；程序本身已经是新版本，没有换回去"，真放回了旧程序才用原来那句。
    - 已知、没改的：提权的入口（安装、恢复、卸载）是从普通用户能写的文件夹（下载）里起的，单文件程序解压原生库的目录和 TEMP 也沿用发起的那个进程的环境变量，所以同一个管理员账户里没提权的进程可以预先放好原生库，让提权的那次加载（同一个账户绕过 UAC，不是普通用户提权）。
    - 要在虚拟机上看：照第六轮第 3 项把安装程序结束在停服务后 0.5～1.5 秒：服务自己退回、几秒内重新在线（同一台设备、PIN 还在），故障重启回来，事件日志里有上面那条；结束在更早（第 2 次那种）以后双击下载的程序、点"是"、UAC"是"：弹窗"上次没装完的已经撤回……又在运行了"，设备重新在线；再双击一次："已经装成系统服务了"。在配好对的 0.8.13 / 0.8.14 上用 `--install 地址` 装：确认窗口写原来的设备编号和"原来的配对保留"；换一个服务器地址：说会替换。之后 `C:\ProgramData` 下没有这几次新留下的 `PrivateChat.*.untrusted`（以前的版本留下的、说过"已保留在……"的还在，手动删）。复查后的四处：设备码窗口照旧到最前面（没提权装、首次运行装都看）；用普通账户双击 Program Files 里的程序，再提权装一次，那个窗口不被提到前面；在服务"停止 + 手动"时把安装程序结束在停服务后，双击恢复：说"安装之前就是停着的"、服务还停着；把服务设成禁用再双击恢复：说被设成了禁用、没去启动；服务自己退回那次的事件日志写"程序本身已经是新版本"。
  - **虚拟机第七轮之后改的（2026-11-28，说的话和看不见的框）**：
    - 已经提权、不带配置串打开安装窗口（升级配好对的服务）时一句都不说配对：窗口是在配置串框的 TextChanged 里说的，空框再设成空不触发它，只有带了地址才说。现在填好框以后显式看一次。装好后的最后一句按装完的结果说（`HandoverApproval.KeptAfterInstall`，和窗口里"配对保留"同一个条件）：配对留着的说"这台电脑还是原来配好的那台，网页上不用重新输设备码"，要新配对的才说"如果托盘显示设备码，请到网页上输入"。
    - 首次运行没装成时叫人"在托盘图标上点右键，选「装成系统服务…」"，可没配对的托盘里没有这一项：它要把按用户的配对交给服务（`FirstRunInstall` 的 existing 那条），没配对时没东西可交，所以照旧不放，改成先说"先用设备码在网页上把这台电脑添加好，之后……菜单里就有「装成系统服务…」"。
    - 托盘「装成系统服务…」点"是"以后 UAC 点"否"、安装窗口点「取消」或放着两分钟没点：以前当成不算失败，什么都不说。现在弹"没有装成系统服务：（哪一步没点）。什么都没改，这台电脑照旧只在这个账户里运行，远程协助照样能用。想装的时候，可以再在托盘菜单里选「装成系统服务…」"（`FirstRunRules.TraySwitchFailed`）。已经交出去（这一份要退出）的不在托盘这里说"照旧运行"：重新起的那一份（`--after-switch`）说没装成的原因，"没装好，配对还留着"那种由切换那边说；这几句以前是托盘气泡（会被"专注助手"藏起来，发完马上退出、气泡跟着没了），都改成弹窗。
    - 卸载的"已卸载。"每次都压在别的窗口后面，从后台起的恢复，结果框在资源管理器后面、任务栏上也没有按钮（以前让一个看不见的置顶窗口当主人）：安装、卸载、恢复最后说结果的框、"上次安装没有完成。要恢复……吗"和没装成的弹窗都走 `Ui/FrontMessage`：自己的小窗口，先置顶、在任务栏上有按钮，成了活动窗口（拿到前台或者人点了它）就不再置顶。不模拟按键、不用 AttachThreadInput，拿不到前台时任务栏按钮闪。
    - 托盘切换的确认窗口（交过来的是按用户运行的那一份的配对）加一句：服务这边原来没有配对时"这个账户里原来的配对会带过去：装好后配对保留，网页上还是这台电脑，不用重新输设备码"，都加"发起安装的账户里正在运行的远程协助会被关掉，换成系统服务接着运行"（`HandoverApproval.HandoverText`）；服务原来有别的配对的，前面已经说会替换，不说保留。
    - 卸载偶尔报"有远程协助进程的状态查不到，请稍后再试。"然后退回：卸载停完服务、等它和它开的进程退出时，碰上一个刚退出、还有别人拿着句柄的 SYSTEM 进程（服务进程自己或它开的进程，停服务后 0.4 秒），这种进程打得开、账户读得出，程序路径读不出来（Windows 给错误 31，笔记本上复现过），以前就当"查不到"直接失败。现在 `ProcessList.Inspect` 读完再看一次退出码，退出了就算没了，接着等别的（跟没配对没关系，什么时候停服务都可能碰上）。那次之后"挂了 15 分钟的进程"是卸载程序自己：它弹的出错框压在后面没人看见，一直等着点"确定"（上一条改了框）。还在跑、真读不出路径的照旧报这句。
    - 要在虚拟机上看：①已经提权的 `--install`（不带地址）装在配好对的服务上：打开时就有"这台电脑已经设置过（服务器……）。这次只更新程序，原来的配对保留……"，点安装后最后一句是"这台电脑还是原来配好的那台，网页上不用重新输设备码。这个窗口可以关了。"；全新的电脑上不带地址装照旧是设备码那句。②首次运行 →「装成系统服务（推荐）」→ UAC"否"、再试一次点「取消」：两个框都写"先用设备码在网页上把这台电脑添加好，之后……菜单里就有「装成系统服务…」"；配好对以后托盘菜单里真有这一项。③配好对的按用户托盘 →「装成系统服务…」→"是"→ UAC"否"：弹"没有装成系统服务：Windows 弹出的管理员确认没有点「是」。什么都没改……"，远程（如果有）照常；再来一次 UAC"是"，确认窗口里有"配对保留""会被关掉，换成系统服务接着运行"两句，点「取消」：弹"……安装窗口点了「取消」……什么都没改……"。④卸载（管理员命令行、从「设置 → 应用」各一次）：问话和"已卸载。"在最前面，或者至少在别的窗口上面、任务栏上有按钮；从后台控制台起的恢复，结果框在资源管理器上面。⑤全新装好、还没配对的服务马上卸载几次：不再出"状态查不到"。
  - **虚拟机第八轮之后改的（2026-11-28，双击不再问恢复）**：
    - 先用托盘「装成系统服务…」换成系统服务、再把安装程序结束在停服务以后（服务停着、`InstallState\Pending` 还在、设备离线），双击下载的程序三次都说"已经装成系统服务了，看看屏幕右下角的托盘图标"，不问恢复，只有重新运行安装程序才修好。不是第七轮之后改坏的，是电脑的状态不一样：双击时这个账户要先"认领"记录里那笔安装（`SwitchCoordinator.CurrentSender`），首次运行的那种（setup）只认还没设置过服务器的账户；托盘切换交出去以后，这个账户里的 `config.json` 清掉了配对、留着服务器地址（`SwitchDecision.ClearPairing`），于是认领不了，认领不了的一律说"已经装成系统服务了"。第七轮做这一项时这个账户里只有 agent.log、没有 config.json（托盘切换是在后面做的），所以认领得了、问了。`ProcessList.Inspect` 的改动不在这条路上（只用在卸载等进程退出、换前台）。
    - 现在认领不了的也按记录说（`SwitchDecision.Unclaimed`，开机自启时照旧不说话）：记录里还有没做完的那笔、登记的安装程序（或者接手它的服务）都不在了：问"上次安装没有完成。要恢复后继续设置这台电脑吗？"，和认领得了的一样起提权的 `--recover-install`（那边自己按记录核对退不退）；安装程序还在：说"现在正在安装远程协助……"；没有没做完的：服务在跑才说"看看屏幕右下角的托盘图标"，停着的照实说"装成了系统服务，但现在没有在运行……请重启一次电脑；还不行的话，重新运行一次安装程序"（认领得了、记号过时的那两处也是这样）。别的账户发起的那笔也一样问恢复（打不开它的安装程序进程时按还在算，说正在安装）。认领的规矩本身没改（运行中每 5 秒看一次要不要让给服务的也用它）。
    - 自己的小框（`Ui/FrontMessage`）：卸载那句问话的默认按钮改成"取消"（以前的 Windows 框默认是"确定"，会删东西的问话不该一按回车就删）；Esc 和右上角的 × 都按"取消 / 否"算；是 / 否写成"是(Y) / 否(N)"、能按 Y、N，和以前的 Windows 框一样。有没有图标、按钮顺序照旧跟着各处原来的框（卸载、恢复的没有图标，托盘切换没装成的是"i"）。恢复的问话默认还是"是"。
    - 已经对过、没改的：全新装（要新配对）的安装窗口最后一句"如果托盘显示设备码，请到网页上输入"在设备码窗口出来以后还留着，说的是对的；配对留着的（升级、托盘切换）说"这台电脑还是原来配好的那台"，第八轮第 1 项看到的就是这句。
    - 要在虚拟机上看：①配好对的按用户托盘 →「装成系统服务…」装好（这个账户里留下只有服务器地址的 config.json），再用 `k7.cmd 0 <tag> stopped` 把安装程序结束在停服务以后：双击下载的程序（资源管理器里真双击一次、从后台控制台起一次）问"上次安装没有完成。要恢复……吗"→ 是 → UAC 是：弹"上次没装完的已经撤回……又在运行了"（在最前面），设备重新在线、PIN 还在；再双击："已经装成系统服务了，看看……托盘图标"。②同样的坏状态，UAC 点"否"：说"要管理员同意才能恢复……"，状态不变。③不结束安装程序、确认窗口开着时双击：说"现在正在安装远程协助……"。④服务装好、没有没做完的，`sc stop PrivateChatAgent` 以后双击：说"装成了系统服务，但现在没有在运行……"，不叫人看托盘。⑤卸载的问话：回车、Esc、× 都不卸载（不再弹框，什么都没删），点"确定"才卸载；恢复的问话按 N 是"否"。
  - **第三步的真机验收清单（两条线合在一起的一份，都还没做）**。Windows 虚拟机用签名的测试版装成服务（工作进程去特权）；"真显卡"指家里的 RX 580 / 1050 Ti / 780M。每一条都要同时看被控端日志、事件查看器、网页上的提示。
    - **首次运行窗口全新安装**
      0. 按用户运行（普通账户、没提权的管理员、提权的管理员各一次）：托盘起来、首次运行窗口出来、右键菜单不崩，agent.log 里没有"拒绝访问"；已经按用户运行的电脑自动升级到 0.8.14 后照常在线。
      1. 首次设置分别用同账户管理员、标准账户输入另一管理员密码、拒绝 UAC 和取消安装。核对 UAC 在前台、安装窗口的二次确认、托盘始终只有一个、助手立即可用的紧急断开键和设备码。试用 Alt+F4 关闭进度窗口，试在安装和恢复中途打断。新机装成服务后 HKCU Run 无此项，按用户配对后有此项。另验打开设置后切到 RDP、网络盘、SUBST、USB（也测标为固定磁盘的 USB 硬盘）、提权前移动程序或它上面的文件夹、重新设置和中文 Edge、SmartScreen、UAC、智能应用控制的实际提示。
      2. 装好后第一次启动：本机上限写成 3、`install.json` 里记一次、事件源 PrivateChatAgent 登记好；托盘里「锁屏和管理员确认时的远程…」显示"现在：…"，点开要管理员同意，保存、取消提权、关窗口都对；安装窗口和首次运行窗口里的说明和实际能做的一致。
      3. 首次运行装到一半失败、取消、回退：本机上限和事件源都不留下（`reg query HKLM\SOFTWARE\PrivateChat\Agent`、事件日志来源），原来按用户运行的配对照常。
    - **命令行安装（`--install 配置串`、已提权的 `--install`）**
      4. 在最早受支持的 Windows 10 和 Windows 11 上全新安装。五个数据目录均归 BA、禁止权限继承、只有 SY/BA 两条可继承的完全控制。核对 Program Files 目录、相对句柄读取、四份记录。用内置 Administrator、关闭 UAC、个人默认所有者策略重试；验证新的解压目录。
      5. 同一账户提权、标准用户输入另一管理员密码、在 UAC 等几分钟、分别取消 UAC 和安装。核对发起账户及 SID、实际服务器、替换提示、默认焦点、点安装前的机器状态、安装中不能关闭、回退后自动关闭、成功十秒关闭。检查调用方对子进程的等待及退出码、正确用户的自启、助手设备码和配对上线。再验已提权、无配置串安装。
      6. 同编号交来不同服务器、Access 密钥、令牌和所有者，逐字节核对原配对。不同编号或服务器分别取消及同意替换。新令牌被服务器拒绝时只显示已保存；回退旧程序并重新保存、更改服务器再升级，核对所有者元数据。
      7. 查新装、曾委派启动权的升级服务 DACL，核对交接、普通启动、故障恢复、重启时的 ServiceMain 参数。缺许可、许可不符或已消耗均不导入；安装进程先退出、首次服务崩溃也要验。检查管道首实例、错误 PID、非 SYSTEM 和远程连接均取不到配置；读请求后检查 Identification 身份，正常连接仍能接入。
      8. 打开安装窗口后调换下载文件、使用未签名包或签过名的旧版本。核对签名和版本、下载标记、程序读取 / 执行权限；自动更新前后各起一次标准用户助手。检查提权环境变量，SYSTEM 和 Release 不认测试开关，验退出 3、4、7、签名拒绝时的机器原状。
      9c. 这几条路上提权的一方看发起方是谁、服务来要配置时核对它是 SYSTEM、托盘设置窗口经管理管道保存（服务看来的是不是提权的管理员）：都不再有 FileNotFoundException；另一个管理员的密码提权（发起方和提权的是两个账户）时确认窗口里写的是发起方的账户。已经提权直接 `--install`、旁边有按用户运行的那一份在跑：窗口里先写着会把它关掉、会是新设备。
      9b. 没提权的命令行 `--install 配置串`、首次运行的「装成系统服务（推荐）」、托盘的「装成系统服务…」：都出现确认窗口（服务器、发起的账户）、装好、同一台设备或新设备上线；故意点"取消"、让一步失败：命令行和托盘弹窗说原因，首次运行弹"没能装成系统服务（…），先只在这个账户里运行。"再接着按用户配对；事件查看器里有带堆栈的记录。
      9a. 全新命令行安装、卸载装好的（自动升级上来的）：不再"未指定的错误"；install.log 里有停服务后等哪些进程（"看不了进程…"只该出现在别的程序上）。故意让一步失败（比如占住 Program Files 里的 exe）：窗口里是说得清的中文，事件查看器的应用程序日志里有带堆栈的记录；空的、默认权限的 `HKLM\SOFTWARE\PrivateChat` 下用命令行安装：要么装好，要么弹窗说明原因，不会提权后什么都没有。
      9. 用未启用 SeDebug 的提权安装程序观察 SYSTEM 服务。普通账户用其他管理员凭据提权，再验 Administrator Protection；核对 runas 子进程的 PID、等待和退出码，服务进程刚退出或拒绝有限查询时核对判断。确认反向管道可创建、保留中完整性标签，正确的普通账户能连，其他账户不能创建实例。普通账户尝试操作提权确认窗口应无效。
    - **从配好对的 0.8.13 升级（安装程序、自动升级各一遍）**
      10. 用安装程序从配好对的签名 0.8.13 升级：原设备保持配对、不用再输设备码；本机上限写成 3、只写一次；事件源登记。先在 0.8.14 上把上限调成 1，再用安装程序覆盖装一次 0.8.14 和更高的测试版：上限还是 1。
      11. 自动升级从 0.8.13 到 0.8.14：新服务报就绪、上限写成 3、事件源登记、「设置 → 应用」里的版本号跟上；签了名但起不来的版本自动换回旧的（这时留下的上限值 0.8.13 不认，下次升级不会被改）。分别在三种状态下做一遍，每种做完都重启一次服务、再重启一次电脑，配对都还在、不用再输设备码：没有 `HKLM\SOFTWARE\PrivateChat`；有一个空的、默认继承权限的（`reg add HKLM\SOFTWARE\PrivateChat /f`）；修好之前的 0.8.14 自己建的（Agent 子项也是默认权限）。每种都核对 `HKLM\SOFTWARE\PrivateChat`、`InstallState`、`InstallRecovery`、`Agent` 的 SDDL 是不是改成了受保护的那一份（恢复记录普通用户读不到），service.log 里有没有"权限……已经改好"，应用程序事件日志里有"本机的远程上限设成了默认的 3"。
      11a. 给 `HKLM\SOFTWARE\PrivateChat` 加一条 Users 写值（或者把所有者改成普通用户）后：服务照常启动、上线、能远程，事件日志里有一条"读不了注册表里的安装记录……照常运行"，PIN 远程时电脑前的人会被先问；然后运行卸载：卸载删掉重建这一项、卸载完成；删不掉的情况（拒绝 Administrators）卸载说明里给出 `reg delete` 的命令。
      11b. 让新版本起来后马上退出（签一个一启动就出错退出的测试版来升级）：事件日志里有原因和攒下的那几行；换版本的日志里说"启动后几秒就停了"，换回旧版本成功（看 update.log 里没有装不进程序集的错误）。
      12. 对有配对的签名 0.8.13，记录换名、原始 / 临时树文件编号、实际打开的首个配置和原生库目录。分别在刷新记录后、两次改名之间和发布后断电；分别走普通启动和提权重跑。让原目录放不回去应停服、报 10、重开说明原因；原文件放回后报 9。加入被占用的 exe、被拒绝的记录和拒绝服务启动的 ACL。原程序目录权限不安全时，在它被挪开后断电，从临时旧程序启动并验证普通账户能运行助手。试用高于 0.8.13 的签名包，从现场更新时独占配置文件，核对回退、松锁、再次更新和旧版卸载。
      13. 升级失败退回（安装程序报错、提交前中断）：0.8.13 原来没有上限值和事件源的，退回后也没有；0.8.14 上设过的上限退回后还是原值。
      14. 在测试树上核对链接、硬链接、可写记录、移动来的可信所有者目录，以及提前打开的 WRITE_DAC、仅 FILE_READ_ATTRIBUTES 句柄。让标准账户在升级时占用正式名字，记录占到的次数、退出码、旁置路径和再次运行读取的来源；普通目录和外观看似可信的移入目录分别验，不读取链接目标。可选记录损坏仍保留配对。
      15. 让普通用户持续占用旧 ProgramData 名字，覆盖安装和回退各做一次，记录退出码、原目录标识、服务状态、启动类型、服务所有者及权限、留下的目录数。检查服务、工作进程、探测、更新和解压都用固定的 ProgramData 位置。预留未知文件，验证回退可再次运行。核对旧版自动更新换入新程序、回退旧程序和下一次安装。
      16. 普通用户挂起从安装副本启动的进程，再升级、卸载。验证单文件版 WMI 能识别 SYSTEM 工作、探测、更新进程、其他账户的界面进程和刚退出的进程；核对三十秒等待及与旧版自动更新同时开始的情况。保持程序文件或 SCM 删除句柄打开，验证独立还原、退出 10、解除占用后恢复。确认另一个安装程序拿着安装锁时提示稍后重试，普通用户占用旧的全局名字不会阻塞安装。
      17. 正在远程、而且这次远程在锁屏上替人解了锁时用安装程序升级：停服务时照样锁回去（或者留下记录，新版本起来后锁回去），留话还在。
    - **托盘切换（按用户运行 → 系统服务）**
      18. 在 Windows 10 22H2、Windows 11 和启用 Administrator Protection 的机器上，分别用同账户、跨账户提权，从托盘在空闲和远程期间切换。验证显示网址、当前操作者、其他账户；取消或预览过期时原设备仍在线。正式交接后十秒内用原 PIN 重连。
      19. 交接时分别保持 PIN 会话和同意窗口，验证原连接先退、同设备重连、PIN 和名单保留、释放及重注册快捷键、托盘图标和其他登录账户的五秒轮询。中断清理、回执丢失、明确失败、二次启动和重试都核对原账户的令牌及 HKCU 自启。验真实显卡的首次 SYSTEM 探测，远程期间不启动探测。
      20. 在真实桌面，分别用普通权限和完整管理员权限的按用户程序，以及同账户和另一管理员提权。测试本机问话前排队的鼠标和键盘、默认按钮、取消、超时（2 分钟按"否"）、回退、托盘图标和紧急断开键；问话开着时远程的点击、按键、文字都到不了，关掉后马上恢复，按着的键没有卡住。普通权限程序打开管理员预览后运行 web/e2e/agent-switch-desktop.ps1 检查图标和实际断开；服务接手后从控制端解出首帧计时。完整管理员权限加远程会话时不能提供切换。
      21. 托盘问话无人回答时结束或替换远程，检查新会话的键鼠。另一次强制结束工作进程，比较旧进程句柄发出退出信号和新进程首次注入键鼠的时间。
      22. 同编号但服务停止、服务器路径不同、令牌无法解密，以及旧事务回执和改过的本地记录，均须核对发送者的配对及自启。测试提交后杀安装程序、无界面重启、PID 重用、设备登记答复和同意答复还在路上。占用更新事件或原程序时验证原镜像、环境和运行状态。比较 0.8.13 升级、回退、重新配对再升级的实际数据及运行库目录。
      23. 切换后托盘菜单：服务助手里没有「装成系统服务…」，有「锁屏和管理员确认时的远程…」；网页上那台电脑的"装成系统服务"提示消失、出现"系统服务"标签。
    - **卸载**
      24. 运行服务、完成远程和自动更新后从「设置 → 应用」卸载。两层卸载进程不阻塞，不重建日志；查 12 字符解压目录内的 DLL、探测临时文件、Defender 占用和重启删除。正常树应删净；未知文件及不安全程序目录应告知位置；核对原 SAS 值未知时的提示。验设备标记的只读权限、撤销、写入失败、启动刷新与托盘快捷键五秒内重新注册。
      25. 卸载后 `HKLM\SOFTWARE\PrivateChat` 下没有本机上限；事件日志来源 PrivateChatAgent 还在，以前的事件照样显示原文；没删干净的锁屏留话、重新锁屏记录随数据目录一起删掉。自动升级上来、还没修好注册表权限的那种电脑（11 的三种状态）也能卸载干净。
    - **装成服务后的普通远程（基线）**
      26. 跑一次完整远程：GDI、软件编码、声音、剪贴板、快速线路都正常，工作进程日志里是 1 项特权，日志里有 `remote-input` 线程；鼠标、按键、文字、特殊键、长的"输入文字"和以前一样，平常的桌面上没有"键鼠没送进系统"。
      27. 去特权的工作进程能不能：OpenDesktop("Winlogon") 并 EnumDesktopWindows、读 consent.exe 的令牌（OpenProcessToken）、SetThreadDesktop 到 Winlogon 截屏和注入、在 Default 上建只收消息的窗口收原始输入。
      28. 快速切换到另一个本地账户、用远程桌面登录同一个用户时远程结束、控制端看到原因，剪贴板不串到第二个账户；重启后在登录界面上开始的 PIN 远程不结束，登录后照常看、照常用；起工作进程时 WTS 一时问不到登录时间也一样。
    - **别的账户登录（PIN、免同意的远程）**
      29. 分别在登录前、登录第二账户、快速切换、WTS 查询失败、所选会话助手迟到或重启时测试 PIN 和免确认请求。核对会话号、SID、登录时间、完整三十秒、同意 / 拒绝 / 超时；先拒绝再让结束请求断网，重启和补发都不能重开。工作进程停止迟缓时紧急断开和新的同意仍能处理。对全新与已有的 HKLM 项和数据目录比较有效权限；相同本地标记和变量分别交给 Release、Debug 普通用户及 Debug SYSTEM。补验剪贴板延迟呈现。用另一账户分别同意、拒绝、超时和快速切换，确认工作进程只在同意的会话里启动。
      30. 远程进行中换成另一个账户登录（重启后在登录界面上开始的 PIN 远程、第二个账户登录）：问着的时候控制端看不到画面、听不到声音（中继和快速线路各听一次能辨认的测试音，同意前没有声音包，同意后听不到之前积攒的声音）、点不了、锁屏上不能操作、没有 Ctrl+Alt+Del；答"是"以后照常，之前点同意时勾的 UAC 选项不再算；答"否"、不答，远程结束。
    - **UAC：看和操作**
      31a. 点同意并勾了 UAC 的远程、PIN 远程各一次：UAC 提示看得到、点得了，标签是"Windows 安全提示（管理员确认）"；没勾的、本机上限 0 的：盖住，遮罩上说的是没勾 / 本机没打开；工作进程日志里"Winlogon 上最上面的是进程…"那几行说的是 consent.exe（把从上往下的那几个窗口抄下来）。
      31. 两种 UAC 提示（同意型、密码型）出现到控制端看到首帧在 0.5 秒内（GDI）；Winlogon 上第一个看得见的窗口是不是 consent.exe 的；锁屏、解锁、UAC、Ctrl+Alt+Del 大约 0.2 秒内暂停；20 次 / 秒查询时工作进程的 CPU。
      32. 点"是""否"、用"输入文字"打管理员密码、Esc 和 Tab；PromptOnSecureDesktop=0 时 Default 上的 consent.exe 能点；能处理 UAC 的远程能操作任务管理器、提权的命令行，不能的照旧不能（任务管理器、提权的命令行、PromptOnSecureDesktop=0 时的 UAC 提示点不了、打不了字，UAC 提示在的时候别的窗口也不行，没了就好；平常的程序、开始菜单、Alt+Tab 照常）；按着 Ctrl 进 UAC 又回来，键没卡住，换桌面时按着的键能松开，调低、暂停之后键鼠线程回到了 Default。
      33. 快速切换用户：一个用户勾了选项，回答之后、远程开始之前切到另一个用户，远程开始后不能处理 UAC；注销再登录、会话号重用时也一样。
      34. 和服务器断线重连（拔网线）时安全界面暂停、重连后接着来；连着的时候网页上调低档位、故意丢掉推送，15 秒内照样降下来；本机设置调低马上生效；服务卡住时 4 秒后安全界面暂停。
      35. 事件查看器里的记录（远程开始 / 结束、进出 UAC、上限改动）；带换行和百分号的名字只占一条；普通用户不能占住管理管道。核对关闭安全桌面策略时的 consent.exe、显示密码和触摸键盘的可见性。
    - **Ctrl+Alt+Del**
      36. 档位 3 的 PIN：网页上的 Ctrl+Alt+Del 大约 0.2 秒出界面、有画面（不是黑的，帧率不是 0）、工作进程日志里是"输入桌面 Winlogon，不是 UAC（Ctrl+Alt+Del 之类），第 N 段，能看能操作"、点"取消"能点上、标签是"Windows 安全界面（Ctrl+Alt+Del 等）"、能点"取消"、Esc 回来；连按只认两秒一次；SoftwareSASGeneration 设成 0 以后下一次远程没有按钮；切换了第二个用户时被拒；锁着屏（DisableCAD=0）时能用；档位 2、点同意的没有按钮。本机按 Ctrl+Alt+Del 时控制端能看到。
    - **锁屏和重新锁屏**
      37a. 远程在锁屏上操作过以后重启电脑：同一个人登录（或解锁）后看到留话，点了就没；换一个账户登录看不到，原来那个人再登录照样看到。
      37. Win+L 后跟到幕布；空格到密码框；用"输入文字"打密码或 PIN 解锁；结束时服务看到锁回去了；解锁之前在本机动过鼠标、之后没人用：照样锁回去；解锁之后在本机动过：不锁、留话这么说；两段留话都在，各点各的；留话在本机解锁后才弹、服务重启后还在。
      38. 虚拟机上每 5–10 ms 记输入桌面和 WTS 标志：Win+L、Ctrl+Alt+Del 后锁定、UAC 期间锁定、空闲锁定、睡眠唤醒、切换用户、快速解锁时的锁定 / 解锁通知、锁屏标志、服务批帧和工作进程收到"按锁屏算"的先后，按结果定等待时间（变松要等多久）。用第 2 档 PIN 会话逐帧核对中继画面，覆盖 Windows 11 的 Default 幕布、通知和登录框；同时监听暂停期间的声音。服务在锁着屏时重启。
      39. 原始输入：界面进程（用户身份）和工作进程里的只收消息的窗口在平常桌面、幕布、LogonUI 上收不收得到真键盘、鼠标、精确式触摸板；它们的 hDevice 是不是都不是 0，SendInput 的是不是 0；同一用户身份的程序能不能伪造或挡住这些。
      40. UAC 换成锁屏、平常桌面换成幕布的那一下，排着的字和全部松开落在哪（应当一样都不落到新界面上）。
    - **各种打断**
      41. 在停止服务、刷新数据位置、替换程序、SAS / 应用登记、创建服务、配置暂存和替换、发布标记、持久提交、两次回执和回退各阶段中断。只关调用方和杀提权进程分开验。新机、已配对机分别安装和卸载，再重试两次。比较原 exe 哈希、SYSTEM 解密的配对、标记、SCM 状态 / 启动类型 / 命令 / 环境 / 自定义恢复、SAS、应用值、本机上限和事件源。提交前不得连接候选服务器；丢回执、旧标记、服务拒绝、启动失败、同步落盘卡住及看门狗到期要分清。核对新旧托盘、失败后原按用户代理和自启。
      42. 在确认后停服前、停服后、StartServiceW 后分别注销、断电、休眠再开机，核对首次启动及重新运行安装或卸载。第一次启动进程连管道前退出时，零条故障动作应阻止 SCM 立即重启，报 6 并恢复旧动作。检查换账户提权得到的 TEMP、DOTNET_*、CORECLR_* 和第一次原生库解压位置。
      43. 在预留和取配置之间、首次登记 SCM 后、导入进程连管道前、提交后但服务器未接受、服务器已接受但安装进程报错，以及发送方删令牌和删自启之间结束相应进程。核对每次开机和安装重跑的 Pending、配对、归属、故障动作、日志及实际联网进程。试同编号能解密但被撤销的令牌、Access 被拒和断网。恢复后重新配对再运行安装，不能覆盖新配对。另验无界面、标记缺失或损坏、服务停用后再启动、安装程序挂起超过截止时间和更新事件长时间占用。
      44. 断网时完成有效的交接，等三十秒后停止尚未确认的服务。保持当前用户登录，恢复网络，核对自行通过身份验证的进程和数量。
      45. 重新锁屏这一路：网页关掉、断网、工作进程在解锁前后崩掉、SCM 停服务再起、界面进程不在、换了用户、睡眠唤醒、重启电脑时记录和锁屏的结果；LockWorkStation 失败时的断开会话；电脑前的人在界面进程第二次锁屏的时候回来（断开会话之前），看他的会话、记录、留话怎么样；确认锁没锁的时候 WTS 一时问不到再来一遍；解锁之前在本机动过鼠标、然后远程解锁、然后睡眠，对比界面进程和服务的时刻；再让界面进程的回话晚到、跨过解锁；两种都不该算成"解锁之后有人用"。
      46. 故意让一次已经发出的租约、一次平常桌面的批帧回话晚到，跨过到期时刻或者锁定通知，旧的上限不该被重新打开；另外让点同意的 HTTP 应答晚到、跨过一次断线重连。
      47. 负载和睡眠：真的 WTSSessionInfoEx 问不到时走的那条路；只给 2 个核、CPU 占满时发 100 KB 到 1 MB 的"输入文字"，日志里不该有"desktop-watch 已经 … ms 没看"，字也不该少；睡眠唤醒之后不误停、不误结束；调高的优先级够不够（遥测里有没有"太久没看输入桌面"）；声音、画面、键盘一起跑时平常桌面的帧间隔、声音断没断、输入到画面的延迟、`_desktop` 锁拿了多久；WTS 查询慢、服务回话在 1.5–2 秒时也看；记下密码里哪几个字真送进去了（没送进去的网页上有没有说）。
    - **各流程都要看的**
      48. 用不同测试值区分配置串、Access 密钥和设备令牌，查后代命令行、SCM ImagePath、服务环境、应用 / SCM / 安全日志、临时文件、旁置树、当前 WER 策略的崩溃转储及标准账户能否读取。检查原始 CLI 以外没有配置串，配置只有预期密文。
      49. 检查 HKLM 产品父项、Agent（本机上限在这里）、InstallState、InstallRecovery 的所有者及权限。普通账户能读设备编号和事务结果，不能写，也不能读私有恢复记录。新装和委派过权限的服务都要读回所有者及 DACL。验证 Program Files 内的安装锁和事务锁可由 SYSTEM 和提权用户交替创建、释放和在竞争时重试。
    - **真显卡的电脑**
      50. 跑远程：会话诊断仍显示桌面复制和硬件编码，WASAPI 回环能收到系统声音（去特权的工作进程）。
      51. 桌面复制在幕布（Default + 锁着）和 LogonUI 上从 SYSTEM 能不能复制、复制不了时退回 GDI 又回来、只重建桌面复制就能取得新帧还是暂用 GDI 后恢复；中途换显示器以后一直没有画面时退回 GDI；硬件编码器跟着采集线程切桌面（只给指针、连续超时、设备丢失、返回 Default 时 ERROR_BUSY、软件编码器延迟交出黑帧）；换显示器、改分辨率、显卡重置后的黑底不算"有新画面"；工作线程留在 Default 时 GDI 和桌面复制都得不到 Winlogon 图像。
      52. 真 Cloudflare 上 UAC、锁屏的回执延迟（经实际的快速线路量）；快速线路收紧以后对面要重发旧包时发不发。
- **快速线路**（0.8.0 起，服务器配了 Cloudflare Realtime 才有）：画面和声音不经我们的中继，经 Cloudflare Realtime 的 SFU 从被控端到浏览器。
  - 为什么：中继这条路是 被控端 → Cloudflare → 隧道 → 小主机 → 隧道 → Cloudflare → 浏览器，全程 TCP，画面在家里的宽带上来回各跑一遍。快速线路是 被控端 → Cloudflare 最近的节点 → 浏览器，走 UDP（SRTP），丢一个包只重发那一个包，不会把后面的都堵住。
  - 只搬画面和声音。键鼠、剪贴板、显示器、统计、会话的开始结束仍走 `/ws/remote`：只看模式的输入过滤、缺席清理、审计都不用改，切到标准线路也只是把画面切回去。
  - 信令和通话一样：两边都不直接碰 Cloudflare 的接口，SDP 经我们的接口转手（`/api/remote/sessions/{id}/realtime`、`…/publish`、`…/pull`、`…/renegotiate`，见 `RemoteRealtimeService`），App Secret 和 Cloudflare 的会话 ID 不出服务器。Cloudflare 那边的状态只放内存（`RemoteRealtimeStore`），会话结束时关掉。
  - 被控端用 SIPSorcery（纯 C# 的 WebRTC，DTLS / SRTP 用的就是那份 BouncyCastle；许可证是 BSD-3 加一条地域限制）。编码器、画质规划照旧，只是编好的帧不包成 `VideoFrame` 而是拆成 RTP 包（`H264Rtp`，RFC 6184 的单 NAL / FU-A，自己拆是为了自己编序号）交给 `RealtimePublisher`。SFU 转达的 PLI / FIR → 出关键帧；NACK → 库重发留着的包，库不留的从发布器自己留的最近 4096 个里补（0.8.6 起；以前 1024 个，码率上限调高以后 16 Mbps 时只够 0.6 秒）。Cloudflare 不支持 trickle，被控端在收集完成或等待上限到达时，将已有候选随 offer 一并发送（直连最多等 1 秒，仅 TURN 最多等 5 秒）。
  - 版本：SIPSorcery 用的是预发布版 10.0.19-pre。稳定版 10.0.17 接不住 SFU 的反馈（只带 PLI 的 RTCP 包被丢、一个复合包只留一条反馈），中途加入的浏览器一帧都解不出来；等 10.0.18 以后的稳定版出来就换。
  - 接通：控制端发 `SetTransport` → 被控端发布、连上后回 `Transport`（带第几次发布）→ 控制端拉流。控制端在快速线路上出了第一帧就开始每秒发 `ReceiverReport`；被控端收到第一份之前两条线路都发画面（中继上的码率估计照常有确认可用），之后只走快速线路，声音也从这时起改走这边。
  - **线路偏好与建议**。浏览器按目标设备编号保存用户手选的线路（remote.transport.devices）。旧的 remote.transport 仅作没有单独选择时的兜底。快速线路持续高丢包、持续高缓冲或出现多次有证据的卡顿时提示一次，可忽略或手动切到标准线路。后台、权限暂停、静止或重试时不据此提示，不自动改线路。

  - **线路不自动换**（0.8.2 起）：选哪条就只用哪条，默认快速。选了快速线路的控制端从头到尾只解、只画这条线路上的画面和声音——接上之前没有画面，不先拿中继的顶上；中继上这期间来的帧只确认、不解。旧服务器没有下发线路能力时，被控端的第一份 `VideoConfig` 会等问到服务器有没有快速线路再发（`GET …/realtime?ice=false`，只问有没有、不签发 TURN 凭据；最多等 2 秒），所以控制端一开始就知道该等哪条线路。
  - 每次被控端发布限时 20 秒。先用本机和 STUN 候选直连，有 TURN 备用时给 ICE/DTLS 握手 6 秒，否则给 8 秒。仅在握手超时、ICE 检查仍在进行且配置了 TURN 时，下一次重试才只走 TURN，握手限时 8 秒。两次都属于快速线路。
    - 记住直连不通（0.8.20 起，2026-12-05）：弱网上的一台家里电脑（直连 Cloudflare 的 UDP 走不通、往返 500–600 ms）每次接通、每次断了重连都先白等 6 秒直连超时，再只走 TURN 4–5 秒接上，一次要 13 秒左右，控制端 20 秒才出第一帧。现在这次会话里只走 TURN 接通过，之后重连就先只走 TURN（`PublisherIceRetry.Connected`）；第一次接通时服务器看这台电脑最近一次有接通记录的远程（7 天内、最多看 5 次，被控端遥测里的 `publisherAttempts`），直连没接通、只走 TURN 才接通，就在 `RemoteRealtimeInfo.PreferRelay` 里提示先只走 TURN（`RealtimeIceHint`）。先走 TURN 也超时了，再试一次直连；直连接通了就不再先走 TURN。只影响先试哪种，两种都还是快速线路，不换线路。
  - 每次发布由一个 `PublisherOpening` 跟踪。停止时在 `_lineGate` 内摘下当前尝试并记为取消，在锁外触发取消，等发布任务和取消方都用完才释放令牌源。成功交接或失败时，在同一把锁内核对尝试身份、结算记录并通知控制端，旧任务晚到的回调无权改写新线路。
  - 浏览器收集 answer 候选最多等 1.2 秒。只收到 host 时继续等，首个反射或中继候选到达后再留 200 ms，收集完成或收到结束标记时立即发送。连接后随接收统计更新路径和 RTT，优先取 transport 的 `selectedCandidatePairId`，缺失时依次查标为 selected 的候选对、已提名且成功的候选对。遥测只保留两端候选类型。
  - 浏览器从第一次等待时就提供“切到标准线路”。快速线路失败后的自动重试间隔依次为 0.3、2、5、10、15 秒；等待期间可手动立即重试。页面在后台时暂停发起连接，尝试用尽后等待用户操作。画面传输中仍按原有条件检测失联，包括被控端等控制端接入 35 秒、等接收汇报 10 秒，浏览器等首帧（见下）、已有画面后 7 秒无新帧或 4.5 秒无包。
    - 失败原因一直摆到出画面（2026-12-11）：以前自动重试的请求一发出去就把原因撤掉，第一次失败的原因只显示 0.3 秒，弱网上一次握手十几秒，用户只看到一直"正在接"。现在 `LineProblem` 带着最近一次的原因和所处的一步（`phase`）：`waiting` 等着第 N/5 次自动重试、`trying` 自动重试已发出、`manual` 用户点了重试、`stopped` 自动重试用完。原因只在出了第一帧、用户切线路、对方电脑重新连上时清掉；新的失败换成新的原因。"重试"只在 `waiting`（跳过等待）和 `stopped` 时摆出来，正在接时点了没用所以收起；`stopped` 时工具栏不再写"正在接快速线路…"。还不知道对方支不支持快速线路时就失败的（提前发的请求），原因先记着，知道支持后再摆出来。
    - 原因带种类（`LineReasonKind`，RemoteRealtime.ts）：原因文字是中文原文（遥测、诊断照记），页面按种类翻译成界面的语言；服务器 / 对方电脑给的原文在英文界面上换成一句通用的。没有种类的照原文显示。
  - 弱网上第一帧慢（0.8.22 起，2026-12-05）：那台弱网电脑自己连 Cloudflare 已经 2–5 秒接通，但控制端（也在国内，SFU 在国外）拉流后要 12 秒左右才出第一帧，正好超过浏览器等首帧的 10 秒和被控端等确认的 12 秒，一次次在快出画面时被掐掉重来。现在：
    - 浏览器交回 answer 后每 250 ms 看一次接收统计（`FirstFrameWatch`）：一个画面包都没来、或者包停了 3 秒以上，过了 10 秒照旧算接不上；包还在来就接着等，最多 25 秒。被控端等控制端确认改成 35 秒（比浏览器那边加上拉流、交回 answer 的时间还久），控制端真接不上时它自己会先说。
    - 快速线路刚接通、控制端还没确认的这一段，被控端先按不超过 960×600、每帧 24 KB 的预算编（只能按固定码率编的电脑上不超过 400 kbps），不补清晰（`LineStart`）：第一个关键帧二十来个包，比 1080p 最糊的关键帧（六十 KB 上下）少得多，弱网上补包的轮数少。确认之后按原来的大小重建编码器，从关键帧接着发、照常补清晰。两条线路共用一个编码器，这一段中继上也是小画面；好的网络上一两秒就过去了。
    - 浏览器每次拉流记下从开始拉流到交回 answer、ICE 连上、DTLS 握完、收到第一个画面包各用了多久，和到出第一帧（没出就是到失败）为止收到 / 丢了多少画面包、多少字节、要过几次重发和关键帧、解出几帧、到 SFU 的往返，诊断里按每次尝试显示：分得清慢在握手、在第一个包、还是在补包。
  - 补不回来的包：H.264 的一帧缺一个包就解不出来，后面的帧也跟着解不了。丢的包浏览器会向 SFU 要重发，绝大多数 0.1 秒内补到；但真实的 Cloudflare 上每几分钟会有一个它补不出来的包（包到了它那里，被控端收不到任何重发请求），这时 Chromium 固定等满 3 秒才向发送方要关键帧，画面停 3 秒。所以控制端自己盯着接收统计（`StuckWatch`，0.2 秒看一次）：要了 3 次以上重发、0.4 秒（往返慢时是 3 个往返）里既没补到包也没解出新的一帧，或者一秒没解出新的一帧而一直在要重发，就经控制通道发 `RequestKeyFrame`（和中继上解码出错时用的是同一个帧，老版本被控端也认），之后至少隔 1.5 秒才再要。屏幕不动、一大帧还在路上都不算。实测停顿从 3.0–3.1 秒降到 0.8 秒左右。被控端（0.8.3 起）的 `PRIVATECHAT_AGENT_TEST_RTP_LOSE_EVERY=秒数`（只在测试模式下生效）每隔这么久丢一个不补发的包，用来在真实 Cloudflare 上复现；假 SFU 是解出来重新编码的，复现不了。
  - 排查（被控端 0.8.3 起）：`PRIVATECHAT_AGENT_REALTIME=verbose` 时日志里多记控制端每秒的汇报、SFU 的接收报告、收到的重发请求和关键帧请求、发出的关键帧、现在走的是哪一对地址；再加 `PRIVATECHAT_AGENT_REALTIME_FRAMES=1` 逐帧记发了哪些包，`PRIVATECHAT_AGENT_REALTIME_LIBLOG=debug` 把 SIPSorcery 自己的日志也写进来。平时都不开。
  - 接通约 35 秒后断流（原因 2026-11-22 查清，被控端 0.8.5 修掉）：Cloudflare 的 SFU 是 ICE-lite，按**最后收到的 USE-CANDIDATE** 决定走被控端的哪条路（直连那对还是 TURN 中转那对），选定的那条路上什么都收不到时，35–36 秒后把整条连接拆掉（两头都还显示连着，画面和声音同时停，也不再给被控端发接收报告）。SIPSorcery 只在提名时发一次 USE-CANDIDATE、之后的保活检查都不带，而接通那一下直连、中转两对的回话在两个线程上处理、提名不是原子的，中转那对的检查偶尔晚到，Cloudflare 就改认中转那条路，可画面、声音、保活都还走直连。实测（被控端临时加的测试开关，没进仓库）：故意在接通时 / 接通 5 秒后往中转那对补一个 USE-CANDIDATE，12 次全部照线上的样子断，断的时刻和线上那三次对得上（提名后 36.2 秒）；不带 USE-CANDIDATE 的检查不会让它改路；停掉所有 STUN 检查不会断（只要画面在走）；补完再往直连那对发一个 USE-CANDIDATE，一秒内认回直连、不断。修法（`IcePathKeeper`）：接通 1 秒后起每 2.5 秒左右（±0.5 秒）在选定的那对上发一个带 USE-CANDIDATE 的检查（Chrome 对 ICE-lite 的对端本来就每次都带），选错路最多几秒就认回来，远不到 35 秒。
  - 被控端发送 ICE 保活时检查套接字返回值。失败时默认日志和线路遥测记错误码，每条发布线路最多每 30 秒记一次。控制端的 `SilenceWatch` 每 200 ms 查看音视频收包总数，首次采样已有包就开始计时，连续 4.5 秒没有新包判定断流。计数始终为零时不启用这项判断，页面在后台或采样中断的时间也不计入。
  - Cloudflare 会回收 30 秒没有数据的轨道。快速线路在屏幕静止时每 2 秒至少发一帧，没开声音或没有声音时每 2 秒发一个 Opus 静音保活包。声音设备打开或读取失败后按截止时间重试，等待期间声音循环仍按时发送保活。
  - 码率：这条线路上没有逐帧确认，SFU 也不替我们限速。靠控制端每秒汇报的丢包、收到的码率、浏览器里的缓冲深度，加上 SFU 的 RTCP 接收报告（`RealtimeRateController`）：丢包超过一成按比例降，连续两次收到的明显少于发出的就降到收到的九成，连续两次缓冲很深降一成半；没有这些迹象且画面在动时逐步升到档位上限。记账和一帧能花多少与中继共用一套算法（`IRateController`）。比浏览器自己的拥塞控制粗，所以保留手动切到标准线路的开关。
  - 浏览器这边：用一个不挂到页面上的 `<video>` 解码，每出一帧（`requestVideoFrameCallback`）画到和中继共用的那块 canvas 上——布局、键鼠坐标、全屏都不用管画面从哪条线路来；`jitterBufferTarget = 0`。声音用单独的 `<audio>` 放。
  - 开关：工具栏"快速线路 / 标准线路"，默认快速，在本机浏览器按被控电脑分别记忆（`remote.transport.devices`）；只有用户点它（或者点出问题时画面上的"切到标准线路"）才换线路。被控端用环境变量 `PRIVATECHAT_AGENT_REALTIME=off` 可以关掉。
  - 记着的是标准线路时说一声（2026-12-12 加）：线上有人以前切到过标准线路，之后每次远程都从标准线路开始，自己早忘了，快速线路一次也没用上。旧版全局选择作为未设置的电脑的兜底（`savedLine.ts`）。这次从标准线路开始、而且是因为上次的选择时，线路按钮旁边显示"上次选的是标准线路，这次沿用"（`remote-line-remembered`）；在这个页面上自己点过一次线路就不再显示。不替用户改回去。
  - 发起远程时浏览器把打算用的线路告诉服务器（`CreateRemoteSessionRequest.StartLine`，`relay` / `realtime`，别的值 400），服务器不存库，只在当场推给被控端的 `AgentSessionRequest` 里带上，连同 `FastLineAvailable`（服务器配没配 Cloudflare Realtime）。被控端重连后补发的请求里 `StartLine` 是空。从 0.8.23 起，被控端直接使用请求中的能力提示。标准线路先发送第一帧，再在后台准备 ICE 配置。没有能力提示时仍向服务器查询。
  - 测试：`H264RtpTests`、`RealtimeRateControlTests`、`RemoteTests` 里的 Fast_line_*（接口、权限、清理，用 `FakeRealtime`）；`web/e2e/remote.cjs --realtime` 用假 SFU（`fake-sfu.cjs`，Edge）跑完整流程：切过去后的画面 / 声音 / 键鼠、中继上不再有画面帧、故意丢 2% 的包靠重发补上、掐断后不换线路而是自己重新接上、接不上时提示并手动切到标准线路。
  - 没做：键鼠改走 Realtime 的数据通道（SIPSorcery 的数据通道只有可靠有序而且慢）；UDP 弱网的自动化测试（`slow-link.cjs` 只能限 TCP）。
- v3（可选）：WebRTC P2P + Cloudflare TURN，两边在同一个局域网时画面不出家门。

**远程协助遥测**（被控端 0.8.6 起）

0.8.9 在管理员的“设备 → 诊断 → 最近的远程”详情中增加两组数据：

- **连接慢**：控制端记录从发起请求、从打开数据通道到第一帧实际画出的时间。前者包括等待同意；通过链接直接进入会话时，这一项可能缺失。被控端最近 8 次快速线路尝试分别记录取 ICE 配置、收集候选、向 SFU 发布和 ICE/DTLS 握手耗时；浏览器独立记录等被控端就绪、拉流到首帧的耗时。两端使用各自的单调时钟，尝试序号只在本端有效。成功时记录选定的候选类型，包括是否经 TURN。
- **卡顿和掉帧**：结合已上报的发送帧率、捕获及编码耗时、丢包、抖动缓冲和卡顿时长，查看 WebRTC 接收端实际解码帧、丢弃帧、NACK 请求、收到的重传包和每帧解码耗时；标准线路记录前台每秒采样的解码队列深度和等待关键帧而丢弃的帧。浏览器丢弃帧与网络丢包是不同指标。旧报告或浏览器未提供的值显示为缺失，实测的零值保留。新增字段仅含数值和固定类别，不保存原始 SDP、候选地址、凭据或画面。

为什么：家里的电脑上"远程卡、画面停住、糊"以前只能让人发日志来查；桌面复制 + 硬件编码也得先知道每台电脑能做什么——远程只用这里探测验证过的（见"截屏和编码器怎么选"；要支持的：NVIDIA Pascal 起如 GTX 1050 Ti、AMD Polaris 如 RX 580、Ryzen 7840HS / Radeon 780M、Intel 核显，只要 Windows 10 起）。所以被控端和控制端的浏览器自动把必要的数字报到我们自己的服务器上，管理员在设备页的"诊断"里看。记录的格式在 `PrivateChat.Contracts/RemoteTelemetry.cs`，浏览器那份照着手写在 `web/src/features/remote/telemetry.ts`（JSON 是 camelCase、枚举按字符串）。

- 收什么：
  - 这台电脑的硬件和能力（`AgentTelemetrySnapshot`，被控端每次连上服务器后报一次，`PUT /api/remote/agent/telemetry`）：系统名称 / 版本 / 内部版本号 / 版本类型，CPU 型号、核数、线程数、主频，内存；显卡（名字、厂商和设备 Id、驱动版本、显存、是不是软件适配器、接着哪几块显示器）；显示器（分辨率、刷新率、缩放、是不是主显示器、接在哪张卡上）；是不是在远程桌面（RDP）会话里；H.264 编码器（Media Foundation 的软件编码器和各家显卡的硬件编码器：能不能激活、同步 / 异步、接受哪些码率控制方式、能不能按质量编 / 逐帧给 QP / 低延迟、收不收 1080p / 4K，以及在系统内存里的 NV12 上实际编 30 帧 1920×1080：首帧、平均、p90 每帧多少毫秒，编出多少字节；硬件编码器经远程用的 `HardwareH264Encoder` 编，逐帧改质量 / QP 真起作用才算能按质量 / 逐帧 QP）；截屏（每块显示器上桌面复制整条流程——远程用的那个类——能不能用、第一帧多久，以及画面在动时每幅新画面多久（被控端 0.8.7 起：把留着的桌面画面按自动档最大的尺寸连转 20 次 NV12 再读回，取平均和 p90——不靠真等新画面，桌面静止时也量得出来；不用人手动跑什么，诊断里直接看），GDI 按原尺寸截主显示器 / 缩到 1280×720 各一帧多久）；探测时出的问题。
  - 每次远程被控端这边的汇总（`AgentSessionTelemetry`，中途每 60 秒一次、结束时一次，`PUT /api/remote/sessions/{id}/telemetry`）：中继 / 快速线路上各多少秒；用的编码器、是不是按质量编、怎么截屏；每档画质设置、每种编码尺寸各用了多少秒；每秒一个样本的发出帧率、码率、目标码率、采集耗时、编码耗时、CPU、往返时间的统计（样本数、平均、最小、p10 / p50 / p90、最大）；电脑忙不过来、在安全桌面上的秒数；自动档因为网络 / 电脑降级和退回的次数、关键帧请求、停顿、中继发送队列丢掉的帧、`MaxFps` 的次数和最低值；快速线路接通 / 失败的次数和原因；快速线路上控制端每秒回报的丢包、收到的码率、缓冲深度、它解出来的帧率；出的错。
  - 每次远程控制端浏览器这边的汇总（`ViewerSessionTelemetry`，每 60 秒一次，结束 / 关页面时用 `sendBeacon` 再发一次，`POST /api/remote/sessions/{id}/viewer-telemetry`）：浏览器的牌子和版本、系统、屏幕大小和像素比、CPU 线程数；中继 / 快速线路上各多少秒；解出来的帧率；卡住（该有画面、页面在前台，却超过 500 ms 没出新帧）的次数、最长一次、加起来多久；请求关键帧、`MaxFps` 的次数和最低值；快速线路重接的次数和问题；缓冲深度和丢包；出的错。用户觉得卡不卡，要看的是这一份。
  - `agent.desktop` 按普通桌面、安全提示、锁屏、登录界面和未识别桌面分别累计秒数，另报切段次数、暂停原因、未识别原因、抓屏被拒次数和最近一次抓屏问题。`displayWakeAttempts` 计唤醒请求次数，`inputDroppedCount` 计未送达的输入事件。托盘模式只计控制端已连接的时间，权限有限时部分安全界面归入未识别。服务模式按本次会话的桌面监控全程计时。
  - `agent.connection` 记录运行方式（`service` / `user`）、TLS 模式（`system` / `managed`）、会话 WebSocket 重连次数、音频发送秒数，以及控制端首次连上到发出首帧的毫秒数。发布失败时，`publisherAttempts[].failureStage` 标明 `iceConfig`、`gather`、`publish` 或 `handshake`，同一次尝试的 `error` 保存脱敏说明。
  - 补的几项（被控端 0.8.18 起，用户 2026-12-05 要的）：`agent.relayRate`（标准线路降过几次码率、线路空着没降几次）；`agent.connection.wsCloses`（数据通道每次怎么断的：`closed:关闭码` 或 `error:出错种类`）；`viewer.lines`（开始时用的哪条线路、菜单里手动切了几次、在"没接上"的提示上点"用标准线路"几次、快速线路每次出了画面之后撑了多久、中继连接每次断开的关闭码）；`viewer.network`（开始时浏览器 `navigator.connection` 报的类型 / 估计带宽 / 往返，之后变了几次、断网几次；只有 Chromium 系有）。都只是类别和数字，服务器只收认得的形状。诊断里在"连接与声音"和新的"线路与网络"两节显示。
  - 密钥交换（后量子迁移第 0 期，被控端 0.8.18 起）：`agent.connection.kex` 和 `viewer.kex` 是这一端到服务器那条连接协商出的组，取自 Cloudflare 的 `/cdn-cgi/trace` 里的 `kex=`（同一个 HTTP 处理器 / 同一个浏览器发，和别的请求走同一种 TLS），如 `X25519MLKEM768`（后量子混合）、`X25519`（经典）。服务器地址 / 页面是 http 时记 `none`；不经 Cloudflare（trace 回的是网页或 404）、出错、超时记 null。被控端在每次远程开始 5 秒后量一次，不带设备令牌；浏览器每个页面量一次。服务器只收字母、数字、`_`、`-`，最长 40 个。诊断里"连接与声音"一栏显示两端各是后量子、经典还是未加密。
  - `viewer.desktop` 记录实际显示的暂停遮罩次数、累计毫秒数、暂停原因，以及锁屏和安全提示各显示了多少秒。`viewer.relayReconnects` 单独记录中继 WebSocket 重连次数。旧报告缺少这些字段时，诊断显示未上报。
  - 2026-12-12 加的三项：`viewer.visibleSeconds`（页面在前台、连着对方的秒数——`seconds` 连后台也算，解码帧率和卡住只在前台看，拿它当分母才不偏乐观；服务器夹到不超过 `seconds`）、`viewer.pageLoads`（这次远程里这个标签页加载了几次，刷新后接着数时加一：线上有一次远程中途页面被刷新，以前看不出来）、`viewer.quiet`（"对方暂时没响应"出现了几次、最长一次多少毫秒，见下一条）。
  - 同日第二批：`viewer.reloadReasons`（这次远程里页面每次重新加载是因为什么：`update` 点了更新 / `staleChunk` 旧分片自动刷新 / `reauth` 登录过期跳去重新验证 / `other` 不是我们发起的），诊断里显示在“页面加载次数”下面。会话因为一端缺席结束时，服务器记下缺的是哪一端（`remote_sessions.end_missing` = controller / agent / both，`end_absent_ms`；结束原因还是 `disconnected`），诊断里“最近的远程”显示“控制端断开，缺席 31 秒”这样一句——2026-12-12 那次复盘为了分清是谁，翻了两轮 nginx 日志。连接记录里服务器自己记的上线 / 下线行补上了传输方式（`transport` 列：WebSockets / ServerSentEvents / LongPolling；被控端补报的行这一列存的是 TLS 用的哪一套，两种靠 `source` 区分）。
  - "对方暂时没响应"（`RemoteClient` 的 `quiet` 事件，`PEER_QUIET_MS` = 5 秒）：被控端在的时候约每 0.5 秒发一个 Ping、每秒一个 Stats，所以中继上 5 秒没收到它的任何帧，就是它那边的网断了——服务器要等 90 秒才判它掉线，这期间画面只是不动，用户分不清是屏幕没变还是断了（线上有人就在这时把页面关了）。只在这些都成立时算：中继连着、对方在、页面在前台、画面不在快速线路上（快速线路出着画面时有自己的断流判断）；后台回来、中继重连、对方重新连上、换线路都重新给足 5 秒。画面顶上出一条提示"对方电脑暂时没有响应（已 N 秒）。连接还在，恢复后会自动继续。"（`remote-peer-quiet`），不挡操作；暂停、安全桌面、截屏失败、重连中这些遮罩在的时候不摆。**只是提示：不重连、不换线路、不结束会话。**诊断里连接记录的下线原因"N 秒没收到心跳"也从 30 秒改成了 90 秒（`/hubs/agent` 的超时早已放宽到 90 秒，见 `AgentKeepAlive`，文案没跟上）。
  - 两端音频秒数的口径不同。`agent.connection.audioSeconds` 按实际发出的采集音频包时长累加，连续静音约 200 ms 后停发，快速线路的静音保活包不计。`viewer.audioSeconds` 在快速线路累计音频元素实际播放的区间（含静音），在中继线路按已播放完的音频缓冲块累计。
- 不收什么：屏幕内容、键盘输入、剪贴板、窗口标题、文件名、用户名一律不报；浏览器只报牌子和版本（从 `navigator.userAgentData` 或 UA 里取），不报整串 UA（服务器也只留前 64 个字）。数据只在我们自己的服务器上，不发给任何第三方。
  - 新增的抓屏问题和连接失败说明经过 `TelemetryPrivacy` 清理，浏览器在记录失败说明时用相同规则。命中路径、文件名、IPv4 / IPv6、SDP 或 ICE candidate 行时整条替换为「已脱敏」。暂停原因只接受协议枚举，未识别原因只接受预定义描述，自定义输入桌面名统一记为「其他」。DXGI 的抓屏说明去掉设备路径前缀，只保留 `DISPLAYn` 形式的显示器名，其余记为「未知显示器」。
- 被控端（`src/PrivateChat.Agent/Telemetry/`，只在 Windows 上）：
  - 探测在**子进程**里跑：`PrivateChat.Agent.exe --probe-hardware <输出文件>`（`Program.cs` 一开头就处理，不开界面、不占单实例互斥量，做完就退出），显卡驱动崩了、卡死了也带不走被控端。父进程用低优先级（BelowNormal）启动它，并把它放进一个作业对象（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）：被控端被结束任务、崩了，子进程跟着没，不会自己接着跑、和重启后的那次探测抢编码器。60 秒没完就杀掉（快照里记"探测超时"），退出码不是 0 也记一条。子进程每做完一步就把到这一步为止的结果写一次文件，超时、崩溃时前面探到的还在。
  - 什么时候跑：启动后自动更新的第一次检查做完了（已是最新、推迟了、检查失败、没开自动更新都算），而且连上服务器满 30 秒，才开始——免得刚启动就要换新版本时，探测的子进程（和被控端是同一个程序）还在跑。换新版本（`SwapAndRelaunch`）之前、要重启、退出时，先杀掉正在跑的子进程、删掉它的输出文件；启动时也清掉以前的进程留下的 `telemetry-probe-*.json` / `.json.tmp`。只在没有远程的时候跑；跑着的时候有人连进来就杀掉，这次远程结束后再跑。
  - 全是手写的互操作（和 `Video/MediaFoundation.cs` 一个写法），不加 NuGet 包、不用 WMI：系统和 CPU 读注册表（`CurrentVersion`、`CentralProcessor\0`），核数线程数 `GetLogicalProcessorInformationEx`，内存 `GlobalMemoryStatusEx`，远程桌面 `GetSystemMetrics(SM_REMOTESESSION)`；显卡和"显示器接在哪张卡上"走 DXGI（`EnumAdapters1`、`CheckInterfaceSupport` 拿驱动版本、`EnumOutputs`），刷新率 `EnumDisplaySettings`，缩放 `GetDpiForMonitor`；编码器 `MFTEnumEx`（硬件、同步、异步，NV12 → H.264）加上软件编码器，能力用 `ICodecAPI` 问。硬件编码器的测试编码用远程时的 `HardwareH264Encoder`（建在按它自己的事件 `METransformNeedInput` / `METransformHaveOutput` 驱动的异步 MFT 类上）。截屏：每块显示器用远程时的桌面复制那个类按原始尺寸采 10 帧、1280×720 采 10 帧，用完全部释放；GDI 用现成的 `GdiScreenSource` 各截 10 次取平均。远程只用这样验证过的（见"截屏和编码器怎么选"）。
  - 上次探测的结果存在 `<数据目录>/telemetry.json`，带着一个指纹：程序版本、注册表里装着的显卡驱动（名字和版本）、显示器的名字和哪块是主的、是不是远程桌面会话，再加上探测做法的版本，算 SHA-256。故意不含分辨率：全屏游戏改个分辨率不该重新探测（分辨率、刷新率、缩放每次上报前都重新读）。每次要上报时先算一遍指纹（都是便宜的读取），没变就沿用上次的显卡 / 编码器 / 截屏结果，只刷新系统、内存、显示器这些，不再起子进程；探测失败（超时、崩溃）的结果也一样沿用，免得每次连上都去碰一个会卡死的驱动。
  - 0.8.23 起服务从控制台界面进程取显示器拓扑，短暂空列表或 WinDisc 沿用最近真实信息。系统中断探测（0x40010004、0xC000013A）会重新排队，旧缓存中的这两种失败也不复用。普通桌面抓屏被拒时重新枚举已验证的输出，恢复显示仍需通过桌面检查并取得真实画面。
  - 锁着屏时探到的结果不准（桌面复制被拒、GDI 截的是锁屏画面），只算临时的：照报，但不存盘（被控端重启后重来）。有临时结果时每分钟看一次，探测满 10 分钟而且已经解锁就重新探一次，不用等重连。每份临时结果只重探这一次：解了锁桌面复制还是被拒（`E_ACCESSDENIED`），就当作最终结果存下来（带着问题说明），不再每 10 分钟探一遍。
  - 每次连上服务器（和重新探测之后）用 REST 报，**不走 `/hubs/agent`**：SignalR 一条消息默认最多 32 KB，而且 `Report` 会让所有网页重新拉设备列表。老服务器回 404 / 405 时，这次连接里就不再试，也不报错。
  - 会话汇总（`Session/SessionTelemetry.cs`，纯计算，不碰 Windows 接口，测试项目引用 Agent.Core）：`SessionRunner` 每秒喂一个样本（就是发 `Stats` 的那一处），关键帧请求、停顿、换线路、改 `MaxFps`、自动档降级 / 退回、编码 / 截屏出错这些在发生的地方记次数。样本最多留 2 小时，再多就抽稀。每 60 秒上报一次。0.8.23 起结束汇总先在本地写入脱敏队列，最多 32 份、512 KiB，保留 24 小时。托盘或服务只向原站点、原设备登记补报，收尾、上线与重连时检查，在线时每分钟重试。写盘预算 3 秒。队列不含凭据，驱动名和自由文本转换为固定分类。
- 控制端（`web/src/features/remote/viewerTelemetry.ts`，纯模块，有单元测试）：每秒喂一次 `RemoteClient` / `RemoteView` 本来就知道的东西（解出来的帧率、每帧画出来的时间用来判断卡住、发出的关键帧请求、`FrameRateGovernor` 的 `MaxFps`、现在的线路、快速线路重接和问题、`RemoteRealtime` 从 getStats 拿的缓冲和丢包），每 60 秒发一次；结束和 `pagehide` 时用 `navigator.sendBeacon` 发一个 JSON Blob（发不出去就 `fetch(…, { keepalive: true })`）。同源请求，带的就是平常的 Cookie / Access 登录。
  - 卡住怎么算：相邻两帧隔了 500 ms 以上，而且这段时间本来该有新帧，才算一次——要么按被控端那边记的帧时间，这一帧是晚到的（这边多等了 250 ms 以上：网络堵、解码跟不上），要么这期间这个控制端不得不请求关键帧（丢了帧、解码出错、卡在补不回来的包上）。对方屏幕不动时本来就没有新帧（中继上一帧不发，快速线路上 2 秒一个保活帧），这样的空档不算；页面在后台、断线、换线路时也不看。卡了多久从"可能开始卡"的时候算，不从上一帧算：晚到的不算上一帧之后对方停着的那段，请求过关键帧的最早从第一次请求之前 1 秒算起（`StuckWatch` 最少等 1 秒才去要）——不然屏幕静止一分钟后，动起来的第一帧稍晚一点就会算成卡了一分钟。
  - `final`：会话真的结束了（`Ended`、离开远程页时结束会话、换到另一次远程）才发 `final: true`。刷新、关标签页（`pagehide`）时会话还没结束，发的是中途汇总（`final: false`，照样用 sendBeacon，内容和上次一样也发）；刷新回来的页面从 sessionStorage 里接着上次的累计数往下数。 同页面组件重建和重新接手时沿用本地累计，接手空档不计时。发起点击的时间仅本次导航可用，超过 120 秒作废。
- 服务器（`RemoteTelemetryService`、`TelemetrySanitizer`、`RemoteTelemetryControllers.cs`）：
  - 谁能写：硬件只能是被控端自己（设备令牌，人来报 403）。会话里被控端那列只能是这次被控的那台电脑，控制端那列只能是这次发起远程的人（浏览器登录；设备令牌 403）；别人一律当作没有这个会话（404，和中继、快速线路一样）。会话进行中、开始过而且结束不到 24 小时都收——被控端的结束汇总总在会话结束之后才到；等同意中、没开始就结束了（拒绝、超时）、结束超过 24 小时的回 409，被控端把 404 / 409 都当作"这次不收了"。都是按设备 / 按会话覆盖（`INSERT … ON CONFLICT DO UPDATE`），重发、重试不会多出行；控制端保留累计时长最长的报告，相同时允许结束汇总补齐。不同窗口的时长不相加。被控端已有结束报告后只接受画面秒数更多的中途报告。数据库在同一条写入语句内判断，忽略旧报告时也返回 204。
  - 请求体自己读：要是 JSON（415，跨站的表单发不了 JSON，所以 sendBeacon 那份也不怕被别的网站伪造），上限 64 KiB（65,536 字节，超出回 413），分块传或没有 Content-Length 也逐字节计数，JSON 无效回 400。`SessionTelemetryTests` 用填满列表的被控端汇总验证序列化后小于 60 KiB，给接口上限预留至少 4 KiB。缺了的字段不报错、补空值：遥测出了毛病不该让被控端、网页出错。进库之前清理一遍（管理员看到的就是清理完的）：字符串去掉控制字符（jsonb 不收 `\u0000`）和落单的半个代理项、截短（说明 300 字、名字 200 字、版本 32 字、浏览器和系统 64 字），列表一般最多 32 项、问题 / 出错 / 线路问题 20 条，数字不是有限值的当 0、不小于 0，尺寸、帧率、像素比这些夹到范围内；统计的样本数为 0 时其余都是 0；不认识的画质档位当自动。
  - 谁能看：只有管理员。`GET /api/telemetry/devices/{id}?limit=20`（1–100）给这台电脑最近一次的硬件快照和收到的时间，加上最近 limit 次有遥测的远程（新的在前，带开始 / 结束时间、结束原因、模式、谁控制的、两边的汇总，哪边没报过就是空）。`/api/telemetry` 不在设备令牌能用的路径里（认证这一步就 401）；设备令牌带着主人的角色，管理员自己那台电脑上的令牌也过得了管理员策略，所以接口里再拦一道设备。
  - 留多久：每次远程那一行，最后一次更新 90 天后删掉（`RemoteTelemetryRetentionWorker`，每小时一次）；硬件那一行跟着设备行。`remote_sessions` 里的审计记录不受影响，照旧一直留着。
  - 连接记录（2026-12-05 加，`DeviceConnectionLogService`，表 `device_connection_events`）：弱网时被控端连不上 / 掉线的经过，不再只靠容器日志。两种来源：被控端（0.8.20 起）把攒在本地的记录连上后补报（`AgentConnectionLogReport`，`PUT /api/remote/agent/connection-log`，只认设备令牌，一次最多 200 条，多了只留最新的 200 条；Kind / Outcome / Stage / Error 不在合同列的范围里的整条丢掉，At 在 30 天前或晚于服务器 1 天以上的丢掉，Code 不合格式当空，数字夹到范围内；回应丢了重报的不重复存；At 用被控电脑自己的时钟）；服务器自己在 `/hubs/agent` 上记（旧版被控端也有）：每次连上一条 `online`（`ok`），每次断开一条 `offline`，原因 `closed`（没有异常）/ `replaced`（被同一台设备的新连接顶掉）/ `timeout`（`ClientTimeoutInterval` 到了，SignalR 给的是 `OperationCanceledException`）/ `error`，Code 是异常类型名，DurationMs 是这个连接连了多久。注意 TCP 被重置、WebSocket 没走完关闭握手、WebSocket 层 Ping 超时，SignalR 的传输层都吞掉了，记出来也是 `closed`。记不下来只写警告，不影响 hub。每台设备只留最新 1000 条、不超过 30 天（补报后删一次，服务器记的每台设备最多 5 分钟删一次，每小时再删一遍所有设备 30 天前的），跟着设备行删。管理员看：`GET /api/telemetry/devices/{id}/connections?limit=200`（1–1000，新的在前）。
- 诊断（`DevicesPage.vue`）：只有管理员、只在装了 Agent 的电脑上，卡片的"更多"菜单里有"诊断"，打开一个对话框分三块。这台电脑：系统、CPU、内存、显卡和驱动、显示器、是不是远程桌面会话、探测时间和问题。编码和截屏：每个编码器一行（软件 / 硬件、厂商、能不能按质量 / 逐帧 QP / 1080p / 4K、测试编码每帧多少毫秒或者出的错），每块显示器桌面复制能不能用、GDI 截一帧多久。最近的远程（新的在前）：时间、多久、谁控制的、线路、画质设置、编出来的尺寸、发出 / 看到的帧率 p50 / p10、卡住次数和最长一次、采集 / 编码毫秒 p50 / p90、电脑忙的秒数、往返、丢包、自动档降级、出的错，展开看全部字段。"复制原始数据"把 JSON 放到剪贴板，贴过来就能分析。360 px 宽的手机上也能用（只有表格自己横向滚动）。
- 关掉：被控端设环境变量 `PRIVATECHAT_AGENT_TELEMETRY=off`，不探测、什么都不报（启动时日志里记一行）。控制端浏览器那份不受这个开关影响（网页不知道被控端设了什么）。
- 测试：`RemoteTelemetryTests`（谁能报——包括 Bob 控制自己的电脑时，管理员和管理员电脑上的设备令牌都写不进去、24 小时的窗口、重发不多出行、结束汇总不被晚到的中途汇总盖掉而秒数更多的照收、413 / 415 / 400 和清理、只有管理员能看、管理员电脑上的设备令牌也不能看、90 天清理、吊销后 401；要 PostgreSQL）、`TelemetrySanitizerTests`（清理和请求体的读法，纯计算）、`SessionTelemetryTests`（百分位、线路秒数、设置 / 尺寸记账、计数、抽稀、Final）、`viewerTelemetry` 的单元测试；`web/e2e/remote.cjs` 在主控制会话结束后用管理员打开测试电脑的诊断：硬件里有 CPU 名字和至少一张显卡，编码器里有带测试结果的软件编码器，最近的远程里有这次会话、两边的数据都在（发出帧率、看到的帧率都大于 0），普通成员看不到"诊断"按钮。

**安全**

- 仅 Admin / Member 可控，Child 不可；设备主人（或管理员）维护白名单与 PIN；每次会话审计（谁、何时、多久、流量、结束原因），网页"设备"页可查。
- 默认每次都要电脑前的人点同意；无人值守 PIN 要主人主动设置。
- 免同意名单（"谁可以不经同意直接连接"）：主人或管理员在电脑设置里按人勾选，默认为空；只能勾主人自己或远程名单里的成年成员，被移出远程名单的同时也移出这里。名单里的人点"查看 / 控制"就直接开始，不弹窗、不输 PIN。代价是少了连接时的第二道验证：谁拿到那个人已登录的设备，谁就能直接控制这台电脑，所以只该勾少数信得过的人。不变的是：被控端的红条、托盘变红、随时可断开，主人网页上的提醒，以及每次会话的审计（记录里标明"免同意"或"PIN"）；设备卡片上对主人和管理员写明"免同意：谁谁"。
- 设备令牌可在网页一键吊销，且只能用于远程接口；中继只接受已同意会话的控制人与目标设备。Agent 本地配置里的设备令牌和 Access 密钥只存 DPAPI 加密后的值（明文属性不序列化）。
- 远程协助遥测（见上面）只有数字、硬件和驱动型号、出错的说明，不含屏幕内容、键盘、剪贴板、窗口标题、文件名；只有管理员能看（设备令牌不行，管理员自己电脑上的也不行）；每次远程的那份 90 天后删掉；被控端可以用 `PRIVATECHAT_AGENT_TELEMETRY=off` 关掉。

**RustDesk 兜底**：`docker compose --profile rustdesk up -d` 启动 hbbs / hbbr；网页"设备"页可记录成员的 RustDesk ID，一键复制或深链 `rustdesk://`。

### 4.9 认证、授权与安全

**两道门**

1. **Cloudflare Access（外门）**：在 Zero Trust 里给 `chat.example.com` 建一个 Access 应用，策略 = 允许家庭成员邮箱列表，登录方式用一次性邮箱验证码（One-time PIN），有条件再加 Google / GitHub 等。会话时长设为最长的 30 天，家人一个月只需验证一次。非家庭成员连应用的登录页都看不到。
2. **应用身份（内门）**：Access 放行的每个请求都带 `Cf-Access-Jwt-Assertion` 头。api 用 Access 的 JWKS（`https://<team>.cloudflareaccess.com/cdn-cgi/access/certs`）校验签名、`aud`（应用的 AUD Tag）和过期时间，取出邮箱；邮箱在成员表里则直接登录，在 `invites` 表里则自动建号，`ADMIN_EMAIL` 对应的邮箱自动成为 Admin。应用不存密码、不做登录页，SignalR、tus、媒体标签全部靠同源 Cookie（`CF_Authorization`）通过门禁。
   - 公钥怎么拿（2026-12-12 改，`JwksAccessKeyProvider` + `AccessKeyRefreshWorker`）：以前缓存 1 小时、到期后在请求里同步去拉，线上有一次拉了 19.7 秒，那次重新验证跟着等了 19.8 秒。现在启动就预热（失败按 5 / 15 / 60 秒退避）、后台每 30 分钟刷新，请求路径上基本不碰网络：公钥不到 30 分钟直接用；30 分钟到 24 小时之间照用旧的，同时在后台刷新（同一时刻只有一个）；超过 24 小时或者手里没有，才同步拉，拉不到就按校验失败处理，不放行。拉取 8 秒超时；拉回来是空的、解析不了都算失败，旧公钥留着。令牌的 `kid` 不在手里的公钥里（Cloudflare 换了钥匙）时强制刷新一次再验，60 秒最多一次——过期、受众不对、签名不对都不触发，伪造的令牌不能借此让服务器不停往外发请求。刷新失败后 5 秒（同步）/ 30 秒（后台）内请求路径不再自己发起拉取。
   - 过了外门但内门不认的邮箱（Access 策略比成员名单宽、还没邀请、已被停用）：api 回 401，正文带 `code: access_not_member` 和邮箱，前端显示"这个邮箱还不是家庭成员"说明页（再试一次 / 换一个邮箱登录），**不**显示局域网用的密码登录页。令牌本身校验不过则是 `code: access_invalid`。
   - 带 Access 头的请求一律按 Access 身份认，密码登录接口在这条路上直接拒绝（403），不给公网留一个试密码的口子。

**Agent 与非浏览器客户端**

- Access 里创建一个服务令牌（Service Token），并在同一个 Access 应用上加一条 Service Auth 策略。Agent 每个请求带 `CF-Access-Client-Id` / `CF-Access-Client-Secret` 两个头，令牌在安装向导里与设备码一起填入。
- 过了 Access 之后，Agent 再用应用自己的设备令牌认证（Bearer），服务端据此知道"这是爸爸的电脑"。两层都可独立吊销。

**局域网直连备用模式**

- Cloudflare 故障或家里断外网时，可通过 `http://服务器IP:8080` 直连 nginx。此时没有 Access 头，api 回退到应用内密码登录：管理员密码由 `.env` 的 `ADMIN_PASSWORD` 在启动时引导写入，成员密码由管理员在设置页设置。纯 HTTP 下 PWA、推送、摄像头这些"安全上下文"功能不可用，只保证能收发消息和看文件。
- nginx 的 8080 监听会清空 `Cf-Access-Jwt-Assertion` 头；api 侧无论如何都校验 JWT 签名与 `aud`，局域网里伪造不了身份。

**角色与防护**

- 角色：Admin（家长：成员管理、存储、远程策略）、Member、Child（不可远程、不可发外链、可见范围受限）。
- 成员管理在"家庭"页：管理员邀请邮箱（同一邮箱再邀请是续期 / 改角色，不重复）、撤销没用过的邀请、改名字和角色、停用 / 恢复成员。自己的角色和停用不能自己改，保证至少有一个管理员。
- 停用和改角色立即生效，不等重新登录：三种认证方式每个请求都以库里的成员状态为准（Access 按邮箱查、设备令牌按设备查、局域网 Cookie 每次请求核对并在角色变化时换发）；同时掐断该成员已建立的 SignalR 连接，页面重连时拿到新角色或被退回登录页 / "不是家庭成员"页。
- 分享链接 `/s/{token}` 默认只对家庭成员有效。若要分享给家庭外的人，在 Access 里为 `chat.example.com/s` 单独建一个 Bypass 应用，由 ≥128 bit 的随机 token + 可选密码 + 过期时间兜底。
- 其余：CSP、`X-Frame-Options`、上传 MIME 嗅探校验、文件路径只用 id 不用原名；WAF、速率限制、Bot 过滤由 Cloudflare 边缘托管，api 读 `CF-Connecting-IP` 作为真实来源 IP。
- 磁盘加密交给宿主（BitLocker / LUKS），备份用 restic 加密。

### 4.10 通知

- 站内通知表 + SignalR 即时推送；离线 Web Push；每会话免打扰；夜间勿扰按用户时区。
- iOS 只有"添加到主屏幕"的 PWA 才能收推送（16.4+），首次使用时引导。

### 4.11 搜索

- 一个接口 `GET /api/search?q=&type=All|Messages|Files|Moments&cursor=&limit=`，搜四类：聊天消息（文字正文、附件文件名）、网盘文件 / 文件夹名、动态正文与评论、相册名；家人按名字在前端名单里过滤。
- 可见性与各模块完全一致：我所在会话里没撤回的消息（通话记录这类服务端生成的消息不算）；我的个人空间、家庭空间、共享给我的节点及其子孙（共享没过期、不在回收站）；家人可见的动态和我自己的私密动态，评论跟着它所在的动态走（删动态不会标删评论，所以要连上动态判断）；相册全家共享。
- 匹配：按空白（含全角空格）和控制字符分词（不做 Unicode 规范化，和库里存的原样对得上），每个词都要出现，不区分大小写，`% _ \` 按字面。SQL 是 `ILIKE 最长的词 AND ILIKE ALL (全部词)`，前一个条件能用上 `pg_trgm` GIN 索引（部分索引的条件与查询一致；附件文件名是 `(meta ->> 'name')` 表达式索引）。三个字以上的词走索引，一两个字（中文常见）退化为扫描，家庭规模（十万条消息量级）仍然够快。数据库区域设置是 en_US.utf8，中文字符会被切成三元组。
- 结果新的在前（网盘按创建时间：改名、移动会改修改时间，用它翻页会漏项），每类各自按 (时间, Id) 游标翻页；相册不翻页，"全部"给 5 个、"时光"给 50 个并告诉前端还有没有更多；"全部"每类给 5 条，"查看全部"再按类型翻页。服务端给命中附近的一段摘要（前后约 30 字），前端用 `<mark>` 高亮（不用 v-html）。
- 入口：消息页的搜索框（按会话名过滤的同时给出"在聊天、文件、动态里搜索"）、桌面左栏的搜索图标；地址里的 q / type 就是状态，刷新、返回都还在。
- 点结果：消息跳到聊天里那一条（`/messages/{id}?seq=N`），滚过去闪一下。离已加载的最早一条 400 条以内就往前翻页；更远就直接取它附近一段（前后各约 25 条）。会话里的 seq 是连续的，相邻两条不连号就是空档，列表里在那儿显示"加载中间的消息"，点一下从较早那一侧接着往后取 200 条（`afterSeq`），往下读不会断（登录同步只拿最近 500 条、离线期间漏掉的也一样补）。没找到时区分"已经没有了"和"网络不通"；图片 / 视频直接预览，文件可以打开所在文件夹（直接共享给我的那一项看不到上一级）；评论跳到动态并闪那条评论（`?comment=`）。
- 离线时只在这台设备保存过的聊天记录里搜（打开过的会话、登录后同步下来的、实时收到的），页面上会说明。
- 以后要模糊匹配 / 相关度排序，再上 Meilisearch（compose profile）。

### 4.12 后台任务

- `jobs` 表 + HostedService 轮询（`FOR UPDATE SKIP LOCKED`）。任务类型：缩略图、转码、语音转码、推送、GC、那年今天预计算。
- 失败重试 3 次指数退避，重启不丢；并发度 2（ffmpeg 吃 CPU），大转码低优先级。
- 定时维护不走 jobs 表，各自一个 `BackgroundService` + `PeriodicTimer`，例如：远程会话每 5 秒（等同意超时、一端断开超过 30 秒的结束）；存储每小时（回收站 30 天、垃圾回收）；远程协助遥测每小时（`RemoteTelemetryRetentionWorker`，最后一次更新在 90 天前的每次远程汇总删掉，硬件快照跟着设备不删）。每小时的那几个启动 2 分钟后才第一次跑，别和迁移抢。

### 4.13 可观测性

- Serilog 输出 stdout（`docker logs`）；`/healthz` 检查数据库、磁盘剩余空间、Cloudflare Realtime API 可达。
- 日志另写一份到数据卷（2026-12-12 加）：控制台日志在重建容器（每次部署）后就没了，复盘常常正好要看部署前的。配了 `App:LogDir`（compose 里是 `/data/logs`）就按天滚动写文件，留 14 天，单个到 50 MB 换新的；没配（测试、本机）不写。
- 聊天连接（`/hubs/chat`）连上 / 断开各记一行日志：用户 Id 前 8 位、传输方式、连了多久、异常类型名。只进日志。
- 转码和缩略图：`derived_blobs.meta` 里成功时多记 `waitMs`（排队多久）、`ms`（处理多久）；失败时多记 `stage`（probe / thumb / poster / transcode / audio）、`kind`（timeout / exit / missing / decode / io / other）、`exitCode`。不记 ffmpeg 的输出、路径、文件名。以前失败一律是同一个 `FfmpegException`，也没有耗时。
- 页面事件（`client_events` 表，2026-12-12 加）：网页上出了事以前没有任何记录。浏览器把固定代码攒在 localStorage 里（`web/src/telemetry/clientEvents.ts`），启动 5 秒后、每 10 分钟、关页面时报给 `POST /api/telemetry/client-events`（JSON、最多 8 KiB / 50 条；登录的人都能报，设备令牌不行），服务器按“用户 + 日期 + 网页构建时刻 + 浏览器 + 代码”计数，留 30 天，每人每天最多 200 种代码。第一版只收四类：`js-error:<错误类名>[@<我们自己打包的文件名>:<行>:<列>]`、`unhandled-rejection:<类名>`（`errorHandlers.ts`：Vue 的 errorHandler、window 的 error / unhandledrejection；**不收报错正文、页面地址、完整堆栈**）、`call-prejoin:<原因>`（进通话之前就失败：拿不到麦克风的原因，或 join 的 HTTP 状态——这时还没有参与者行，通话遥测记不到）、`pwa:<动作>`（点了更新但正忙被挡 / 开始更新 / 旧分片自动刷新 / 刚刷过不再刷 / 旧分片但正忙）。不认得的代码整条丢掉。管理员看：`GET /api/telemetry/client-events?days=30`（JSON；界面以后再说）。
- 管理页展示存储用量、任务队列、在线设备；OpenTelemetry + Prometheus 可选。
- 远程协助：被控端和控制端浏览器的遥测汇总到服务器（4.8"远程协助遥测"），管理员在设备页的"诊断"里看每台电脑的硬件、编码 / 截屏能力和最近几次远程两边的帧率、卡顿、耗时、出错，不用再让家人发日志。

---

## 5. 前端设计

### 5.1 工程

Vite 7 + Vue 3.5 + TypeScript 5 + Pinia + Vue Router + VueUse + Element Plus（unplugin-vue-components 按需自动导入）+ Tailwind CSS 4 + vue-i18n（zh-CN 默认）。
`openapi-typescript` 从 `/openapi/v1.json` 生成类型，`openapi-fetch` 调用；`@microsoft/signalr`、`tus-js-client`、`dexie`、`photoswipe`；通话直接用浏览器原生 `RTCPeerConnection`，不引入第三方 SDK；vitest 单测，playwright 端到端；eslint + prettier；vite-plugin-pwa。

### 5.2 目录

```
web/src/
├─ api/            openapi-fetch 客户端与生成的类型
├─ realtime/       SignalR 连接管理（单例、重连、Sync）
├─ stores/         session, family, conversations, messages, calls, drive, moments, devices, ui
├─ db/             Dexie：messages、conversations、blob 元数据缓存
├─ features/
│  ├─ chat/        ConversationList、MessageList（虚拟滚动）、Composer、MessageBubble/*、VoiceRecorder
│  ├─ calls/       RealtimeSession（RTCPeerConnection 封装）、CallPage、IncomingCallDialog、ParticipantGrid、Controls、ScreenShare
│  ├─ drive/       Explorer、Uploader（tus）、Previewer、ShareDialog、Gallery
│  ├─ moments/     Feed、PostComposer、PostCard、OnThisDay、Albums
│  ├─ remote/      DeviceList、RemoteViewer（canvas + WebCodecs）、InputCapture
│  ├─ family/      Members、Invites、Roles
│  └─ settings/    Profile、Notifications、ElderMode、Devices
├─ layouts/        DesktopLayout（三栏）、MobileLayout（底部 Tab）
├─ components/     Avatar、MediaViewer、FileIcon、EmojiPicker 等通用组件
└─ router/
```

### 5.3 关键机制

- **消息列表**：以 seq 为 key 的虚拟滚动；先从 IndexedDB 渲染再增量同步，冷启动秒开。
- **发送**：乐观插入（pending 状态）→ 服务端回执替换；失败可重发。
- **媒体**：缩略图懒加载，点开 PhotoSwipe；视频默认播 `play-720p`，长按下载原件。
- **上传**：tus 队列，可暂停、断网自动续传，进度显示在消息气泡里。
- **语音**：MediaRecorder + 波形；移动端按住说话，桌面点按录制。
- **通话**：`RealtimeSession` 封装一对 `RTCPeerConnection`（发布 / 订阅各一条，各自串行队列），信令都经 api 转发给 Cloudflare；`calls` store 维护进行中的通话、来电、当前通话的参与者与轨道，并负责采集、心跳、断线重连；来电全局弹窗（`CallHost` 挂在应用根上，任何页面都能接），通话界面可最小化为能拖动的浮窗（带一小块画面）；铃声用 Web Audio 现合成。从来电通知进入有两条路：页面开着时 Service Worker 用 `postMessage` 把动作转给页面，没开时带 `?call=…&action=answer` 打开。
- **远程**：`RemoteViewer` 把 NAL 喂进 `VideoDecoder`，`requestAnimationFrame` 画到 canvas；键盘捕获时阻止浏览器快捷键；可选指针锁定。
- **离线**：Service Worker 预缓存应用壳（含全部路由分片），缩略图运行时缓存优先；上次确认的身份存本地，断网冷启动直接进应用，会话列表与消息读 IndexedDB。发出的消息先写 IndexedDB 发件箱再显示，连上后按入队顺序补发（服务器按 clientMessageId 幂等），≤ 50 MB 的附件原文件一并保存以便刷新后续传；连接断开时先探测 `/api/auth/me` 区分"离线 / 服务器不可达 / 登录态丢失"再决定重试还是重新验证。
- **会话过期**：Cloudflare Access 的 Cookie 到期后，请求会被 302 到 Cloudflare 登录页。API 客户端不跟随重定向，看到 opaqueredirect 即判定过期，整页导航到 `/api/auth/reauth?returnUrl=…`：页面本身由 Service Worker 从缓存返回、整页刷新到不了 Cloudflare 边缘，只有 `/api` 路径绕过 Service Worker，Access 才有机会拦下去登录，登录后跳回原页面。
- **更新**：Service Worker 用 prompt 模式，新版本下载后提示"立即更新"，不在录音、上传途中自动刷新。
  - 正忙时不露提示（2026-12-12 加，`web/src/pwa/busy.ts`）：提示条的层级比通话、远程界面都高，线上有人在通话中点了它，整页刷新把通话挂断了。"忙"= 在通话里（含呼出、来电在响、正在加入）、开着某次还没结束的远程（`/remote/:id`）、正在录音、有没传完的上传（网盘队列、聊天附件、朋友圈 / 相册——后两种靠 `upload/index.ts` 里的全局计数 `uploadsActive`）。忙的时候提示条藏着，忙完自己再出来；`applyUpdate` 里再挡一次（点下去和来电可能只差一瞬），等新 Service Worker 接管的那一小会儿里忙起来了也不刷新。判断和 Service Worker 注册分开放（`updateFlow.ts`），能单独测。
  - 旧页面打不开新分片（`staleChunk.ts`）：别的窗口已经切到新版本、或者服务器换了版本之后，还开着的旧页面再进懒加载的页面会失败（Vite 的 `vite:preloadError` 和路由的 `onError` 两个出口）。不忙就整页刷新一次（带上要去的地址，有等待中的新 Service Worker 先让它接管）；正忙就只提示一句"忙完后自动更新"，忙完 3 秒后再刷（挂断时的 leave 请求要先发完）。同一个标签页 2 分钟内只自动刷一次（`sessionStorage` 记时间；存不了就当刚刷过），再打不开就亮出更新提示让用户自己点——不是旧页面的问题（服务器缺文件、Access 过期）时不会来回刷。
  - 刷新 / 跳走的原因（`navigationReason.ts`，2026-12-12 加）：我们自己整页刷新或跳走的三个出口（点更新、旧分片自动刷新、登录过期跳去重新验证）在走之前记下原因——正要卸载的页面读它填通话的离开方式，刷新回来的页面（sessionStorage，2 分钟内有效）读它填远程协助的 `reloadReasons`。以前遥测里只有“页面卸载了”“页面加载了两次”，分不清是用户关的还是我们刷的。已知问题：登录过期时 `reauthenticate()` 不看是否在通话中就跳走；现在先只记原因（`reauth`），看它实际发生多少次再定怎么改（光是不跳只能多撑约 35 秒，之后心跳被 Access 拦住、服务器按掉线清理；要真解决得在新窗口里重新验证）。
- **退出 / 换人**：退出登录时退订本机推送并清空 IndexedDB、缩略图缓存与续传指纹；检测到另一个账号登录同一浏览器时同样先清空。

### 5.4 信息架构

- 桌面（≥1024 px）三栏：左侧 72 px 图标栏（消息 / 通话 / 网盘 / 时光 / 设备 / 设置），中栏 320 px 列表，右栏内容。
- 手机：底部 5 个 Tab：消息、通话、网盘、时光、我的。设备与远程控制放在"我的"里。
- 长辈模式：底部只剩 消息 / 通话 / 时光 三项。

### 5.5 线框图

**消息（桌面）**

```
┌────┬────────────────────┬───────────────────────────────────────────────┐
│ 🏠 │ 🔍 搜索消息 / 文件  │  全家群 · 6 人                   📞  🎥  👥  ⋯ │
│    ├────────────────────┼───────────────────────────────────────────────┤
│ 💬 │ ● 全家群     12:30 │                ── 今天 ──                     │
│ 📞 │   妈：晚上吃饺子    │ (妈) 晚上回来吃饺子🥟                   12:28 │
│ 📁 │ ○ 爸         昨天  │ (爸) 好  👍2                            12:29 │
│ 🖼 │   [图片]           │                     收到，6 点到 ✓✓ 12:30 (我) │
│ 💻 │ ○ 妹妹       周一  │ (妹妹) ┌──────────┐                           │
│    │   [语音 0:12]      │        │  缩略图   │ IMG_2031.heic             │
│    │ ○ 客厅(会议室) 常驻 │        └──────────┘                           │
│    │                    │ (系统) 爸 发起了视频通话 · 12:03 · 未接听       │
│ ⚙️ │                    ├───────────────────────────────────────────────┤
│ 👤 │ ＋ 新建群聊         │ 😊  📎  🎤  │ 输入消息…                │ 发送 │
└────┴────────────────────┴───────────────────────────────────────────────┘
```

**通话 / 会议**

```
┌───────────────────────────────────────────────────────────────┐
│ 客厅 · 4 人 · 00:12:35                              ⛶  💬  ⋯  │
│ ┌───────────────┐ ┌───────────────┐ ┌───────────────┐          │
│ │     爸        │ │     妈 🔇     │ │  妹妹（屏幕）  │          │
│ │  [视频画面]    │ │  [视频画面]    │ │  [共享画面]    │          │
│ └───────────────┘ └───────────────┘ └───────────────┘          │
│                    ┌───────────────┐                           │
│                    │  我（预览）    │                           │
│                    └───────────────┘                           │
│      🎤 静音   📷 摄像头   🖥 共享屏幕   💬 聊天   📞 挂断         │
└───────────────────────────────────────────────────────────────┘
```

**有人共享屏幕时**（宽的窗口：画面用满高度，人像在右边一列；窄的窗口：画面在上、用满宽度，人像在下面）

```
┌───────────────────────────────────────────────────────────────┐
│ 妹妹 · 00:04:35                                            —  │
│ ┌───────────────────────────────────────────┐ 🖥 妹妹的屏幕    │
│ │                                           │ [ ⛶ 全屏 ][ 小窗 ]│
│ │        [共享的画面，按真实比例]             │ ┌─────────────┐ │
│ │                                           │ │  妹妹（摄像头）│ │
│ │                                           │ └─────────────┘ │
│ │                                           │      ┌───────┐ │
│ │                                           │      │我(预览)│ │
│ └───────────────────────────────────────────┘      └───────┘ │
│              🎤 静音   📷 摄像头   🖥 共享屏幕   📞 挂断          │
└───────────────────────────────────────────────────────────────┘

大图（点画面或"全屏"）：
┌───────────────────────────────────────────────────────┬──────┐
│                                                       │ ✕退出 │
│              [共享的画面，铺满]                          │ ＋放大 │
│                                          ┌────────┐   │ －缩小 │
│                                          │妹妹 [—]│   │ ↺还原 │
│                                          └────────┘   │      │
└───────────────────────────────────────────────────────┴──────┘
  摄像头小窗能拖到四个角；点 [—] 收成圆形浮动图标，点图标再展开
```

**网盘**

```
┌────┬────────────────┬──────────────────────────────────────────────┐
│    │ 我的文件        │ 家庭共享 / 2026 / 国庆旅行        ⬆ 上传  ＋ 新建 │
│    │ 家庭共享  ●     │ ──────────────────────────────── ▦ 网格  ☰ 列表 │
│    │ 相册（时间线）  │ 📁 照片       📁 视频       📄 行程.pdf  3.2 MB │
│    │ 与我共享        │ 🖼 IMG_1.jpg  🖼 IMG_2.jpg  🎞 VID_1.mp4 1.1 GB │
│    │ 回收站          │                                              │
│    │                │ 右键 / 长按：下载 · 分享给… · 发送到聊天 · 移动 · 删除 │
│    │ 已用 412 GB/2 TB│ ──────────────────────────────────────────── │
│    │ ▓▓▓▓▓░░░░░      │ 上传队列：VID_2.mp4 46% ⏸ （断网自动续传）      │
└────┴────────────────┴──────────────────────────────────────────────┘
```

**时光（动态）**

```
┌───────────────────────────────────────┐
│ 时光                        📷 发动态 │
│ ┌───────────────────────────────────┐ │
│ │ 🕰 那年今天 · 2019 · 外婆生日 [3 张]│ │
│ └───────────────────────────────────┘ │
│ ┌───────────────────────────────────┐ │
│ │ (妈) 2 小时前                      │ │
│ │ 饺子包好了！                       │ │
│ │ [图][图][图]                        │ │
│ │ ❤️ 爸、妹妹    💬 2                │ │
│ │   爸：我六点到                     │ │
│ └───────────────────────────────────┘ │
│ 相册 ▸ 2026-10 国庆旅行 · 2026-09 …   │
└───────────────────────────────────────┘
```

**设备 / 远程控制**

```
┌────────────────────────────────────────────────────────────┐
│ 设备                                                       │
│ ● 爸的电脑（Windows 11）· 在线 · 1920×1080 · 2 块显示器      │
│      [👁 查看] [🖱 远程控制] [⚙ 策略：需同意]                 │
│ ○ 妈的笔记本（Windows 10）· 离线 · 3 天前                    │
│ ● 我的 iPhone（浏览器）· 本机                                 │
├────────────────────────────────────────────────────────────┤
│ 远程控制 · 爸的电脑 · 1080p / 30 fps · 2.1 Mbps · 延迟 85 ms │
│ ┌────────────────────────────────────────────────────────┐ │
│ │                                                        │ │
│ │                 [远端桌面画面 canvas]                    │ │
│ │                                                        │ │
│ └────────────────────────────────────────────────────────┘ │
│ 显示器 [1][2]  [画质：自动 ▾]    ⌨ Ctrl+Alt+Del  📋 剪贴板  ✖ 断开 │
└────────────────────────────────────────────────────────────┘
```

**手机 · 长辈模式**

```
┌──────────────┐
│  家           │
│ ┌──────────┐ │
│ │ ● 全家群  │ │
│ │ 妈：晚上… │ │
│ └──────────┘ │
│ ┌──────────┐ │
│ │ ○ 儿子    │ │
│ └──────────┘ │
│              │
│ [ 📞 打给儿子 ]│  ← 一键常用联系人，按钮 ≥56 px
│              │
├──────────────┤
│ 消息 通话 时光 │
└──────────────┘
```

### 5.6 视觉与交互原则

- 温暖低饱和的家庭感配色：主色暖橙、底色奶油白；暗色模式用深棕灰。圆角 12 px，大头像。
- 长辈模式：字号 +25%，隐藏网盘与设备，按钮 ≥56 px，来电全屏大按钮，常用联系人一键拨打。
  - 开不开由两处决定：账号上的开关（`users.elder_mode`，管理员在"家庭"页的成员菜单里替家人开，跟着账号走，对方下次打开应用时生效）和这台设备上的选择（"设置"里的开关，存浏览器本地 `pc.elder`，只管这台设备，比账号上的优先；拨到和账号一样就不单独记）。规则在 `web/src/stores/elder.ts`。
  - 字号：根字号 125%（Tailwind 的字号、间距是 rem，跟着放大）；Element Plus 的字号和控件高度写死成 px，在 `style.css` 的 `html.elder` 里单独放大（控件 56 px、开关整体放大、菜单项 56 px）。主按钮在长辈模式下用深棕色的字（橙底白字对比度不到 3:1）。
  - 导航：手机底栏和桌面 / 平板横屏的左栏都只留 消息 / 通话 / 时光；手机上"我的"不在底栏了，首页右上角留一个进设置的入口（不然开了就关不掉）。
  - 首页（会话列表）：没有搜索框和新建按钮，行更高、头像 56 px；列表下面固定放"常联系的人"——最近单聊过的两位家人，各一个 64 px 高的按钮，点一下打视频过去（`features/chat/frequent.ts`）。
  - 聊天页：输入框单独占一行，附件 / 语音 / 发送排在下面；顶栏不放"更多"。
- 触控目标 ≥44 px；全部交互可键盘操作；中文优先。
- 空状态有引导（"邀请家人"）；错误可重试，不向用户暴露技术细节。

### 5.7 PWA 与移动端

- manifest：standalone、主题色、图标；Service Worker 缓存应用壳与静态资源。
- Web Push 首次使用时引导开启；iOS 需先添加到主屏幕。
- Share Target：安卓系统分享照片可直接进入"发给谁"。
- 后期 Capacitor 套壳（同一套 Vue 代码）获得原生推送、CallKit 后台来电、相册自动备份。

---

## 6. 部署

### 6.1 容器清单

| 服务 | 镜像 | 必需 | 说明 |
|---|---|---|---|
| cloudflared | `cloudflare/cloudflared` | 是 | 出站隧道，把 `chat.example.com` 指到 `http://web:80`，服务器不开入站端口 |
| web | 本地构建（node 构建 → `nginx:alpine`） | 是 | 托管 Vue 静态文件；反代 `/api` `/hubs` `/ws` `/s` 到 api |
| api | 本地构建（.NET 11，含 ffmpeg） | 是 | 纯 API，不托管前端 |
| postgres | `postgres:17-alpine` | 是 | |
| hbbs / hbbr | `rustdesk/rustdesk-server` | 否（profile `rustdesk`） | 远程控制兜底，需要自己开端口 |

通话媒体由 Cloudflare Realtime 承担，家里没有媒体服务器。草案文件在 [deploy/](../deploy/)：`docker-compose.yml`、`nginx.conf`、`Dockerfile.api`、`Dockerfile.web`、`.env.example`、`init-env.sh` / `init-env.ps1`。

### 6.2 网络：全部出站

| 流量 | 路径 | 说明 |
|---|---|---|
| 网页、REST、SignalR、远程控制中继、分享链接 | 浏览器 → Cloudflare 边缘 → 隧道 → nginx | 全部 HTTPS / WSS |
| 通话媒体 | 浏览器 ⇄ Cloudflare Realtime SFU（任播），严格网络下经 Cloudflare TURN | 不进家庭网络 |
| 通话编排 | api → Cloudflare Realtime REST（出站 HTTPS） | 会话 / 轨道 / TURN 凭据 |
| Web Push | api → 推送服务（出站） | |

端口一览：

| 端口 | 协议 | 服务 | 路由器开放 | 说明 |
|---|---|---|---|---|
| 无 | — | cloudflared / web / api / postgres | 否 | 全部出站 |
| 8080 | TCP | web（nginx） | 否，仅局域网 | 可选：断外网时局域网直连 |
| 21115–21119 | TCP / UDP | rustdesk | profile `rustdesk` 需要 | |

Cloudflare 的几个硬限制：单个请求体 100 MB（免费 / Pro 套餐），所以上传用 8 MB 分片；代理空闲连接约 100 s 超时，所以 WebSocket 要有心跳；WebSocket 流量与下载响应不限大小；Realtime 媒体出站每月前 1 TB 免费。

### 6.3 Cloudflare 配置（一次性，约 30 分钟）

1. **隧道**：Zero Trust → Networks → Tunnels → 创建 Cloudflared 隧道，拿到 token 填入 `.env` 的 `TUNNEL_TOKEN`。
2. **公共主机名**：在隧道里添加 `chat.example.com` → 服务 `http://web:80`。cloudflared 与 web 在同一个 compose 网络里，直接用服务名。
3. **Access 应用**：Access → Applications → Self-hosted，域名 `chat.example.com`，会话时长 30 天。
   - 策略「家人」：Allow，Include = Emails（列出家人邮箱）；登录方式启用 One-time PIN，有条件再加 Google / GitHub。
   - 策略「Agent」：Service Auth，Include = 下一步创建的服务令牌。
   - （可选）另建应用 `chat.example.com/s`，Bypass，Include = Everyone，用于对外分享链接。
4. **服务令牌**：Access → Service Auth → 创建，Client ID / Secret 在安装 Agent 的设备上填入。
5. **AUD**：复制 Access 应用的 Application Audience（AUD）Tag 与团队名，填入 `.env` 的 `CF_ACCESS_AUD`、`CF_ACCESS_TEAM`，api 用它们校验 JWT。
6. **Realtime SFU**：Cloudflare 控制台 → Realtime → SFU → 创建应用，拿到 App ID 与 App Secret，填入 `CF_REALTIME_APP_ID`、`CF_REALTIME_APP_SECRET`。
7. **Realtime TURN**：Realtime → TURN → 创建密钥，拿到 Key ID 与 API Token，填入 `CF_TURN_KEY_ID`、`CF_TURN_KEY_API_TOKEN`；api 用它为每次通话签发短期凭据。

### 6.4 Dockerfile

前端 `deploy/Dockerfile.web`：

```dockerfile
FROM node:24-alpine AS build
WORKDIR /src
COPY web/package*.json ./
RUN npm ci
COPY web/ .
RUN npm run build

FROM nginx:1.27-alpine
COPY deploy/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /src/dist /usr/share/nginx/html
```

后端 `deploy/Dockerfile.api`：

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/PrivateChat.Api -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:11.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "PrivateChat.Api.dll"]
```

### 6.5 一键部署

```bash
git clone <仓库> && cd PrivateChat/deploy
./init-env.sh            # 交互输入域名、管理员邮箱、隧道 token、Access 团队名与 AUD、Realtime 的 App 与 TURN 密钥，自动生成数据库密码
docker compose up -d     # 首次会构建 web 与 api 镜像
```

打开 `https://chat.example.com` → Cloudflare 邮箱验证码登录 → `ADMIN_EMAIL` 对应的账号自动成为管理员 → 在"家庭"页填入家人邮箱（同时也要加进 Access 策略）。

### 6.6 备份与升级

- 备份：`pg_dump` 每日 + `data` 卷用 restic 增量备份到另一块盘 / 云存储；提供 `scripts/backup.sh`。
- 升级：`git pull && docker compose build && docker compose up -d`；数据库迁移在 api 启动时自动执行。已经装出去的远程协助程序（0.6.2 起）会在服务重启、重新连上来之后自己升级到新镜像里的版本。
- 回滚：镜像打 tag；EF 迁移保持向后兼容（先加列后删列）。
- cloudflared、postgres 镜像随 `docker compose pull` 更新。

### 6.7 资源估算

| 项 | 估算 |
|---|---|
| 内存 | api 300–500 MB（转码峰值 1 GB）、postgres 256 MB、nginx + cloudflared 50 MB → 2 GB 起步，4 GB 从容 |
| CPU | 4 核；视频转码是主要消耗 |
| 磁盘 | 系统盘 SSD；数据盘按照片视频量 |
| 带宽 | 通话媒体不经过家里，服务器上行只剩文件下载与远程控制中继（单路 2–8 Mbps） |
| Cloudflare 用量 | Realtime 媒体出站每月前 1 TB 免费；6 人 720p 会议约 13 GB / 小时，相当于每月 70 多小时 |

---

## 7. 实施路线图

| 里程碑 | 业余投入 | 交付 |
|---|---|---|
| M0 骨架（已完成） | 1 周 | 仓库结构、compose、Cloudflare 隧道与 Access 接入、邮箱自动建号 / 邀请、空壳前端、CI 构建镜像 |
| M1 聊天（已完成） | 3 周 | 文字 / 图片 / 语音 / 视频 / 文件消息、群、已读、撤回、表情回应、推送、PWA |
| M2 网盘（已完成） | 2 周 | tus 上传、目录、共享、相册时间线、发送到聊天、回收站 |
| M3 通话（已完成） | 3 周 | Cloudflare Realtime 会话 / 轨道编排、1:1 / 会议、屏幕共享、客厅、通话记录、来电推送；真实 Cloudflare 上尚未实测 |
| M4 时光（已完成） | 2 周 | 动态 / 评论 / 点赞 / 那年今天 / 相册 |
| M5 远程（已完成） | 3–4 周 | Agent v1（Windows 托盘，GDI + Media Foundation H.264，SendInput）+ 设备码 + 同意 / 无人值守 PIN + 中继（按帧确认流控）+ 浏览器控制端（WebCodecs）+ 审计；经 Cloudflare 隧道、实体机上尚未实测 |
| M6 打磨 | 持续 | 搜索（已完成）、长辈模式（已完成）、备份脚本；通话 simulcast 实测后不开（见 4.5）；WebDAV、Capacitor 暂不做 |

一个人业余做，M0–M5 约 4–5 个月。建议 M1 完成就让家人用起来，后面按反馈排序。

---

## 8. 风险与待决问题

**风险**

| 风险 | 对策 |
|---|---|
| 家庭宽带无公网入站 | 全部流量走隧道和 Cloudflare Realtime，不需要任何入站端口 |
| iOS 浏览器限制：后台来电不可靠（通知没有接听按钮、不能常驻）、不能共享屏幕、切到后台采集会停 | 来电靠推送，点通知进应用后在页面里接；后期 Capacitor（CallKit） |
| iPhone HEIC / HEVC 兼容 | 服务端统一转码，原件保留 |
| 远程控制 UAC / 锁屏 / Ctrl+Alt+Del | v1 明确不支持（Agent 发 Status，控制端显示原因），v2 用 SYSTEM 服务 |
| 转码吃 CPU | 并发度 2、夜间低优先级、可选跳过 1080p 以下 |
| 单点故障 | 每日备份；家庭场景可接受停机 |
| 家人在中国大陆访问 Cloudflare 节点延迟高、不稳定 | 实测为准；通话质量同样取决于到 Cloudflare 的链路 |
| Access 会话过期打断使用 | 会话设 30 天；前端检测到重定向后自动引导重新验证 |
| 依赖 Cloudflare 可用性 | 局域网 8080 直连 + 密码登录作备用（此时无通话） |
| Cloudflare Realtime 产品较新、API 可能演进 | 所有调用收在 CloudflareRealtimeClient 一处；管理页监控用量别超 1 TB |

**已确认**：入口走 Cloudflare Zero Trust（隧道 + Access）；通话媒体用 Cloudflare Realtime SFU + TURN；数据库保持 PostgreSQL；API 用 Controller 风格；UI 库用 Element Plus；被控电脑全部是 Windows，Agent 只做 Windows。

**需要你拍板的问题**

1. 成员规模与存储量级（几百 GB 还是几 TB）？决定是否一开始就接 S3。
2. 是否需要原生 App（后台来电、相册自动备份）？决定何时上 Capacitor。

---

## 附录 A · REST API 草案

```
Auth      GET  /api/auth/me（凭 Cf-Access-Jwt-Assertion 自动登录 / 建号） ; POST /api/auth/local/login（局域网备用）
          GET  /api/auth/reauth?returnUrl=（Access 过期后的重新验证跳板，只接受站内地址）
          POST /api/auth/device/code · /device/poll · /device/confirm      设备码登录
Family    GET/PUT /api/family ; GET /api/family/members ; PATCH /api/family/members/{id}
          GET/POST /api/family/invites ; DELETE /api/family/invites/{id}（撤销还没用的邀请） ; POST /api/family/join
Chat      GET/POST /api/conversations ; GET /api/conversations/{id}/messages?beforeSeq=&afterSeq=&limit=
          PUT/DELETE /api/messages/{id} ; POST /api/messages/{id}/reactions
          POST /api/conversations/{id}/read                                  （发送走 SignalR）
Blobs     POST /api/blobs/precheck ; /api/uploads（tus） ; GET /api/blobs/{id}?v= ; GET /s/{token}
Drive     GET /api/drive（空间与用量） ; PATCH /api/drive/spaces/{id}（管理员：配额、孩子只读）
          GET /api/drive/list?spaceId=&folderId= ; GET /api/drive/spaces/{id}/folders（移动对话框）
          POST /api/drive/folders ; POST /api/drive/files（上传 / 秒传后登记，重名 Rename / Replace）
          PATCH /api/drive/nodes/{id}（重命名 / 移动，可跨空间） ; DELETE /api/drive/nodes/{id}（进回收站）
          GET /api/drive/trash ; POST /api/drive/trash/{id}/restore ; DELETE /api/drive/trash/{id} ; DELETE /api/drive/trash
          GET /api/drive/shared-with-me ; GET/POST /api/drive/nodes/{id}/shares ; DELETE /api/drive/shares/{id}
          POST /api/drive/nodes/{id}/send（发送到聊天） ; GET /api/drive/gallery?before=&beforeId=&limit=
Share     GET /s/{token}[?folder=] ; POST /s/{token}（密码） ; GET /s/{token}/f/{nodeId}?v=&download=
Calls     GET /api/calls/config（是否已配置、响铃 / 心跳秒数） ; GET /api/calls?conversationId=（记录）
          GET /api/calls/active（进行中 / 响铃中） ; GET /api/calls/rooms（客厅） ; GET /api/calls/usage（管理员）
          POST /api/calls（发起；新建 201，已有 200） ; GET /api/calls/{id} ; POST /api/calls/{id}/join?replacing=（接听 / 加入，返回参与者 Id 与 ICE 服务器）
          POST /api/calls/{id}/decline · /end
          以下按设备，带 ?participantId=（410 + detail replaced = 已在别的设备上）：
          POST /api/calls/{id}/leave · /heartbeat · /state（麦克风 / 摄像头开关）
          POST /api/calls/{id}/publish（SDP offer → answer） ; POST /api/calls/{id}/unpublish
          POST /api/calls/{id}/pull（订阅，返回 offer） ; POST /api/calls/{id}/renegotiate ; POST /api/calls/{id}/pull/close
Moments   GET /api/posts?before=&beforeId=&authorId=&limit= ; GET /api/posts/{id} ; POST /api/posts ; DELETE /api/posts/{id}
          POST /api/posts/{id}/comments ; DELETE /api/comments/{id}
          POST /api/posts/{id}/reactions ; POST /api/comments/{id}/reactions（同一表情再点取消）
          GET /api/posts/on-this-day?date=
Albums    GET /api/albums（手动相册 + 按月相册） ; POST /api/albums ; PATCH/DELETE /api/albums/{id}
          GET /api/albums/{id}/items?before=&beforeId= ; POST /api/albums/{id}/items ; DELETE /api/albums/{id}/items/{blobId}
          GET /api/drive/gallery?since=（按月相册：限定时间下界）
Remote    GET /api/devices ; PATCH /api/devices/{id}（名称 / 白名单 / PIN） ; DELETE /api/devices/{id}（吊销） ; GET /api/devices/agent-setup
          POST /api/auth/device/code（匿名） ; GET /api/auth/device/poll（匿名） ; GET /api/auth/device/lookup ; POST /api/auth/device/confirm
          POST /api/remote/sessions ; GET /api/remote/sessions/{id} ; POST /api/remote/sessions/{id}/consent（Agent） · /end
          GET /api/remote/sessions（审计） ; WS /ws/remote/{sessionId}/{agent|controller} ; SignalR /hubs/agent（设备令牌）
          PUT /api/remote/agent/telemetry（Agent：这台电脑的硬件和能力） ; PUT /api/remote/sessions/{id}/telemetry（Agent：这次远程的汇总）
          POST /api/remote/sessions/{id}/viewer-telemetry（控制端：这次远程的汇总，可用 sendBeacon） ; GET /api/telemetry/devices/{id}?limit=（管理员：诊断）
          PUT /api/remote/agent/connection-log（Agent：补报连接记录） ; GET /api/telemetry/devices/{id}/connections?limit=（管理员：连接记录）
Notify    GET /api/notifications ; POST /api/notifications/read ; POST/DELETE /api/push/subscribe
Search    GET /api/search?q=&type=All|Messages|Files|Moments&cursor=&limit=
Admin     GET /api/admin/stats ; GET /api/admin/jobs ; GET /healthz ; GET /openapi/v1.json
```

## 附录 B · SignalR 事件

| 方向 | 名称 | 载荷 |
|---|---|---|
| C→S | SendMessage | conversationId, clientMessageId, type, body, attachments[], replyToId |
| C→S | Typing | conversationId |
| C→S | MarkRead | conversationId, seq |
| C→S | Sync | { conversationId: lastSeq } |
| S→C | MessageReceived / MessageUpdated / MessageDeleted | MessageDto |
| S→C | ReactionChanged | messageId, reactions[] |
| S→C | ReadReceipt | conversationId, userId, seq |
| S→C | Typing | conversationId, userId |
| S→C | Presence | userId, online, lastSeenAt |
| S→C | ConversationUpdated | ConversationDto |
| S→C | IncomingCall / CallUpdated | CallDto（participants 为在场的人；answeredAt 为空 = 响铃中；endedAt 非空 = 已结束，带 endReason） |
| S→C | CallDeclined | callId, userId |
| S→C | ParticipantJoined / ParticipantUpdated | callId, participant（id, userId, micOn, camOn, tracks[]） |
| S→C | ParticipantLeft | callId, participantId, userId, reason（left / replaced / timeout / ended） |
| S→C | TrackPublished / TrackUnpublished | callId, participantId, trackName, kind |
| S→C | DriveChanged | spaceId, parentId |
| S→C | PostChanged | postId, authorId, change（created / updated / deleted） |
| S→C | AlbumChanged | albumId, deleted |
| S→C | Notification | NotificationDto |
| S→C | RemoteSessionChanged | RemoteSessionDto（发给控制的人和设备主人） |
| S→C | DeviceChanged | deviceId（上下线、改名、改策略、吊销；客户端重新拉列表） |

Agent 的通道 `/hubs/agent`（只认设备令牌）：

| 方向 | 名称 | 载荷 |
|---|---|---|
| S→A | SessionRequested | sessionId, controllerName, mode, consent, expiresAt, active（无人值守、免同意名单时为 true，直接连数据面；consent 对 Agent 只有 Prompt / Unattended 两种） |
| S→A | SessionEnded | sessionId, reason |
| S→A | Revoked | 无（删本地令牌、回到设备码登记） |
| A→S | Report | version, os, screens[]（连上后、显示器变化时；遥测不走这里，走 REST，见 4.8"远程协助遥测"） |

## 附录 C · 远程控制数据面帧格式

二进制帧，第 1 字节为类型，其余为载荷；数值小端。中继另发文本消息 `{"type":"peer","connected":bool}`；会话结束时两端以关闭码 4001 关闭，同一角色被新连接顶掉时为 4000。

| 类型 | 方向 | 载荷 |
|---|---|---|
| 0x01 VideoConfig | A→C | codec(u8：1 = H.264), width(u16), height(u16), fps(u8), monitor(u8), features(u8，位 0 表示系统声音，位 1 表示自适应码率，位 2 表示可以走快速线路，位 3 表示认得 SetVideo（0.8.6 起），位 4 表示这次远程可以请求 Ctrl+Alt+Del，位 5 表示会发 Cursor 帧（本地画指针，0.8.21 起总是带着）) |
| 0x02 VideoFrame | A→C | timestampMs(u32), isKey(u8), Annex B 字节（关键帧带 SPS / PPS） |
| 0x03 Cursor | A→C | 本地画指针（0.8.21 起）：第 2 字节是种类。形状 kind=1：id(u32，形状的像素和热点算出的 FNV-1a，不为 0), hotX(u16), hotY(u16), width(u16), height(u16), PNG（RGBA，宽高同上，最大 128×128；1 个形状像素 = 1 个画面像素，和以前画进画面时一样大；反色的部分换成黑色加白边）。位置 kind=2：id(u32，现在的形状，0 = 不知道), x(i16), y(i16)（热点在画面上的位置，画面像素：被控端缩放之后、frameWidth × frameHeight 那一幅）, frameWidth(u16), frameHeight(u16), flags(u8：位 0 显示着，没有就是藏着 / 不在这块显示器上；位 1 指针画在画面里，网页别自己画)，共 15 字节。只在控制端的 ViewerHello 说了位 2 时发（被控端 VideoConfig 也带着位 5），这时被控端不再把指针画进画面；Windows 安全界面、锁屏、登录界面上、截屏方式报不了指针时发"画在画面里"、照旧画进去。形状按 id 存着，这个控制端（这次连上以来）没收到过才发；位置变了才发，单纯移动最多每 30 ms 一次（只发最新的），换形状 / 藏起来 / 画进画面马上发；换了控制端、换了一段界面、重发 VideoConfig 时形状和位置都重发。总走中继（画面在快速线路上时也是） |
| 0x04 Monitors | A→C | count(u8), [index(u8), width(u16), height(u16), isPrimary(u8)]… |
| 0x05 Clipboard | 双向 | UTF-8 文本（≤ 1 MB） |
| 0x06 Stats | A→C | fps(u8), kbps(u16), cpu(u8), rttMs(u16), targetKbps(u16), maxKbps(u16), captureMs10(u16), encodeMs10(u16), flags(u8)，每秒一次，共 16 字节。后三样 0.8.6 起：这一秒平均每编一帧采集（含比较变化）/ 编码（含转 NV12）用了多久，单位 0.1 ms；flags 位 0 = 自动档因为网络慢降了分辨率，位 1 = 因为电脑忙不过来降了分辨率，位 2 = 这一秒编了至少 5 帧、采集加编码平均占了一帧时间（按现在的帧率）的 85 % 以上 |
| 0x07 Status | A→C | code(u8：0 正常 / 1 安全桌面 / 2 截屏失败 / 3 不支持), UTF-8 说明 |
| 0x08 Audio | A→C | timestampMs(u32，与视频同一时钟), codec(u8，1 = Opus), channels(u8), Opus 数据 |
| 0x09 Ping | A→C | sequence(u32)，测量线路往返时间 |
| 0x0A Transport | A→C | state(u8：0 中继 / 1 快速线路已发布，可以拉流 / 2 快速线路不行，已改回中继), generation(u8，第几次发布), UTF-8 说明 |
| 0x0B Desktop | A→C | epoch(u16，第几段，换一次界面加一，会绕回 0), kind(u8：0 平常的桌面 / 1 UAC、Ctrl+Alt+Del / 2 锁屏 / 3 没人登录的登录界面 / 4 认不出来), flags(u8：位 0 能看、位 1 能操作、位 2 能按 Ctrl+Alt+Del、位 3 这一段已经有新画面), reason(u8，停了的原因：0 无 / 1 这个版本还不支持 / 2 本机没开 / 3 主人在网页上关了 / 4 同意时没勾 UAC / 5 本机只给勾选的 / 6 锁屏只给 PIN、免同意 / 7 电脑前有人在用 / 8 没人登录 / 9 认不出来 / 10 跟不过去), fromTimestamp(u32，这一段第一帧新画面的时间戳)，共 10 字节。只有装成系统服务的被控端发，而且只发给说过 ViewerHello 的控制端；网页不认识的 kind、reason 按认不出来、默认的提示显示 |
| 0x10 MouseMove | C→A | x(f32 0..1), y(f32 0..1)（相对当前显示器） |
| 0x11 MouseButton | C→A | button(u8：0 左 / 1 中 / 2 右 / 3 后退 / 4 前进), down(u8) |
| 0x12 Wheel | C→A | dx(i16), dy(i16)（120 = 一格，向上 / 向右为正） |
| 0x13 Key | C→A | scanCode(u16，0xE0xx 为扩展键), down(u8), modifiers(u8) |
| 0x14 SelectMonitor | C→A | index(u8) |
| 0x15 SetQuality | C→A | preset(u8：0 流畅 / 1 清晰)。老的：给 0.8.5 及更早的被控端看，0.8.6 起被控端从现在这个控制端收到过 SetVideo 就不理它（换了控制端重新看） |
| 0x16 RequestKeyFrame | C→A | 无 |
| 0x17 SpecialKey | C→A | id(u8：1 Ctrl+Alt+Del（v1 不支持）/ 2 Win / 3 PrintScreen / 4 任务管理器 / 5 Alt+Tab) |
| 0x18 Text | C→A | UTF-8 文字（输入法打好的字，Agent 用 Unicode 键输入） |
| 0x19 FrameAck | C→A | timestampMs(u32)，解码出该帧后回 |
| 0x1A ReleaseAll | C→A | 无（松开所有按着的键和鼠标键） |
| 0x1B SetAudio | C→A | on(u8，1 开启系统声音，0 关闭) |
| 0x1C Pong | C→A | sequence(u32)，原样回传 Ping 的序号 |
| 0x1D SetTransport | C→A | transport(u8：0 中继 / 1 快速线路) |
| 0x1E ReceiverReport | C→A | lossPermille(u16), receivedKbps(u16), jitterBufferMs(u16), fps(u8), rttMs(u16)；快速线路下每秒一次 |
| 0x1F MaxFps | C→A | fps(u8)：控制端解码跟不上，请被控端每秒最多发几帧；0 = 不限（被控端 0.8.4 起认得） |
| 0x20 SetVideo | C→A | mode(u8：0 自动 / 1 流畅 / 2 清晰 / 3 原画 / 4 自定义), maxWidth(u16), maxHeight(u16)（都是 0 = 原始分辨率）, fps(u8，0 = 30), maxKbps(u16，0 = 这一档默认的)，共 9 字节（被控端 0.8.6 起认得） |
| 0x21 ViewerHello | C→A | features(u8：位 0 认得 Desktop 帧，知道对方电脑在哪种界面上、为什么停了；位 1 会回 DesktopSeen，说过它的才能看、操作 Windows 安全界面，只有真回 DesktopSeen 的网页才设；位 2 认得 Cursor 帧，指针由网页自己画（0.8.21 起；这一位按最近一次说的算，换了控制端清掉，没说就照旧画进画面）)；第 6 小步网页对端每次连上都声明能力。快速线路上不能逐帧确认显示的旧浏览器只设位 0。同一个控制端说过的能力只增不减（再发一次不带某一位的也不收回，换了控制端才重算）。老版本被控端直接忽略 |
| 0x22 DesktopSeen | C→A | epoch(u16)：这一段的新画面已经画出来了。中继在画出时间戳不早于 fromTimestamp 的帧后回执。快速线路在新画面通知后等 300 ms 加线路往返时间，再认实际画出的新到帧。回到平常桌面的点击等本段回执；FrameAck 只用于流控。老版本被控端不认识，直接忽略 |

控制端读取旧版 Agent 的 `VideoConfig` 和 `Stats` 时，把缺少的 `features`、`targetKbps`、`maxKbps`、`captureMs10`、`encodeMs10`、`flags` 按 0 处理。网页仍可显示画面，声音按钮会提示更新被控端。

只看模式下中继和 Agent 都丢弃控制端的 0x10–0x13、0x17、0x18、0x05、0x1A。
