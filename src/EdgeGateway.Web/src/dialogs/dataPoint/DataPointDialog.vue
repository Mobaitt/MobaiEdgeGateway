<template>
  <el-dialog
    :model-value="modelValue"
    :title="editingDataPoint ? '编辑点位' : '新增点位'"
    width="920px"
    destroy-on-close
    class="app-dialog datapoint-dialog"
    align-center
    @update:model-value="$emit('update:modelValue', $event)"
    @close="handleClose"
  >
    <el-form
      ref="formRef"
      :model="form"
      :rules="rules"
      class="datapoint-form"
      label-width="86px"
      label-position="top"
    >
      <template v-if="isModbusDevice">
        <div class="compact-grid identity-grid identity-grid--modbus">
          <el-form-item label="点位名称" prop="name"><el-input v-model="form.name" placeholder="如：1#阀故障" @blur="handleNameBlur" /></el-form-item>
          <el-form-item label="点位编码" prop="tag"><el-input v-model="tagSuffix" placeholder="填写名称后自动生成" /></el-form-item>
          <el-form-item label="Modbus 地址" prop="address">
            <el-input v-model="modbusAddress" placeholder="如：40001 或 40001.4" class="mono-input" />
            <div class="field-hint">00001 线圈 · 10001 离散输入 · 30001 输入寄存器 · 40001 保持寄存器。Bool 可读整寄存器，添加 .4 则读取第 4 位。</div>
          </el-form-item>
          <el-form-item label="站号" prop="modbusSlaveId">
            <el-input-number v-model="form.modbusSlaveId" :min="1" :max="247" :precision="0" :step="1" step-strictly controls-position="right" style="width:100%" />
          </el-form-item>
        </div>
        <div class="parse-section">
          <div class="compact-title">解析参数</div>
          <div class="compact-grid parsing-grid" :class="{ 'parsing-grid--boolean': form.dataType === 1, 'parsing-grid--coil': bitTable }">
            <el-form-item label="数据类型" prop="dataType">
                <el-select v-model="compactType" :disabled="bitTable" style="width:100%" @change="markPolicyChanged">
                <el-option v-for="o in compactTypes" :key="o.value" :label="o.label" :value="o.value" />
              </el-select>
            </el-form-item>
            <el-form-item v-if="!bitTable" label="字节序"><el-select v-model="form.modbusByteOrder" style="width:100%">
              <el-option v-for="o in compactOrders" :key="o.value" :label="o.label" :value="o.value" />
            </el-select></el-form-item>
            <el-form-item v-if="isNumericPoint" label="倍率"><el-input-number v-model="scale" :controls="false" style="width:100%" @change="markPolicyChanged" /></el-form-item>
            <el-form-item v-if="isNumericPoint" label="偏移"><el-input-number v-model="offset" :controls="false" style="width:100%" @change="markPolicyChanged" /></el-form-item>
            <el-form-item label="单位"><el-input v-model="form.unit" placeholder="例如 °C" /></el-form-item>
          </div>
        </div>
        <div class="state-controls">
          <el-form-item label="启用"><el-switch v-model="form.isEnabled" /></el-form-item>
          <el-form-item label="允许控制"><el-switch v-model="form.isControllable" /></el-form-item>
        </div>

      </template>
      <template v-else>
        <div class="compact-grid identity-grid">
          <el-form-item label="点位名称" prop="name"><el-input v-model="form.name" @blur="handleNameBlur" /></el-form-item>
          <el-form-item label="点位编码" prop="tag"><el-input v-model="tagSuffix" placeholder="填写名称后自动生成" /></el-form-item>
          <el-form-item :label="isOpcUaDevice ? 'NodeId' : isMqttDevice ? '消息字段' : '地址'" prop="address"><el-input v-model="form.address" :placeholder="isOpcUaDevice ? '如：ns=2;s=Channel1.Temperature' : ''" /></el-form-item>
          <el-form-item label="数据类型" prop="dataType"><el-select v-model="form.dataType"><el-option v-for="o in dataTypeOptions" :key="o.value" :label="o.label" :value="o.value" /></el-select></el-form-item>
          <el-form-item label="单位"><el-input v-model="form.unit" /></el-form-item>
          <el-form-item label="启用"><el-switch v-model="form.isEnabled" /></el-form-item>
          <el-form-item label="允许控制"><el-switch v-model="form.isControllable" /></el-form-item>
        </div>
      </template>
      <section v-if="form.isControllable" class="control-policy-section">
        <div class="compact-title">控制策略</div>
        <div v-if="isNumericPoint" class="compact-grid control-policy-grid">
          <el-form-item label="工程值下限"><el-input v-model="form.controlMin" placeholder="例如 0" @input="markPolicyChanged" /></el-form-item>
          <el-form-item label="工程值上限"><el-input v-model="form.controlMax" placeholder="例如 100" @input="markPolicyChanged" /></el-form-item>
          <el-form-item label="回读容差"><el-input v-model="form.controlTolerance" placeholder="默认 0" @input="markPolicyChanged" /></el-form-item>
        </div>
        <div class="policy-confirm-row">
          <el-switch v-model="form.controlPolicyConfirmed" />
          <span>管理员已确认此点位的控制策略</span>
          <small v-if="!form.controlPolicyConfirmed">未确认前允许采集和查看，控制命令会被拒绝。</small>
        </div>
      </section>
    </el-form>

    <template #footer>
      <el-button @click="handleCancel">取消</el-button>
      <el-button
        type="primary"
        :loading="submitting"
        @click="handleSubmit"
      >
        保存点位
      </el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { ref, computed, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { nameToCode } from '@/utils/codeGenerate'
import { modbusDataTypes, modbusByteOrders, isModbusBitTable } from '@/utils/modbusFormat'
import { CollectionProtocol } from '@/api/constants'
import type { DataPointItem } from '@/types'

interface DataPointForm {
  scale?: number
  offset?: number
  name: string
  tag: string
  description: string
  address: string
  dataType: number | null
  unit: string
  isEnabled: boolean
  isControllable: boolean
  controlPolicyConfirmed: boolean
  controlPolicyVersion: number
  controlMin: string | null
  controlMax: string | null
  controlTolerance: string | null
  modbusSlaveId: number
  modbusByteOrder: number | null
  registerLength: number
}

interface Props {
  modelValue: boolean
  editingDataPoint: DataPointItem | null
  deviceCode: string
  deviceProtocol: number | null
  dataTypeOptions: any[]
  submitting: boolean
}

interface Emits {
  (e: 'update:modelValue', value: boolean): void
  (e: 'submit', data: DataPointForm): void
  (e: 'close'): void
}

const props = withDefaults(defineProps<Props>(), {
  modelValue: false,
  editingDataPoint: null,
  deviceCode: '',
  deviceProtocol: null,
  dataTypeOptions: () => [],
  submitting: false
})

const emit = defineEmits<Emits>()

const formRef = ref<any>()
const form = ref<DataPointForm>({
  name: '',
  tag: '',
  description: '',
  address: '',
  dataType: null,
  unit: '',
  isEnabled: true,
  isControllable: false,
  controlPolicyConfirmed: false,
  controlPolicyVersion: 0,
  controlMin: null,
  controlMax: null,
  controlTolerance: '0',
  modbusSlaveId: 1,
  modbusByteOrder: 1,
  registerLength: 1,
})

const tagSuffix = ref('')
const lastGeneratedSuffix = ref('')
watch(() => props.modelValue, () => { lastGeneratedSuffix.value = '' })

const rules = {
  name: [{ required: true, message: '请输入名称' }],
  tag: [
    { required: true, message: '请输入标签' },
    {
      pattern: /^[A-Z0-9_]+\.[A-Z0-9_]+$/i,
      message: 'Tag 格式不正确，应为：设备编码。数据点标识（例：DEV_PLC_001.Temperature）'
    }
  ],
  address: [{ required: true, message: '请输入地址' }],
  dataType: [{ required: true, message: '请选择数据类型' }],
  modbusSlaveId: [{ required: true, type: 'number' as const, min: 1, max: 247, message: '请输入 1～247 的站号', trigger: 'change' }]
}

const isModbusDevice = computed(() => props.deviceProtocol === CollectionProtocol.Modbus.value)
const isMqttDevice = computed(() => props.deviceProtocol === CollectionProtocol.Mqtt.value)
const isOpcUaDevice = computed(() => props.deviceProtocol === CollectionProtocol.OpcUa.value)
const isNumericPoint = computed(() => [2, 3, 4, 5, 6, 7, 8, 9].includes(form.value.dataType ?? -1))
const markPolicyChanged = () => { form.value.controlPolicyConfirmed = false }

const scale = ref(1)
const offset = ref(0)
watch(() => [props.modelValue, props.editingDataPoint] as const, () => {
  scale.value = props.editingDataPoint?.scale ?? 1
  offset.value = props.editingDataPoint?.offset ?? 0
}, { immediate: true })
const compactTypes = modbusDataTypes
const bitTable = computed(() => isModbusBitTable(form.value.address))
const compactType = computed({
  get: () => form.value.dataType,
  set: (value: number | null) => {
    form.value.dataType = value
    addressInput.value = null
  }
})
const compactOrders = computed(() => modbusByteOrders(form.value.dataType, bitTable.value))
watch([() => form.value.dataType, () => form.value.address], () => {
  if (!isModbusDevice.value) return
  if (bitTable.value || /^[34]\d{4,5}\.\d{1,2}$/.test(form.value.address)) form.value.dataType = 1
  if (bitTable.value) form.value.modbusByteOrder = null
  else if (!compactOrders.value.some(option => option.value === form.value.modbusByteOrder)) form.value.modbusByteOrder = 1
  if (!isNumericPoint.value) { scale.value = 1; offset.value = 0 }
})
const modbusAddress = computed({
  get: () => addressInput.value ?? form.value.address,
  set: (value: string) => {
    addressInput.value = value
    const match = /^(\d+)(?:\.(\d{1,2}))?$/.exec(value.trim())
    if (!match || (match[2] !== undefined && Number(match[2]) > 15)) return
    form.value.address = value.trim()
    if (match[2] !== undefined) { form.value.dataType = 1; form.value.registerLength = 1 }
  }
})
const addressInput = ref<string | null>(null)
watch(() => props.modelValue, open => { addressInput.value = null; if (open && !props.editingDataPoint) resetForm() })

const resetForm = () => {
  form.value = {
    name: '',
    tag: '',
    description: '',
    address: '',
    dataType: isModbusDevice.value ? 3 : null,
    unit: '',
    isEnabled: true,
    isControllable: false,
    controlPolicyConfirmed: false,
    controlPolicyVersion: 0,
    controlMin: null,
    controlMax: null,
    controlTolerance: '0',
    modbusSlaveId: 1,
    modbusByteOrder: 1,
    registerLength: 1,
  }
  tagSuffix.value = ''
  formRef.value?.clearValidate()
}

// 监听编辑数据点变化，填充表单
watch(
  () => props.editingDataPoint,
  (dataPoint) => {
    if (dataPoint) {
      form.value = {
        name: dataPoint.name,
        tag: dataPoint.tag,
        description: dataPoint.description || '',
        address: dataPoint.address,
        dataType: dataPoint.dataTypeValue ?? (typeof dataPoint.dataType === 'number' ? dataPoint.dataType : null),
        unit: dataPoint.unit || '',
        isEnabled: dataPoint.isEnabled,
        isControllable: dataPoint.isControllable ?? false,
        controlPolicyConfirmed: dataPoint.controlPolicyConfirmed ?? false,
        controlPolicyVersion: dataPoint.controlPolicyVersion ?? 0,
        controlMin: dataPoint.controlMin ?? null,
        controlMax: dataPoint.controlMax ?? null,
        controlTolerance: dataPoint.controlTolerance ?? '0',
        modbusSlaveId: dataPoint.modbusSlaveId ?? 1,
        modbusByteOrder: dataPoint.modbusByteOrder || 1,
        registerLength: dataPoint.registerLength || 1,
      }
      // 解析 Tag 为设备 Code 和后缀
      const tagParts = dataPoint.tag.split('.')
      if (tagParts.length >= 2) {
        tagSuffix.value = tagParts.slice(1).join('.')
      } else {
        tagSuffix.value = dataPoint.tag
      }
    } else {
      resetForm()
    }
  },
  { immediate: true }
)

// 根据数据类型自动设置寄存器长度
watch(
  () => form.value.dataType,
  (newType) => {
    if (newType === null) return
    // 32 位数据类型：Int32(4), UInt32(5), Float(6)
    if ([4, 5, 6].includes(newType)) {
      form.value.registerLength = 2
    }
    // 64 位数据类型：Int64(7), UInt64(8), Double(9)
    else if ([7, 8, 9].includes(newType)) {
      form.value.registerLength = 4
    }
    // 16 位数据类型
    else {
      form.value.registerLength = 1
    }
  }
)

// 监听 tagSuffix 变化，同步更新 form.tag
watch(tagSuffix, (newSuffix) => {
  form.value.tag = props.deviceCode && newSuffix ? `${props.deviceCode}.${newSuffix}` : ''
})

const handleNameBlur = () => {
  if (!form.value.name.trim() || !props.deviceCode) return
  const canGenerate = !tagSuffix.value.trim() ||
    (!props.editingDataPoint && tagSuffix.value === lastGeneratedSuffix.value)
  if (!canGenerate) return
  const suffix = nameToCode(form.value.name, 'TAG')
  lastGeneratedSuffix.value = suffix
  tagSuffix.value = suffix
  form.value.tag = `${props.deviceCode}.${suffix}`
}

const handleSubmit = async () => {
  await formRef.value?.validate()
  const data = { ...form.value, scale: scale.value, offset: offset.value }
  if (!isNumericPoint.value) {
    data.controlMin = null
    data.controlMax = null
    data.controlTolerance = null
  }
  emit('submit', data)
}

const handleCancel = () => {
  emit('update:modelValue', false)
}

const handleClose = () => {
  formRef.value?.resetFields()
  emit('close')
}
</script>

<style scoped lang="scss">
.compact-grid { display: grid; gap: 12px; }
.identity-grid { grid-template-columns: 1fr 1.2fr 1.1fr; }
.identity-grid--modbus { grid-template-columns: minmax(0, 1fr) minmax(0, 1.2fr) minmax(0, 1.1fr) minmax(120px, .65fr); }
.parsing-grid { grid-template-columns: 1.15fr 1.15fr 1fr 1fr 1fr; }
.parsing-grid--boolean { grid-template-columns: 1.15fr 1.15fr 1fr; }
.parsing-grid--coil { grid-template-columns: 1fr 1fr; }
.parse-section { border-top: 1px solid var(--border-subtle); padding-top: 18px; margin-top: 4px; }
.compact-title { font-size: 13px; font-weight: 600; margin-bottom: 12px; }
.state-controls { display: flex; gap: 40px; }
.state-controls :deep(.el-form-item) { display: flex; align-items: center; gap: 12px; }
.control-policy-section { border-top: 1px solid var(--border-subtle); padding-top: 14px; margin-top: 4px; }
.control-policy-grid { grid-template-columns: repeat(3, minmax(0, 1fr)); }
.policy-confirm-row { display: flex; align-items: center; gap: 10px; color: var(--text-secondary); font-size: 13px; }
.policy-confirm-row small { color: var(--warning, #e6a23c); margin-left: auto; }
.datapoint-form :deep(.el-form-item) { margin-bottom: 16px; }
.field-hint { margin-top: 6px; color: var(--text-muted); font-size: 11px; line-height: 1.5; }
:deep(.mono-input .el-input__inner) { font-family: var(--font-mono); }
@media(max-width:680px) { .identity-grid, .parsing-grid { grid-template-columns: 1fr; } }
</style>
