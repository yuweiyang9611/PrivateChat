<script setup lang="ts">
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Refresh } from '@element-plus/icons-vue'
import { usePageBusy } from '@/pwa/busy'
import { applyUpdate, needRefresh } from '@/pwa/update'

/**
 * 新版本已下载：底部浮条，用户点了才切换。
 * 通话、远程协助、录音、上传时先不露面：浮条层级比通话 / 远程界面高，点了就整页刷新，会把通话挂断。
 */
const { t } = useI18n()
const pageBusy = usePageBusy()
const show = computed(() => needRefresh.value && !pageBusy.value)
const applying = ref(false)

async function update(): Promise<void> {
  applying.value = true
  // 没刷新（点下去那一刻正好忙起来）：按钮恢复，提示随忙闲自动藏起 / 再出现
  if (!(await applyUpdate())) applying.value = false
}
</script>

<template>
  <transition name="el-fade-in">
    <div
      v-if="show"
      class="fixed left-1/2 z-[3000] flex -translate-x-1/2 items-center gap-3 rounded-full px-4 py-2 text-sm shadow-lg"
      style="bottom: calc(76px + env(safe-area-inset-bottom)); background: var(--pc-surface); border: 1px solid var(--pc-border); color: var(--pc-text)"
      role="status"
      data-testid="update-prompt"
    >
      <span>{{ t('session.updateReady') }}</span>
      <el-button size="small" type="primary" round :icon="Refresh" :loading="applying" @click="update">{{ t('session.updateNow') }}</el-button>
    </div>
  </transition>
</template>
