<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { useI18n } from 'vue-i18n'
import { ElMessage } from 'element-plus'
import { Bell, MuteNotification, QuestionFilled, Warning } from '@element-plus/icons-vue'
import IosInstallGuide from '@/components/IosInstallGuide.vue'
import { enablePush, pushState, refreshPushState } from '@/push'
import { isIos, isStandalone } from '@/pwa/install'
import { online } from '@/net/online'
import {
  detectBrowserCallPushStatus,
  isIosBrowserNeedsInstall,
  readNotificationPermission,
  type CallPushHintStatus,
} from './pushHint'

type ViewStatus = 'checking' | CallPushHintStatus

// 通话页的来电通知提示：仅反映当前浏览器状态，已开启时不打扰，且绝不自动请求通知权限。
const { t } = useI18n()
const router = useRouter()

const status = ref<ViewStatus>('checking')
const busy = ref(false)
const checking = ref(false)
const guide = ref(false)
/** 用户刚点“开启通知”但服务端登记失败：暂不把本地残留订阅当成已开启 */
const enableFailed = ref(false)

let probeSeq = 0
let disposed = false

async function probe(): Promise<void> {
  const seq = ++probeSeq
  checking.value = true
  try {
    const next = await detectBrowserCallPushStatus(pushState.value)
    if (disposed || seq !== probeSeq) return
    if (enableFailed.value && next === 'subscribed' && pushState.value !== 'subscribed') {
      status.value = 'unknown'
      return
    }
    if (next === 'subscribed') {
      enableFailed.value = false
      // 浏览器已订阅而共享 pushState 还没来得及更新时，被动同步一次（不请求权限）
      if (pushState.value !== 'subscribed') void refreshPushState()
    }
    status.value = next
  } finally {
    if (!disposed && seq === probeSeq) checking.value = false
  }
}

function onVisibilityChange(): void {
  if (document.visibilityState === 'visible' && !busy.value) void probe()
}

function onFocus(): void {
  if (!busy.value) void probe()
}

onMounted(() => {
  void probe()
  document.addEventListener('visibilitychange', onVisibilityChange)
  window.addEventListener('focus', onFocus)
})

onBeforeUnmount(() => {
  disposed = true
  document.removeEventListener('visibilitychange', onVisibilityChange)
  window.removeEventListener('focus', onFocus)
})

watch([pushState, isStandalone], () => {
  if (busy.value) return
  if (pushState.value === 'subscribed') enableFailed.value = false
  void probe()
}, { flush: 'sync' })

const visible = computed(() => status.value !== 'checking' && status.value !== 'subscribed')
const iosNeedsInstall = computed(() => status.value === 'unsupported' && isIosBrowserNeedsInstall(isIos, isStandalone.value))

const title = computed(() => {
  switch (status.value) {
    case 'unsubscribed': return t('calls.pushHint.unsubscribedTitle')
    case 'denied': return t('calls.pushHint.deniedTitle')
    case 'unsupported': return t(iosNeedsInstall.value ? 'calls.pushHint.unsupportedIosTitle' : 'calls.pushHint.unsupportedTitle')
    case 'unknown': return t('calls.pushHint.unknownTitle')
    default: return ''
  }
})

const description = computed(() => {
  switch (status.value) {
    case 'unsubscribed': return t('calls.pushHint.unsubscribedDesc')
    case 'denied': return t('calls.pushHint.deniedDesc')
    case 'unsupported': return t(iosNeedsInstall.value ? 'calls.pushHint.unsupportedIosDesc' : 'calls.pushHint.unsupportedDesc')
    case 'unknown': return t('calls.pushHint.unknownDesc')
    default: return ''
  }
})

const icon = computed(() => {
  switch (status.value) {
    case 'unsubscribed': return Bell
    case 'denied': return MuteNotification
    case 'unsupported': return Warning
    case 'unknown': return QuestionFilled
    default: return Bell
  }
})

const iconStyle = computed(() => {
  if (status.value === 'denied') return 'background: color-mix(in srgb, #e5484d 14%, var(--pc-surface)); color: #e5484d'
  if (status.value === 'unsupported' || status.value === 'unknown') return 'background: color-mix(in srgb, #d97706 14%, var(--pc-surface)); color: #d97706'
  return 'background: var(--pc-primary-soft); color: var(--pc-primary)'
})

/** 仅在用户主动点击按钮时才触发权限请求和订阅 */
async function turnOn(): Promise<void> {
  if (busy.value) return
  if (!online.value) {
    ElMessage.warning(t('chat.offlineAction'))
    return
  }
  busy.value = true
  enableFailed.value = false
  try {
    const ok = await enablePush()
    if (disposed) return
    if (ok) {
      status.value = 'subscribed'
      return
    }
    const perm = readNotificationPermission()
    if (perm === 'denied' || pushState.value === 'denied') {
      status.value = 'denied'
      return
    }
    if (perm === 'granted') {
      enableFailed.value = true
      status.value = 'unknown'
      ElMessage.warning(t('calls.pushHint.enableFailed'))
      return
    }
    await probe()
  } catch {
    if (disposed) return
    const perm = readNotificationPermission()
    if (perm === 'granted') {
      enableFailed.value = true
      status.value = 'unknown'
    } else {
      await probe()
    }
    ElMessage.warning(t('calls.pushHint.enableFailed'))
  } finally {
    if (!disposed) busy.value = false
  }
}

async function recheck(): Promise<void> {
  enableFailed.value = false
  await probe()
}

function openSettings(): void {
  void router.push('/settings')
}
</script>

<template>
  <section
    v-if="visible"
    role="status"
    class="flex flex-col gap-3 rounded-2xl border p-4 sm:flex-row sm:items-center"
    style="border-color: var(--pc-border); background: var(--pc-surface)"
    data-testid="call-push-hint"
    :data-state="status"
  >
    <div class="flex min-w-0 flex-1 items-start gap-3">
      <div class="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl" :style="iconStyle">
        <el-icon :size="20"><component :is="icon" /></el-icon>
      </div>
      <div class="min-w-0 flex-1">
        <div class="text-sm font-semibold" data-testid="call-push-hint-title">{{ title }}</div>
        <div class="mt-0.5 text-xs leading-relaxed" style="color: var(--pc-text-muted)" data-testid="call-push-hint-desc">{{ description }}</div>
      </div>
    </div>

    <div class="flex shrink-0 flex-wrap items-center gap-2 sm:justify-end">
      <el-button
        v-if="status === 'unsubscribed'"
        type="primary"
        size="small"
        round
        class="!ml-0"
        :loading="busy"
        data-testid="call-push-hint-enable"
        @click="turnOn"
      >
        {{ t('calls.pushHint.enable') }}
      </el-button>
      <el-button
        v-if="iosNeedsInstall"
        type="primary"
        plain
        size="small"
        round
        class="!ml-0"
        data-testid="call-push-hint-ios-guide"
        @click="guide = true"
      >
        {{ t('calls.pushHint.iosGuide') }}
      </el-button>
      <el-button
        v-if="status === 'unknown'"
        size="small"
        round
        class="!ml-0"
        :loading="checking"
        data-testid="call-push-hint-retry"
        @click="recheck"
      >
        {{ t('calls.pushHint.retry') }}
      </el-button>
      <el-button
        size="small"
        :type="status === 'denied' || (status === 'unsupported' && !iosNeedsInstall) ? 'primary' : 'default'"
        :plain="status === 'denied' || (status === 'unsupported' && !iosNeedsInstall)"
        round
        class="!ml-0"
        data-testid="call-push-hint-settings"
        @click="openSettings"
      >
        {{ t('calls.pushHint.settings') }}
      </el-button>
    </div>

    <IosInstallGuide v-model="guide" />
  </section>
</template>
