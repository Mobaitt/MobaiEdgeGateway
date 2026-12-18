<template>
  <div class="channels-view page-enter">
    <PageHeader title="发送通道" desc="配置数据发送目标及数据点绑定关系">
      <el-button class="eg-primary-action" type="primary" :icon="Plus" @click="openCreate">新增通道</el-button>
    </PageHeader>

    <div class="toolbar eg-toolbar-surface">
      <el-input v-model="searchText" placeholder="搜索通道名称 / 编码..." prefix-icon="Search" clearable class="search-input" />
      <el-select v-model="filterProtocol" placeholder="全部协议" clearable class="protocol-filter">
        <el-option v-for="o in SendProtocolOptions" :key="o.value" :label="o.label" :value="o.value" />
      </el-select>
      <el-button class="eg-circle-action" :icon="Refresh" circle title="刷新数据" :loading="loading" @click="fetchChannels" />
      <span class="total-hint mono">共 {{ filteredChannels.length }} 条通道</span>
    </div>

    <div class="channels-scroll" role="region" aria-label="发送通道卡片列表" tabindex="0">
    <!-- 通道卡片列表 -->
    <div v-loading="loading" class="channels-grid management-grid">
      <div
        v-for="ch in filteredChannels" :key="ch.id"
        class="channel-card management-card"
        :class="{ disabled: !ch.isEnabled }"
      >
        <!-- 卡片顶部 -->
        <div class="card-head">
          <div class="status-indicator">
            <div class="pulse-dot" :class="channelStatusClass(ch)" />
            <span class="status-text">{{ channelIngressLabel(ch) }}</span>
            <span v-if="ch.isEnabled && ch.transportState && !['NotReported', 'Unknown', 'NotPrepared'].includes(ch.transportState)" class="transport-status">
              {{ channelTransportLabel(ch.transportState) }}
            </span>
          </div>

            <el-switch
              :model-value="ch.isEnabled"
              size="small" active-color="#38dcc4"
              @change="handleToggle(ch)"
            />
        </div>

        <!-- 通道信息 -->
        <div class="card-body">
          <div class="card-title">{{ ch.name }}</div>
          <div class="card-code mono">{{ ch.code }}</div>
          <div class="card-protocol">
            <el-tag class="card-protocol-tag" size="small">{{ ch.protocol }}</el-tag>
          </div>
          <div class="card-address mono">
            <el-icon size="12"><Link /></el-icon>
            {{ ch.endpoint }}
          </div>
          <div v-if="ch.description" class="card-description">{{ ch.description }}</div>
          <div v-if="ch.configurationErrorCode && ch.isEnabled" class="channel-runtime-error" role="alert" :title="ch.configurationError">
            {{ ch.configurationErrorCode }}：{{ ch.configurationError }}
          </div>
          <div v-else-if="ch.lastError && ch.isEnabled" class="channel-runtime-error" :title="ch.lastError">{{ ch.lastError }}</div>
          <div v-if="operationStatuses[ch.id]" class="channel-operation-status" :class="`state-${operationStatuses[ch.id].status.toLowerCase()}`">
            <span>{{ operationStatusLabel(operationStatuses[ch.id]) }}</span>
            <span class="operation-runtime">运行态：{{ operationStatuses[ch.id].runtimeWorkerState || '未知' }} / {{ operationStatuses[ch.id].runtimeTransportState || '未知' }}</span>
            <span v-if="operationStatuses[ch.id].lastFailure" class="operation-error">{{ operationStatuses[ch.id].lastFailure }}</span>
            <el-button
              v-if="operationStatuses[ch.id].status === 'NeedsAttention'"
              size="small" text type="warning"
              @click="retryOperation(operationStatuses[ch.id].operationId)"
            >核对后重试</el-button>
          </div>
        </div>

        <!-- 卡片底部 -->
        <div class="card-foot">
          <div class="stats-row">
            <div class="stat-item">
              <el-icon size="14"><DataLine /></el-icon>
              <span class="mono dp-count">{{ ch.mappedDataPointCount }}</span>
              <span class="stat-label">数据点</span>
            </div>
          </div>
          <div class="foot-actions">
            <el-button size="small" text title="绑定数据点" aria-label="绑定数据点" @click="goMappings(ch)">
              <el-icon><DataLine /></el-icon>
            </el-button>
            <el-button
              v-if="getChannelLink(ch)"
              size="small"
              text
              class="copy-link-action"
              title="复制链接"
              aria-label="复制链接"
              @click="copyChannelLink(ch)"
            >
              <el-icon><CopyDocument /></el-icon>
            </el-button>
            <el-button size="small" text title="编辑通道" aria-label="编辑通道" @click="openEdit(ch)">
              <el-icon><Edit /></el-icon>
            </el-button>
            <el-button size="small" text type="danger" title="删除通道" aria-label="删除通道" @click="handleDelete(ch)">
              <el-icon><Delete /></el-icon>
            </el-button>
          </div>
        </div>
      </div>

      <AddCard class="channel-card management-card" text="新增通道" @click="openCreate" />
    </div>
    </div>

    <!-- 新增/编辑通道弹窗 -->
    <ChannelDialog
      v-model="dialogVisible"
      :editing-channel="editingChannel"
      :protocol-options="SendProtocolOptions"
      :submitting="submitting"
      @submit="handleSubmit"
      @close="handleDialogClose"
    />
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责发送通道配置、数据发送和点位映射，保持前端交互与网关业务契约一致。
import {computed, onMounted, ref} from 'vue'
import {useRouter} from 'vue-router'
import {ElMessage, ElMessageBox} from 'element-plus'
import {CopyDocument, DataLine, Delete, Edit, Link, Plus, Refresh} from '@element-plus/icons-vue'
import PageHeader from '@/components/PageHeader.vue'
import AddCard from '@/components/AddCard.vue'
import ChannelDialog from '@/dialogs/channel/ChannelDialog.vue'
import {useConfirmDelete} from '@/composables/useConfirmDelete'
import {createChannel, deleteChannel, getChannels, getLatestChannelOperations, toggleChannel, updateChannel} from '@/api/channel'
import {getSendProtocols} from '@/api/enums'
import type {ChannelItem} from '@/types'
import {copyText, getChannelLink} from '@/utils/channelLink'
import {readChannelOperationMutation, type ChannelOperationStatus} from '@/utils/channelOperation'
import {useChannelOperationMonitor} from '@/composables/useChannelOperationMonitor'

const router = useRouter()
const { confirm: confirmDeleteFn } = useConfirmDelete()
const loading = ref(false)
const channels = ref<ChannelItem[]>([])

const channelStatusClass = (channel: ChannelItem) => {
  if (!channel.isEnabled) return 'offline'
  return channel.ingressReady && channel.workerState === 'Running' ? 'online' : 'warning'
}

const channelIngressLabel = (channel: ChannelItem) => {
  if (!channel.isEnabled) return '已禁用'
  if (channel.configurationErrorCode) return '配置不支持'
  if (!channel.ingressReady) return '入口准备中'
  if (channel.workerState === 'Quarantined') return 'Worker 已隔离'
  if (channel.workerState === 'WaitingToRetry') return '等待自动重试'
  if (channel.workerState !== 'Running') return 'Worker 恢复中'
  return '入口就绪'
}

const channelTransportLabel = (state: string) => ({
  Connecting: '连接中',
  Online: '已连接',
  Offline: '传输离线'
} as Record<string, string>)[state] ?? state
const SendProtocolOptions = ref<any[]>([])
const searchText = ref('')
const filterProtocol = ref<number | null>(null)
const filteredChannels = computed(() => {
  const keyword = searchText.value.trim().toLowerCase()
  return channels.value.filter(channel =>
    (!keyword || channel.name.toLowerCase().includes(keyword) || channel.code?.toLowerCase().includes(keyword)) &&
    (filterProtocol.value == null || channel.protocolValue === filterProtocol.value)
  )
})

// 加载发送协议选项
const loadSendProtocols = async () => {
  try {
    const res = await getSendProtocols()
    SendProtocolOptions.value = (res as any).data || []
  } catch (error) {
    console.error('加载发送协议失败:', error)
  }
}

const dialogVisible = ref(false)
const submitting = ref(false)
const editingChannel = ref<ChannelItem | null>(null)

const operationStatusLabel = (status: ChannelOperationStatus) => ({
  PendingApply: '配置已保存，等待运行时应用',
  RetryWaiting: '配置已保存，等待自动恢复',
  Applied: '配置已在运行时生效',
  Superseded: '该变更已被更新配置覆盖',
  NeedsAttention: '运行时应用失败，需要核对后重试'
} as Record<string, string>)[status.status] ?? '正在核对通道变更状态'


const fetchChannels = async () => {
  loading.value = true
  try {
    const res = await getChannels()
    channels.value = ((res as { data?: ChannelItem[] })?.data ?? []) as ChannelItem[]
    try {
      const operationResponse = await getLatestChannelOperations() as { data?: ChannelOperationStatus[] }
      restorePersistedOperations(operationResponse?.data ?? [])
    } catch {
      // 状态接口暂时不可用时保留当前页面中的进度，不把已保存配置误报成运行时成功。
    }
  } finally {
    loading.value = false
  }
}

const {statuses: operationStatuses, observeMutation, restorePersistedOperations, retry: retryOperation} =
  useChannelOperationMonitor(() => { void fetchChannels() })

const openCreate = () => {
  editingChannel.value = null
  dialogVisible.value = true
}

const openEdit = (channel: ChannelItem) => {
  editingChannel.value = channel
  dialogVisible.value = true
}

const handleSubmit = async (data: any) => {
  submitting.value = true
  try {
    if (editingChannel.value) {
      // 编辑模式
      const channelId = editingChannel.value.id
      const response = await updateChannel(channelId, data)
      const mutation = readChannelOperationMutation(response)
      observeMutation(response, channelId)
      ElMessage[mutation && !mutation.applied ? 'warning' : 'success'](
        mutation && !mutation.applied ? '配置已保存，运行时仍在应用' : '通道已更新')
    } else {
      // 创建模式
      await createChannel(data)
      ElMessage.success('通道创建成功')
    }

    dialogVisible.value = false
    fetchChannels()
  } catch (error: any) {
    ElMessage.error(`操作失败：${error.message || '未知错误'}`)
  } finally {
    submitting.value = false
  }
}

const handleDelete = async (channel: ChannelItem) => {
  try {
    await confirmDeleteFn({
      title: '删除通道',
      message: `确定要删除发送通道 "${channel.name}" 吗？删除后无法恢复。`,
      onConfirm: async () => {
        const response = await deleteChannel(channel.id)
        const mutation = readChannelOperationMutation(response)
        observeMutation(response, channel.id)
        if (mutation && !mutation.applied)
          ElMessage.warning('删除配置已提交，旧代际消息仍在清理')
        void fetchChannels()
      },
      successMessage: '通道删除请求已提交'
    })
  } catch (e: unknown) {
    if (e && typeof (e as Error).message === 'string') {
      ElMessage.error(`删除失败：${(e as Error).message}`)
    }
  }
}

const goMappings = (channel: ChannelItem) => {
  router.push({ name: 'Mappings', params: { id: channel.id }, query: { channelName: channel.name } })
}

const copyChannelLink = async (channel: ChannelItem) => {
  const link = getChannelLink(channel)
  if (!link) return

  try {
    await copyText(link)
    ElMessage.success('订阅链接已复制')
  } catch (error: any) {
    ElMessage.error(`复制失败：${error?.message || '浏览器不支持复制'}`)
  }
}

const handleToggle = async (channel: ChannelItem) => {
  const action = channel.isEnabled ? '停用' : '启用'

  try {
    await ElMessageBox.confirm(
      `确定要${action}发送通道 "${channel.name}" 吗？`,
      `${action}通道`,
      {
        type: 'warning',
        confirmButtonText: '确认',
        cancelButtonText: '取消'
      }
    )

    const response = await toggleChannel(channel.id)
    const mutation = readChannelOperationMutation(response)
    observeMutation(response, channel.id)
    if (mutation && !mutation.applied) {
      ElMessage.warning(`${action}配置已保存，运行时仍在应用`)
      void fetchChannels()
      return
    }
    channel.isEnabled = !channel.isEnabled
    ElMessage.success(`通道已${action}`)
  } catch (e: any) {
    if (e !== 'cancel') {
      ElMessage.error(`${action}失败：${e.message || '未知错误'}`)
    }
  }
}

const handleDialogClose = () => {
  editingChannel.value = null
}

onMounted(() => {
  fetchChannels()
  loadSendProtocols()
})
</script>

<style scoped lang="scss">
@use '@/styles/management-card' as cards;
@include cards.management-card;

.channels-view {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  min-width: 0;
  overflow: hidden;
}
.channels-view > :deep(.page-header) { flex: 0 0 auto; margin-bottom: 18px; }
.toolbar {
  display: flex;
  align-items: center;
  flex: 0 0 auto;
  flex-wrap: wrap;
  gap: 12px;
  min-height: 58px;
  min-width: 0;
  margin-bottom: 14px;
  padding: 10px 14px;
}
.search-input { width: 280px; }
.protocol-filter { width: 160px; }
.total-hint { margin-left: auto; font-size: 12px; color: var(--text-muted); }
.channels-scroll {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  overflow-x: hidden;
  overscroll-behavior: contain;
  scrollbar-gutter: stable;
  scrollbar-width: thin;
  scrollbar-color: var(--border-muted) transparent;
  padding: 3px 4px 12px;
}
.channels-scroll:focus-visible { outline: 1px solid var(--cyan); outline-offset: -1px; border-radius: 8px; }
.channel-operation-status {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px 10px;
  margin-top: 10px;
  padding: 8px 10px;
  border: 1px solid color-mix(in srgb, var(--warning) 30%, transparent);
  border-radius: 8px;
  background: color-mix(in srgb, var(--warning) 7%, transparent);
  color: var(--warning);
  font-size: 12px;
}
.channel-operation-status.state-applied { color: var(--success); }
.channel-operation-status .operation-runtime { color: var(--text-muted); font-size: 11px; }
.channel-operation-status .operation-error { flex-basis: 100%; color: var(--text-muted); overflow-wrap: anywhere; }
/* 卡片网格 */




/* 卡片头部 */






/* 卡片主体 */










/* 卡片底部 */







.channel-card.add-card {
  min-height: 310px;
}

@media (max-width: 640px) {
  .search-input, .protocol-filter { width: 100%; }
  .total-hint { width: 100%; margin-left: 0; }
  .channels-grid { gap: 14px; }
  .channel-card { padding: 16px; }
  .foot-actions { margin-left: 0; }
}
</style>
