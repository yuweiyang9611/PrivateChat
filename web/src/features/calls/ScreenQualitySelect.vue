<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { SCREEN_QUALITIES, type ScreenQuality } from './rtc/screenQuality'
import { useCallsStore } from '@/stores/calls'

// 共享屏幕的画质：共享之前、共享当中都能换。用系统自带的下拉框，键盘、读屏、手机都好用
const { t } = useI18n()
const calls = useCallsStore()

function choose(e: Event): void {
  const el = e.target as HTMLSelectElement
  void calls.setScreenQuality(el.value as ScreenQuality)
}
</script>

<template>
  <select
    class="touch-target h-11 min-w-0 max-w-full rounded-full px-3 text-base font-medium"
    style="background: #fff; color: #1b1714"
    :value="calls.screenQuality"
    :aria-label="t('calls.screenQuality.label')"
    :title="t('calls.screenQuality.label')"
    data-testid="call-screen-quality"
    @change="choose"
  >
    <option v-for="q in SCREEN_QUALITIES" :key="q" :value="q">{{ t(`calls.screenQuality.${q}`) }}</option>
  </select>
</template>
