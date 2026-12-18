<template>
  <el-dialog
    :model-value="modelValue"
    width="420px"
    destroy-on-close
    align-center
    class="app-dialog"
    title="发送指令"
    @update:model-value="$emit('update:modelValue', $event)"
    @close="handleClose"
  >
    <div v-if="dataPoint" class="control-dialog">
      <div class="point-meta">
        <div class="point-name">{{ dataPoint.name }}</div>
        <div class="point-tag mono">{{ dataPoint.tag }}</div>
      </div>

      <div class="current-value">
        <span class="label">当前采集值</span>
        <span class="value mono">{{ formattedCurrentValue }}</span>
      </div>

      <el-alert
        v-if="pendingCommand"
        :title="pendingCommandTitle"
        :description="`命令编号 ${pendingCommand.commandId}；截止时间 ${pendingCommand.expiresAt}。关闭弹窗不会清除登记。`"
        type="warning"
        :closable="false"
        show-icon
      />

      <div v-if="supportsEngineering" class="value-mode">
        <span class="label">指令值语义</span>
        <el-radio-group v-model="valueMode" size="small" @change="resetInputForModeChange">
          <el-radio-button value="Raw">Raw 原始值</el-radio-button>
          <el-radio-button value="Engineering">Engineering 工程值</el-radio-button>
        </el-radio-group>
      </div>

      <div v-if="dataPoint.isControllable && supportsEngineering" class="control-policy-summary">
        工程范围：{{ dataPoint.controlMin ?? '未配置' }} ～ {{ dataPoint.controlMax ?? '未配置' }} {{ dataPoint.unit || '' }}
        · 回读容差：{{ dataPoint.controlTolerance ?? '0' }} {{ dataPoint.unit || '' }}
      </div>

      <el-form label-position="top">
        <el-form-item :label="valueMode === 'Engineering' ? '工程目标值' : 'Raw 原始目标值'">
          <el-switch
            v-if="isBoolPoint"
            v-model="boolValue"
            inline-prompt
            active-text="ON"
            inactive-text="OFF"
            active-color="#38dcc4"
          />
          <el-input
            v-else
            v-model="inputValue"
            :placeholder="inputPlaceholder"
            clearable
          />
        </el-form-item>
      </el-form>
    </div>

    <template #footer>
      <el-button @click="$emit('update:modelValue', false)">取消</el-button>
      <el-button type="primary" :loading="submitting" :disabled="!dataPoint?.isControllable" @click="handleSubmit">发送指令</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { computed, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import type { DataPointItem } from '@/types'
import type { PendingControlCommand } from '@/utils/controlCommand'

interface Props {
  modelValue: boolean
  dataPoint: DataPointItem | null
  currentValue?: unknown
  submitting?: boolean
  pendingCommand?: PendingControlCommand | null
}

interface Emits {
  (e: 'update:modelValue', value: boolean): void
  (e: 'submit', value: unknown): void
  (e: 'close'): void
}

const props = withDefaults(defineProps<Props>(), {
  modelValue: false,
  dataPoint: null,
  currentValue: undefined,
  submitting: false,
  pendingCommand: null
})

const emit = defineEmits<Emits>()

const boolValue = ref(false)
const inputValue = ref('')
const valueMode = ref<'Raw' | 'Engineering'>('Raw')

const pointTypeValue = computed(() => {
  if (!props.dataPoint) return null
  return typeof props.dataPoint.dataTypeValue === 'number'
    ? props.dataPoint.dataTypeValue
    : typeof props.dataPoint.dataType === 'number'
      ? props.dataPoint.dataType
      : null
})

const isBoolPoint = computed(() => pointTypeValue.value === 1)
const supportsEngineering = computed(() => [2, 3, 4, 5, 6, 7, 8, 9].includes(pointTypeValue.value ?? -1))

const formattedCurrentValue = computed(() => {
  if (props.currentValue === null || props.currentValue === undefined || props.currentValue === '') {
    return '-'
  }
  return String(props.currentValue)
})

const inputPlaceholder = computed(() => {
  if (!props.dataPoint) return '请输入指令值'
  return `请输入 ${props.dataPoint.dataType} 类型值`
})

const pendingCommandTitle = computed(() => {
  const state = props.pendingCommand?.state
  return state === 'Confirmed'
    ? '上一条命令已回读确认。'
    : state === 'Rejected'
      ? '上一条命令在设备写入前已拒绝。'
      : state === 'Writing'
        ? '上一条命令仍在处理中，请勿另行下发。'
        : '存在尚未核实的命令，请先读取设备当前值并人工核对。'
})

watch(
  () => [props.modelValue, props.dataPoint?.id],
  ([visible]) => {
    if (!visible) return
    // 当前采集值和控制目标不是同一语义，打开窗口时不自动填充目标输入框。
    boolValue.value = false
    inputValue.value = ''
    valueMode.value = 'Raw'
  },
  { immediate: true }
)

const resetInputForModeChange = () => {
  inputValue.value = ''
}

const handleSubmit = () => {
  if (isBoolPoint.value) {
    emit('submit', { value: boolValue.value, valueMode: 'Raw' })
    return
  }

  if (!inputValue.value.trim()) {
    ElMessage.warning('请输入指令值')
    return
  }

  emit('submit', { value: inputValue.value.trim(), valueMode: valueMode.value })
}

const handleClose = () => {
  inputValue.value = ''
  boolValue.value = false
  valueMode.value = 'Raw'
  emit('close')
}
</script>

<style scoped lang="scss">
.control-dialog {
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.point-meta,
.current-value {
  padding: 14px 16px;
  border-radius: 14px;
  background: var(--bg-card);
  border: 1px solid var(--border-subtle);
}

.point-name {
  font-size: 18px;
  font-weight: 700;
}

.point-tag {
  margin-top: 6px;
  color: var(--cyan);
  font-size: 12px;
}

.current-value {
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.label {
  color: var(--text-muted);
  font-size: 13px;
}

.value {
  font-size: 16px;
  font-weight: 700;
}

.value-mode { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.control-policy-summary { color: var(--text-muted); font-size: 12px; line-height: 1.5; }
</style>
