<template>
  <el-dialog :model-value="modelValue" title="点位读取诊断" width="720px" class="app-dialog" align-center @update:model-value="emit('update:modelValue', $event)">
    <p class="point-tag">{{ point?.tag }} · {{ point?.address }}</p>
    <div v-loading="loading" class="diagnostic-body">
      <el-alert v-if="error" :title="error" type="error" :closable="false" show-icon />
      <el-descriptions v-if="result" :column="2" border>
        <el-descriptions-item label="类型 / 字节序">{{ result.dataType }} {{ result.byteOrder ? '/ ' + result.byteOrder : '' }}</el-descriptions-item>
        <el-descriptions-item label="质量">{{ result.quality }}</el-descriptions-item>
        <el-descriptions-item label="从站 / 功能码">{{ result.slaveId ?? '-' }} / {{ result.functionCode ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="报文偏移 / 位索引">{{ result.registerOffset ?? '-' }} / {{ result.bitIndex ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="原始寄存器（十进制）" :span="2">{{ result.registers?.join(', ') || '-' }}</el-descriptions-item>
        <el-descriptions-item label="原始寄存器（十六进制）" :span="2">{{ result.registersHex?.join(' ') || '-' }}</el-descriptions-item>
        <el-descriptions-item label="解析原值">{{ displayValue(result.rawValue) }}</el-descriptions-item>
        <el-descriptions-item label="换算值">{{ displayValue(result.value) }}</el-descriptions-item>
        <el-descriptions-item label="倍率 / 偏移">{{ result.scale }} / {{ result.offset }}</el-descriptions-item>
        <el-descriptions-item label="耗时">{{ result.durationMs.toFixed(1) }} ms</el-descriptions-item>
        <el-descriptions-item label="采样时间" :span="2">{{ formatDateTime(result.timestamp) }}</el-descriptions-item>
        <el-descriptions-item v-if="result.errorMessage" label="读取错误" :span="2">{{ result.errorMessage }}</el-descriptions-item>
      </el-descriptions>
      <p class="diagnostic-note">换算值按倍率和偏移计算；正常采集还会应用已配置的规则。</p>
    </div>
    <template #footer>
      <el-button @click="emit('update:modelValue', false)">关闭</el-button>
      <el-button type="primary" :loading="loading" @click="read">重新读取</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { ref, watch, onBeforeUnmount } from 'vue'
import { readDataPointDiagnostic, type DataPointDiagnostic } from '@/api/device'
import { formatDateTime } from '@/api/constants'
import type { DataPointItem } from '@/types'

const props = defineProps<{ modelValue: boolean; deviceId: number; point: DataPointItem | null }>()
const emit = defineEmits<{ (event: 'update:modelValue', value: boolean): void }>()
const result = ref<DataPointDiagnostic | null>(null)
const loading = ref(false)
const error = ref('')
let controller: AbortController | null = null
const displayValue = (value: unknown) => value == null ? '-' : String(value)
async function read() {
  if (!props.point) return
  controller?.abort()
  const current = new AbortController()
  controller = current
  loading.value = true
  result.value = null
  error.value = ''
  try {
    const response = await readDataPointDiagnostic(props.deviceId, props.point.id, current.signal)
    if (!current.signal.aborted) result.value = response.data
  } catch (cause: any) {
    if (!current.signal.aborted) error.value = cause?.response?.data?.message || cause?.message || '读取失败'
  } finally {
    if (controller === current) loading.value = false
  }
}
watch(() => props.modelValue, open => { if (open) void read(); else controller?.abort() })
onBeforeUnmount(() => controller?.abort())
</script>

<style scoped>
.point-tag { color: var(--text-secondary); overflow-wrap: anywhere; }
.diagnostic-body { min-height: 140px; }
.diagnostic-note { color: var(--text-muted); margin-top: 12px; font-size: 12px; }
</style>
