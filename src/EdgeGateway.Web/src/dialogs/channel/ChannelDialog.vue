<template>
  <el-dialog
    :model-value="modelValue"
    :title="editingChannel ? '编辑发送通道' : '新增发送通道'"
    width="960px"
    append-to-body
    destroy-on-close
    class="app-dialog channel-dialog"
    align-center
    @update:model-value="$emit('update:modelValue', $event)"
    @close="handleClose"
  >
    <el-form ref="formRef" :model="form" :rules="rules" label-position="top" class="channel-form">
      <FormSection title="基本信息" icon="Document" class="channel-section">
        <template #actions>
          <div class="section-toggle"><span>启用通道</span><el-switch v-model="form.isEnabled" aria-label="启用通道" /></div>
        </template>
        <div class="fields-grid">
          <el-form-item label="通道名称" prop="name">
            <el-input v-model="form.name" placeholder="如：云端 MQTT" @blur="handleNameBlur" />
          </el-form-item>
          <el-form-item label="通道编码" prop="code">
            <div class="input-with-btn">
              <el-input v-model="form.code" placeholder="如：CH_MQTT_01" class="input-field" />
              <el-button v-if="!editingChannel" size="small" text class="btn-auto-generate" @click="handleGenerateCode">
                <el-icon><MagicStick /></el-icon>自动生成
              </el-button>
            </div>
          </el-form-item>
        </div>
        <el-form-item label="描述"><el-input v-model="form.description" placeholder="选填，补充通道用途或目标系统" /></el-form-item>
      </FormSection>

      <FormSection title="连接与发送" icon="Connection" class="channel-section">
        <div class="fields-grid">
          <el-form-item label="发送协议" prop="protocol">
            <el-select v-model="form.protocol" placeholder="选择发送协议">
              <el-option v-for="o in protocolOptions" :key="o.value" :label="o.label" :value="o.value" />
            </el-select>
          </el-form-item>
          <el-form-item v-if="form.protocol === 2" label="运行模式">
            <el-radio-group v-model="form.httpMode" class="http-mode-toggle">
              <el-radio-button label="client">主动发送</el-radio-button>
              <el-radio-button label="server">提供数据接口</el-radio-button>
            </el-radio-group>
          </el-form-item>
          <el-form-item v-if="form.protocol === 1" label="消息质量（QoS）">
            <el-select v-model="form.mqttQos">
              <el-option label="0 · 至多一次" :value="0" />
              <el-option label="1 · 至少一次" :value="1" />
              <el-option label="2 · 恰好一次" :value="2" />
            </el-select>
          </el-form-item>
          <el-form-item v-if="form.protocol === 5" label="订阅主题">
            <el-input v-model="form.wsSubscribeTopic" placeholder="device/data" />
          </el-form-item>
        </div>
        <div class="fields-grid">
          <el-form-item label="通道发送周期（ms）">
            <el-input-number v-model="form.sendIntervalMs" :min="0" :max="3600000" :step="1000" controls-position="right" />
          </el-form-item>
          <el-form-item label="单次发送超时（ms）">
            <el-input-number v-model="form.sendTimeoutMs" :min="100" :max="120000" :step="1000" controls-position="right" />
          </el-form-item>
        </div>
        <p class="field-note">周期为 0 时，每个新聚合快照都可发送；超时后该通道记录失败并继续处理后续快照。</p>
        <div class="fields-grid">
          <el-form-item label="离线可靠队列">
            <el-switch v-model="form.enableOfflineStorage" :disabled="!form.enableOfflineStorage && !!reliabilityCapabilityError" active-text="启用" inactive-text="关闭" />
          </el-form-item>
          <el-form-item v-if="form.enableOfflineStorage" label="最大重试次数">
            <el-input-number v-model="form.maxRetries" :min="0" :max="100" controls-position="right" />
          </el-form-item>
        </div>
        <p v-if="reliabilityCapabilityError" class="field-note field-note-error">{{ reliabilityCapabilityError }}。已有队列消息会保留并按状态统计；请修正配置或关闭可靠队列。</p>
        <p v-else-if="form.enableOfflineStorage" class="field-note">遥测先写入本机 SQLite 队列，再按至少一次语义补发；MQTT 的确认来自 Broker，不代表业务系统已处理。远端已接收但本机确认前崩溃时可能重复，请接收端按 MessageId 去重。</p>
        <template v-if="form.protocol !== null">
          <el-form-item v-if="form.protocol !== 5" :label="endpointLabel" prop="endpoint">
            <el-input v-model="form.endpoint" :placeholder="endpointPlaceholder" />
          </el-form-item>
          <el-form-item v-if="isHttpServer" label="访问校验">
            <el-radio-group v-model="form.httpAllowAnonymous" class="http-mode-toggle">
              <el-radio-button :value="false">校验 X-API-Key</el-radio-button>
              <el-radio-button :value="true">不校验</el-radio-button>
            </el-radio-group>
          </el-form-item>
          <div v-if="form.protocol === 1" class="fields-grid">
            <el-form-item label="发布主题"><el-input v-model="form.mqttTopic" placeholder="edge/device/data" /></el-form-item>
            <el-form-item label="客户端 ID"><el-input v-model="form.mqttClientId" placeholder="选填，留空自动生成" /></el-form-item>
          </div>
          <div v-if="isHttpClient" class="fields-grid">
            <el-form-item label="请求方法">
              <el-select v-model="form.httpMethod"><el-option label="POST" value="POST" /><el-option label="PUT" value="PUT" /></el-select>
            </el-form-item>
            <el-form-item label="请求超时（ms）">
              <el-input-number v-model="form.httpTimeout" :min="1000" :max="60000" :step="1000" controls-position="right" />
            </el-form-item>
          </div>
          <el-form-item v-if="channelLink && (form.protocol === 5 || form.endpoint.trim())" :label="form.protocol === 5 ? '订阅链接' : '访问链接'">
            <el-input :model-value="channelLink" readonly class="link-input">
              <template #append><el-button :icon="CopyDocument" title="复制链接" aria-label="复制链接" @click="copyChannelLink" /></template>
            </el-input>
          </el-form-item>
          <p v-if="form.protocol === 4" class="field-note">按 NDJSON 格式逐行追加，路径相对于网关运行目录。</p>
        </template>
      </FormSection>

      <FormSection v-if="hasAuthentication" title="身份认证（可选）" icon="Lock" class="channel-section">
        <div v-if="form.protocol === 1" class="fields-grid">
          <el-form-item label="用户名"><el-input v-model="form.mqttUsername" placeholder="无需认证可留空" autocomplete="off" /></el-form-item>
          <el-form-item label="密码">
            <el-input v-model="form.mqttPassword" type="password" show-password :placeholder="editingChannel?.hasMqttPassword ? '已配置；留空保留现有密码' : '无需认证可留空'" autocomplete="new-password" @input="form.clearMqttPassword = false" />
            <el-checkbox v-if="editingChannel?.hasMqttPassword" v-model="form.clearMqttPassword">清除已保存密码</el-checkbox>
          </el-form-item>
        </div>
        <el-form-item v-else label="Bearer Token">
          <el-input v-model="form.httpToken" type="password" show-password :placeholder="editingChannel?.hasHttpToken ? '已配置；留空保留现有 Token' : '无需认证可留空'" autocomplete="new-password" @input="form.clearHttpToken = false" />
          <el-checkbox v-if="editingChannel?.hasHttpToken" v-model="form.clearHttpToken">清除已保存 Token</el-checkbox>
        </el-form-item>
      </FormSection>
    </el-form>
    <template #footer>
      <el-button @click="handleCancel">取消</el-button>
      <el-button type="primary" :loading="submitting" @click="handleSubmit">{{ editingChannel ? '保存修改' : '创建通道' }}</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责发送通道配置、数据发送和点位映射，保持前端交互与网关业务契约一致。
import { computed, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { CopyDocument, MagicStick } from '@element-plus/icons-vue'
import FormSection from '@/components/FormSection.vue'
import { generateCodeWithTimestamp } from '@/utils/codeGenerate'
import { copyText, getChannelLink } from '@/utils/channelLink'
import type { ChannelItem } from '@/types'

interface ChannelForm {
  name: string
  code: string
  description: string
  protocol: number | null
  endpoint: string
  mqttTopic: string
  mqttClientId: string
  mqttUsername: string
  mqttPassword: string
  clearMqttPassword: boolean
  mqttQos: number
  httpMethod: string
  httpToken: string
  clearHttpToken: boolean
  httpTimeout: number
  httpMode: string
  httpAllowAnonymous: boolean
  wsSubscribeTopic: string
  wsHeartbeatInterval: number
  fileFormat: string
  filePath: string
  sendIntervalMs: number
  sendTimeoutMs: number
  enableOfflineStorage: boolean
  maxRetries: number
  isEnabled: boolean
}

interface Props {
  modelValue: boolean
  editingChannel: ChannelItem | null
  protocolOptions: any[]
  submitting: boolean
}

interface Emits {
  (e: 'update:modelValue', value: boolean): void
  (e: 'submit', data: ChannelForm): void
  (e: 'close'): void
}

const props = withDefaults(defineProps<Props>(), {
  modelValue: false,
  editingChannel: null,
  protocolOptions: () => [],
  submitting: false
})

const emit = defineEmits<Emits>()

const formRef = ref<any>()
const form = ref<ChannelForm>({
  name: '',
  code: '',
  description: '',
  protocol: null,
  endpoint: '',
  mqttTopic: '',
  mqttClientId: '',
  mqttUsername: '',
  mqttPassword: '',
  clearMqttPassword: false,
  mqttQos: 0,
  httpMethod: 'POST',
  httpToken: '',
  clearHttpToken: false,
  httpTimeout: 5000,
  httpMode: 'client',
  httpAllowAnonymous: false,
  wsSubscribeTopic: '',
  wsHeartbeatInterval: 30000,
  fileFormat: 'json',
  filePath: './output/data.json',
  sendIntervalMs: 0,
  sendTimeoutMs: 5000,
  enableOfflineStorage: false,
  maxRetries: 10,
  isEnabled: true
})

const channelLink = computed(() => getChannelLink(form.value))

const copyChannelLink = async () => {
  if (!channelLink.value) return

  try {
    await copyText(channelLink.value)
    ElMessage.success('订阅链接已复制')
  } catch (error: any) {
    ElMessage.error(`复制失败：${error?.message || '浏览器不支持复制'}`)
  }
}

const rules = {
  name: [{ required: true, message: '请输入通道名称' }],
  code: [{ required: true, message: '请输入通道编码' }],
  protocol: [{ required: true, message: '请选择发送协议' }],
  endpoint: [{ required: true, message: '请输入端点地址' }]
}

const resetForm = () => {
  form.value = {
    name: '',
    code: '',
    description: '',
    protocol: null,
    endpoint: '',
    mqttTopic: '',
    mqttClientId: '',
    mqttUsername: '',
    mqttPassword: '',
    clearMqttPassword: false,
    mqttQos: 0,
    httpMethod: 'POST',
    httpToken: '',
    clearHttpToken: false,
    httpTimeout: 5000,
    httpMode: 'client',
    httpAllowAnonymous: false,
    wsSubscribeTopic: '',
    wsHeartbeatInterval: 30000,
    fileFormat: 'json',
    filePath: './output/data.json',
    sendIntervalMs: 0,
    sendTimeoutMs: 5000,
    enableOfflineStorage: false,
    maxRetries: 10,
    isEnabled: true
  }
  formRef.value?.clearValidate()
}

// 监听编辑通道变化，填充表单
watch(
  () => props.editingChannel,
  (channel) => {
    if (channel) {
      form.value = {
        name: channel.name,
        code: channel.code,
        description: channel.description || '',
        protocol: channel.protocolValue,
        endpoint: channel.endpoint,
        mqttTopic: channel.mqttTopic || '',
        mqttClientId: channel.mqttClientId || '',
        mqttUsername: channel.mqttUsername || '',
        mqttPassword: '',
        clearMqttPassword: false,
        mqttQos: channel.mqttQos ?? 0,
        httpMethod: channel.httpMethod || 'POST',
        httpToken: '',
        clearHttpToken: false,
        httpTimeout: channel.httpTimeout ?? 5000,
        httpMode: channel.httpMode || 'client',
        httpAllowAnonymous: channel.httpAllowAnonymous ?? false,
        wsSubscribeTopic: channel.wsSubscribeTopic || '',
        wsHeartbeatInterval: channel.wsHeartbeatInterval ?? 30000,
        fileFormat: channel.fileFormat || 'json',
        filePath: channel.filePath || './output/data.json',
        sendIntervalMs: channel.sendIntervalMs ?? 0,
        sendTimeoutMs: channel.sendTimeoutMs ?? 5000,
        enableOfflineStorage: channel.enableOfflineStorage ?? false,
        maxRetries: channel.maxRetries ?? 10,
        isEnabled: channel.isEnabled
      }
    } else {
      // 新增模式，重置表单
      resetForm()
    }
  },
  { immediate: true }
)

const isHttpClient = computed(() => form.value.protocol === 2 && form.value.httpMode === 'client')
const isHttpServer = computed(() => form.value.protocol === 2 && form.value.httpMode === 'server')
const reliabilityCapabilityError = computed(() => {
  if (form.value.protocol === 1 && ![1, 2].includes(form.value.mqttQos)) return 'MQTT 离线可靠队列要求 QoS 1 或 2'
  if (form.value.protocol === 2 && form.value.httpMode !== 'client') return 'HTTP 服务端模式没有远端发送确认，不能启用离线可靠队列'
  if (form.value.protocol === 3) return 'Kafka 发送策略未提供可验证的可靠确认能力'
  if (form.value.protocol === 5) return 'WebSocket 主题广播没有应用层 ACK，不能使用离线可靠队列'
  return ''
})
const hasAuthentication = computed(() => form.value.protocol === 1 || isHttpClient.value)
const endpointLabel = computed(() => {
  if (form.value.protocol === 1) return 'MQTT 服务器'
  if (form.value.protocol === 4) return '保存路径'
  if (isHttpServer.value) return '访问路径'
  return '目标地址'
})
const endpointPlaceholder = computed(() => {
  if (form.value.protocol === 1) return 'mqtt://192.168.1.10:1883'
  if (form.value.protocol === 4) return './output/data.json'
  if (isHttpServer.value) return '如：device-data'
  return 'https://api.example.com/data/upload'
})

const handleNameBlur = () => {
  if (!form.value.code && form.value.name?.trim()) {
    form.value.code = generateCodeWithTimestamp(form.value.name, 'CH')
  }
}

const handleGenerateCode = () => {
  if (!form.value.name?.trim()) {
    ElMessage.warning('请先输入通道名称')
    return
  }
  form.value.code = generateCodeWithTimestamp(form.value.name, 'CH')
  ElMessage.success('通道编码已生成')
}

const handleSubmit = async () => {
  if (form.value.protocol === 5) form.value.endpoint = '/ws'
  if (form.value.protocol === 4) { form.value.filePath = form.value.endpoint; form.value.fileFormat = 'json' }
  await formRef.value?.validate()
  emit('submit', { ...form.value, httpAllowAnonymous: isHttpServer.value && form.value.httpAllowAnonymous })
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
@use '@/styles/configuration-dialog' as config;
.channel-form { @include config.form-layout; }
.fields-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 20px; }
.section-toggle { display: flex; align-items: center; gap: 10px; color: var(--text-secondary); font-size: 12px; font-weight: 400; }
.http-mode-toggle {
  display: inline-flex;
  gap: 3px;
  padding: 3px;
  border: 1px solid var(--border-subtle);
  border-radius: 9px;
  background: var(--bg-base);
}
.http-mode-toggle :deep(.el-radio-button__inner) {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  height: 30px;
  line-height: 1;
  vertical-align: middle;
  padding: 0 14px;
  border: 0 !important;
  outline: none !important;
  border-radius: 6px;
  background: transparent !important;
  box-shadow: none !important;
  color: var(--text-secondary);
  transition: color .16s ease, background-color .16s ease;
}
.http-mode-toggle :deep(.el-radio-button:first-child .el-radio-button__inner),
.http-mode-toggle :deep(.el-radio-button:last-child .el-radio-button__inner) { border-radius: 6px; }
.http-mode-toggle :deep(.el-radio-button__inner:hover) {
  color: var(--text-primary);
  background: var(--bg-hover) !important;
}
.http-mode-toggle :deep(.el-radio-button.is-active .el-radio-button__inner) {
  border: 0 !important;
  outline: none !important;
  background: var(--cyan-dim) !important;
  box-shadow: inset 0 0 0 1px var(--border-accent) !important;
  color: var(--cyan) !important;
  font-weight: 600;
}
.http-mode-toggle :deep(.el-radio-button__original-radio:focus-visible + .el-radio-button__inner) {
  outline: none !important;
  box-shadow: inset 0 0 0 1px var(--cyan) !important;
}
.input-with-btn { display: flex; align-items: center; gap: 8px; width: 100%; }
.input-field { flex: 1; min-width: 0; }
.btn-auto-generate { flex-shrink: 0; }
.field-note { margin: -4px 0 14px; font-size: 12px; color: var(--text-muted); line-height: 1.6; }
.field-note-error { color: var(--danger, #f56c6c); }
.link-input :deep(.el-input__inner) { font-family: var(--font-mono); font-size: 12px; }
.link-input :deep(.el-input-group__append) {
  width: 48px;
  min-width: 48px;
  padding: 0 4px;
  border: 0 !important;
  border-left: 0 !important;
  border-radius: 0;
  background: transparent !important;
  box-shadow: none !important;
}
.link-input :deep(.el-input-group__append .el-button) {
  width: 38px;
  min-width: 0;
  margin: 0 !important;
  flex: 0 0 38px;
  height: 30px;
  padding: 0;
  border: 0 !important;
  border-radius: 6px;
  background: rgba(66, 153, 225, .07) !important;
  box-shadow: none !important;
  color: var(--text-muted) !important;
}
.link-input :deep(.el-input-group__append .el-button:hover) {
  background: var(--bg-hover) !important;
  color: var(--cyan) !important;
}
@media (max-width: 600px) { .fields-grid { grid-template-columns: 1fr; gap: 0; } }
</style>

<style lang="scss">
@use '@/styles/configuration-dialog' as config;
.channel-dialog.el-dialog { @include config.shell; }
</style>
