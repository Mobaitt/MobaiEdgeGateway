<template>
  <el-dialog
    :model-value="modelValue"
    :title="isEdit ? '编辑规则' : '新建规则'"
    width="600px"
    class="app-dialog rule-dialog"
    destroy-on-close
    align-center
    @update:model-value="$emit('update:modelValue', $event)"
    @close="handleClose"
  >
    <el-form
      ref="formRef"
      :model="form"
      :rules="rules"
      label-width="100px"
    >
      <el-form-item label="规则名称" prop="name">
        <el-input v-model="form.name" placeholder="请输入规则名称" />
      </el-form-item>

      <el-form-item label="规则类型" prop="ruleType">
        <el-select v-model="form.ruleType" placeholder="请选择规则类型" style="width: 100%">
          <el-option label="限制规则" :value="0" />
          <el-option label="转换规则" :value="1" />
          <el-option label="校验规则" :value="2" />
          <el-option label="计算规则" :value="3" />
        </el-select>
      </el-form-item>

      <el-form-item label="设备" prop="deviceId">
        <el-select
          v-model="form.deviceId"
          placeholder="可选，留空表示不绑定设备"
          clearable
          style="width: 100%"
        >
          <el-option
            v-for="device in devices"
            :key="device.id"
            :label="device.name"
            :value="device.id"
          />
        </el-select>
      </el-form-item>

      <el-form-item label="数据点" prop="dataPointIds">
        <el-select
          v-model="form.dataPointIds"
          :placeholder="form.deviceId == null ? '请先选择设备' : '可选，留空表示该设备级规则'"
          clearable
          multiple
          filterable
          :disabled="form.deviceId == null"
          style="width: 100%"
        >
          <el-option-group
            v-for="group in groupedDataPoints"
            :key="group.deviceId"
            :label="group.deviceName"
          >
            <el-option
              v-for="point in group.points"
              :key="point.id"
              :label="point.name"
              :value="point.id"
            />
          </el-option-group>
        </el-select>
      </el-form-item>

      <el-form-item label="优先级" prop="priority">
        <el-input-number v-model="form.priority" :min="0" :max="1000" />
        <div class="form-tip">数值越小优先级越高</div>
      </el-form-item>

      <el-form-item label="失败处理" prop="onFailure">
        <el-select v-model="form.onFailure" placeholder="请选择失败处理方式" style="width: 100%">
          <el-option label="放行" :value="0" />
          <el-option label="拒绝" :value="1" />
          <el-option label="使用默认值" :value="2" />
        </el-select>
      </el-form-item>

      <el-form-item v-if="form.onFailure === 2" label="默认值" prop="defaultValue">
        <el-input v-model="form.defaultValue" placeholder="失败时使用的默认值" />
      </el-form-item>

      <el-form-item label="规则配置" prop="ruleConfig">
        <el-input
          v-model="form.ruleConfig"
          type="textarea"
          :rows="6"
          placeholder="JSON 格式配置"
        />
        <div class="form-tip">
          <el-link type="primary" @click="$emit('showHelp')">查看配置帮助</el-link>
        </div>
      </el-form-item>

      <el-form-item label="描述" prop="description">
        <el-input
          v-model="form.description"
          type="textarea"
          :rows="2"
        />
      </el-form-item>

      <el-form-item label="启用" prop="isEnabled">
        <el-switch v-model="form.isEnabled" />
      </el-form-item>
    </el-form>

    <template #footer>
      <el-button @click="handleCancel">取消</el-button>
      <el-button type="primary" :loading="submitting" @click="handleSubmit">确定</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位规则的配置和管理，保持前端交互与网关业务契约一致。
import { ref, computed, watch } from 'vue'
import type { Rule, CreateRuleRequest } from '@/types/rule'
import type { Device, DataPoint } from '@/types/device'

interface RuleForm extends CreateRuleRequest {}

interface Props {
  modelValue: boolean
  editingRule: Rule | null
  devices: Device[]
  dataPoints: DataPoint[]
  submitting: boolean
}

interface Emits {
  (e: 'update:modelValue', value: boolean): void
  (e: 'submit', data: RuleForm): void
  (e: 'device-change', value: number | null): void
  (e: 'close'): void
  (e: 'showHelp'): void
}

const props = withDefaults(defineProps<Props>(), {
  modelValue: false,
  editingRule: null,
  devices: () => [],
  dataPoints: () => [],
  submitting: false
})

const emit = defineEmits<Emits>()

const formRef = ref<any>()
const form = ref<RuleForm>({
  name: '',
  ruleType: 2,
  deviceId: null,
  dataPointIds: [],
  priority: 100,
  ruleConfig: '{}',
  onFailure: 0,
  defaultValue: null,
  isEnabled: true,
  description: ''
})

const rules = {
  name: [{ required: true, message: '请输入规则名称' }],
  ruleType: [{ required: true, message: '请选择规则类型' }],
  priority: [{ required: true, message: '请输入优先级' }],
  onFailure: [{ required: true, message: '请选择失败处理方式' }],
  ruleConfig: [{ required: true, message: '请输入规则配置' }]
}

const isEdit = computed(() => !!props.editingRule)

// 按设备分组的数据点，用于下拉框显示
const groupedDataPoints = computed(() => {
  const groups = new Map<number, { deviceId: number; deviceName: string; points: DataPoint[] }>()
  
  const selectedIds = new Set(form.value.dataPointIds || [])
  const visiblePoints = props.dataPoints.filter(point =>
    form.value.deviceId !== null
      ? point.deviceId === form.value.deviceId
      : selectedIds.has(point.id)
  )

  visiblePoints.forEach(point => {
    if (!groups.has(point.deviceId)) {
      const device = props.devices.find(d => d.id === point.deviceId)
      groups.set(point.deviceId, {
        deviceId: point.deviceId,
        deviceName: device?.name || '未绑定设备',
        points: []
      })
    }
    groups.get(point.deviceId)!.points.push(point)
  })
  
  return Array.from(groups.values())
})

watch(
  () => form.value.deviceId,
  (deviceId) => {
    const selectedDeviceId = deviceId ?? null
    emit('device-change', selectedDeviceId)
    if (selectedDeviceId === null) {
      form.value.dataPointIds = []
      return
    }
    form.value.dataPointIds = (form.value.dataPointIds || [])
      .filter(id => props.dataPoints.some(point => point.id === id && point.deviceId === selectedDeviceId))
  }
)

const resetForm = () => {
  form.value = {
    name: '',
    ruleType: 2,
    deviceId: null,
    dataPointIds: [],
    priority: 100,
    ruleConfig: '{}',
    onFailure: 0,
    defaultValue: null,
    isEnabled: true,
    description: ''
  }
  formRef.value?.clearValidate()
}

// 监听编辑规则变化，填充表单
watch(
  () => props.editingRule,
  (rule) => {
    if (rule) {
      form.value = {
        name: rule.name,
        ruleType: rule.ruleType,
        deviceId: rule.deviceId ?? null,
        dataPointIds: rule.dataPointIds || [],
        priority: rule.priority,
        ruleConfig: rule.ruleConfig,
        onFailure: rule.onFailure,
        defaultValue: rule.defaultValue,
        isEnabled: rule.isEnabled,
        description: rule.description || ''
      }
    } else {
      resetForm()
    }
  },
  { immediate: true }
)

const handleSubmit = async () => {
  await formRef.value?.validate()
  emit('submit', { ...form.value })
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
.form-tip {
  font-size: 12px;
  color: var(--text-muted);
  margin-top: 5px;

  .el-link {
    color: var(--cyan);
  }
}
</style>
