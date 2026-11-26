<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ElMessage } from 'element-plus'
import { useFamilyStore } from '@/stores/family'
import { useRemoteStore, type DeviceDto, type RemoteSecureDesktopLevel } from '@/stores/remote'
import { formatWhen } from './format'

const open = defineModel<boolean>({ required: true })
const props = defineProps<{ device: DeviceDto | null }>()

const { t } = useI18n()
const family = useFamilyStore()
const remote = useRemoteStore()

const name = ref('')
const allowed = ref<string[]>([])
const trusted = ref<string[]>([])
const pin = ref('')
const clearPin = ref(false)
const busy = ref(false)
const secureDesktopLevel = ref<RemoteSecureDesktopLevel>('Follow')
let initialSecureLevel: RemoteSecureDesktopLevel = 'Follow'
let initialAllowed: string[] = []
let initialTrusted: string[] = []

const secureLevels = ['None', 'UacWhenAsked', 'UacAlways', 'LockScreen'] as const
const ceilingIndex = computed(() => secureLevels.findIndex((level) => level === props.device?.secureCeiling))
const runMode = computed(() => props.device?.agentMode === 'service' ? 'serviceMode'
  : props.device?.agentMode === 'user' ? 'userMode' : 'unknownMode')
const showSecureSettings = computed(() => props.device?.serviceMode === true && ceilingIndex.value >= 0)

/** 能被加进名单的人：成年成员（孩子不能远程），不含主人自己 */
const candidates = computed(() => family.members.filter((m) => !m.disabled && m.role !== 'Child' && m.id !== props.device?.ownerId))
/** 能勾免同意的人：电脑的主人自己（成年、没停用），加上上面远程名单里现在勾着的人 */
const trustCandidates = computed(() => {
  const owner = family.byId(props.device?.ownerId)
  const list = candidates.value.filter((m) => allowed.value.includes(m.id)).map((m) => ({ id: m.id, label: m.displayName || m.username }))
  if (owner && !owner.disabled && owner.role !== 'Child') list.unshift({ id: owner.id, label: t('remote.trustedOwner', { name: owner.displayName || owner.username }) })
  return list
})
const pinValid = computed(() => pin.value === '' || /^\d{6,12}$/.test(pin.value))

const sameSet = (a: string[], b: string[]): boolean => a.length === b.length && a.every((id) => b.includes(id))

watch(open, (v) => {
  if (!v || !props.device) return
  void family.load()
  name.value = props.device.name
  initialAllowed = [...(props.device.allowedControllers ?? [])]
  allowed.value = [...initialAllowed]
  initialTrusted = [...(props.device.trustedControllers ?? [])]
  trusted.value = [...initialTrusted]
  pin.value = ''
  clearPin.value = false
  initialSecureLevel = props.device.secureDesktopLevel ?? 'Follow'
  secureDesktopLevel.value = initialSecureLevel
}, { immediate: true })

// 从远程名单里去掉一个人：免同意也跟着去掉（服务器也是这个规矩）
watch(allowed, (now) => {
  const owner = props.device?.ownerId
  trusted.value = trusted.value.filter((id) => id === owner || now.includes(id))
})

async function save(): Promise<void> {
  const d = props.device
  if (!d || !pinValid.value || !name.value.trim()) return
  busy.value = true
  try {
    // 名单没动就不发（里面可能有后来被停用 / 降为孩子的人，界面上看不到也去不掉，发过去会被拒）；
    // 动了就只发界面上能选的人
    const changed = !sameSet(allowed.value, initialAllowed)
    const selectable = new Set(candidates.value.map((m) => m.id))
    const trustable = new Set(trustCandidates.value.map((m) => m.id))
    await remote.update(d.id, {
      name: name.value.trim(),
      allowedControllers: changed ? allowed.value.filter((id) => selectable.has(id)) : null,
      trustedControllers: sameSet(trusted.value, initialTrusted) ? null : trusted.value.filter((id) => trustable.has(id)),
      pin: pin.value || null,
      clearPin: clearPin.value && !pin.value ? true : null,
      ...(showSecureSettings.value && secureDesktopLevel.value !== initialSecureLevel
        ? { secureDesktopLevel: secureDesktopLevel.value } : {}),
    })
    ElMessage.success(t('remote.saved'))
    open.value = false
  } catch (e) {
    ElMessage.error((e as Error).message)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <el-dialog v-model="open" :title="t('remote.settingsTitle')" width="min(520px, 94vw)" append-to-body data-testid="device-settings-dialog">
    <el-form v-if="device" label-position="top" @submit.prevent="save">
      <el-form-item :label="t('remote.name')">
        <el-input v-model="name" maxlength="64" data-testid="device-name" />
      </el-form-item>
      <el-form-item :label="t('remote.runMode')">
        <span data-testid="device-run-mode">{{ t(`remote.${runMode}`) }}</span>
      </el-form-item>
      <el-form-item v-if="showSecureSettings" :label="t('remote.secureSettings')" data-testid="device-secure-settings">
        <el-radio-group v-model="secureDesktopLevel" class="flex w-full flex-col !items-start">
          <el-radio value="Follow">{{ t('remote.secureFollow', { level: t(`remote.secureLevel.${device.secureCeiling}`) }) }}</el-radio>
          <el-radio v-for="(level, index) in secureLevels" :key="level" :value="level" :disabled="index > ceilingIndex || level === 'LockScreen'">
            {{ t(`remote.secureLevel.${level}`) }}
          </el-radio>
        </el-radio-group>
        <div class="text-xs" style="color: var(--pc-text-muted)">{{ t('remote.secureSeeOnly') }}</div>
        <div v-if="ceilingIndex < secureLevels.length - 1" class="text-xs" style="color: var(--pc-text-muted)">
          {{ t('remote.secureCeilingHint') }}
        </div>
      </el-form-item>
      <el-form-item :label="t('remote.allowed')">
        <div class="w-full">
          <el-checkbox-group v-model="allowed" class="flex flex-col" data-testid="device-allowed">
            <el-checkbox v-for="m in candidates" :key="m.id" :value="m.id" :label="m.displayName || m.username" />
          </el-checkbox-group>
          <div class="text-xs" style="color: var(--pc-text-muted)">{{ t('remote.allowedHint') }}</div>
        </div>
      </el-form-item>
      <el-form-item :label="t('remote.trusted')">
        <div class="w-full">
          <el-checkbox-group v-model="trusted" class="flex flex-col" data-testid="device-trusted">
            <el-checkbox v-for="m in trustCandidates" :key="m.id" :value="m.id" :label="m.label" />
          </el-checkbox-group>
          <div class="text-xs leading-relaxed" style="color: var(--pc-text-muted)">{{ t('remote.trustedHint') }}</div>
        </div>
      </el-form-item>
      <el-form-item :label="`${t('remote.pin')}（${device.hasPin ? t('remote.pinSet') : t('remote.pinNone')}）`">
        <div class="w-full">
          <div class="flex items-center gap-3">
            <el-input v-model="pin" type="password" show-password inputmode="numeric" maxlength="12" :placeholder="t('remote.pinNew')" class="!w-60" data-testid="device-pin" />
            <el-checkbox v-if="device.hasPin" v-model="clearPin" :disabled="!!pin" :label="t('remote.pinClear')" />
          </div>
          <div v-if="device.pinLockedUntil" class="mt-1 text-xs" style="color: #e5484d">{{ t('remote.pinLocked', { time: formatWhen(device.pinLockedUntil) }) }}</div>
          <div class="mt-1 text-xs" style="color: var(--pc-text-muted)">{{ t('remote.pinHint') }}</div>
        </div>
      </el-form-item>
    </el-form>
    <template #footer>
      <el-button @click="open = false">{{ t('common.cancel') }}</el-button>
      <el-button type="primary" :loading="busy" :disabled="!pinValid || !name.trim()" data-testid="save-device" @click="save">{{ t('remote.save') }}</el-button>
    </template>
  </el-dialog>
</template>
