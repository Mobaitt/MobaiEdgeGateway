<template>
  <div class="devices-view page-enter">
    <PageHeader title="设备管理" desc="管理边缘采集设备及其通信配置">
      <el-button class="eg-primary-action" type="primary" :icon="Plus" @click="openCreate">新增设备</el-button>
    </PageHeader>

    <div class="toolbar eg-toolbar-surface">
      <el-input
        v-model="searchText"
        placeholder="搜索设备名称 / 编码..."
        prefix-icon="Search"
        clearable
        style="width: 280px"
      />
      <el-select v-model="filterProtocol" placeholder="全部协议" clearable style="width: 160px">
        <el-option
          v-for="o in CollectionProtocolOptions"
          :key="o.value"
          :label="o.label"
          :value="o.value"
        />
      </el-select>
      <el-button class="eg-circle-action" :icon="Refresh" circle title="刷新数据" @click="manualRefresh" />
      <span class="total-hint mono">共 {{ filteredDevices.length }} 台设备</span>
    </div>

    <div class="devices-scroll" role="region" aria-label="设备卡片列表" tabindex="0">
    <div class="devices-grid management-grid">
      <div
        v-for="device in filteredDevices"
        :key="device.id"
        class="device-card management-card"
        :class="{ disabled: !device.isEnabled }"
      >
        <div class="card-head">
          <div class="status-indicator">
            <div class="pulse-dot" :class="getStatusClass(device)" />
            <span class="status-text">{{ getStatusText(device) }}</span>
          </div>
          <span v-if="device.lastError" class="runtime-error">{{ device.lastError }}</span>
          <el-switch
            :model-value="device.isEnabled"
            size="small"
            active-color="#38dcc4"
            @change="toggleDevice(device)"
          />
        </div>

        <div class="card-body">
          <div class="card-title">{{ device.name }}</div>
          <div class="card-code mono">{{ device.code }}</div>
          <div class="card-protocol">
            <el-tag class="card-protocol-tag" size="small">
              {{ device.protocolValue === 1 ? (device.modbusMode === 1 ? 'Modbus RTU' : 'Modbus TCP') : device.protocol }}
            </el-tag>
          </div>
          <div class="card-address mono">
            <el-icon size="12"><Location /></el-icon>
            {{ device.address }}{{ device.protocolValue === 1 && device.modbusMode === 1 ? ` · ${getModbusSerialFrame(device)}` : device.port ? `:${device.port}` : '' }}
          </div>
          <div class="device-runtime">
            <span class="runtime-label">运行状态</span>
            <span class="runtime-value">{{ device.runtimeStatusMessage || '未运行' }}</span>
          </div>
          <div v-if="device.currentReconnectRound" class="device-runtime">
            <span class="runtime-label">重连进度</span>
            <span class="runtime-value">
              第 {{ device.currentReconnectRound }} 轮
              <template v-if="device.currentReconnectAttempt">
                / 第 {{ device.currentReconnectAttempt }} 次
              </template>
            </span>
          </div>
          <div v-if="device.lastReadAt" class="device-runtime">
            <span class="runtime-label">最后读取</span>
            <span class="runtime-value">{{ formatDateTime(device.lastReadAt) }}</span>
          </div>
          <div v-if="device.description" class="card-description">{{ device.description }}</div>
        </div>

        <div class="card-foot">
          <div class="stats-row">
            <div class="stat-item">
              <el-icon size="14"><Timer /></el-icon>
              <span class="mono">{{ formatInterval(device.pollingIntervalMs) }}</span>
            </div>
            <div class="stat-item">
              <el-icon size="14"><DataLine /></el-icon>
              <span class="mono dp-count">{{ device.dataPointCount }}</span>
              <span class="stat-label">数据点</span>
            </div>
            <div class="stat-item" v-if="typeof device.readFailureRatePercent === 'number'">
              <span class="mono">{{ Number(device.readFailureRatePercent || 0).toFixed(0) }}%</span>
              <span class="stat-label">失败率</span>
            </div>
          </div>
          <div class="foot-actions">
            <el-button size="small" text title="管理数据点" aria-label="管理数据点" @click="goDataPoints(device)">
              <el-icon><DataLine /></el-icon>
            </el-button>
            <el-button size="small" text title="编辑设备" aria-label="编辑设备" @click="openEdit(device)">
              <el-icon><Edit /></el-icon>
            </el-button>
            <el-button size="small" text type="danger" title="删除设备" aria-label="删除设备" @click="confirmDelete(device)">
              <el-icon><Delete /></el-icon>
            </el-button>
          </div>
        </div>
      </div>

      <AddCard class="device-card management-card" text="新增设备" @click="openCreate" />
    </div>
    </div>

    <DeviceDialog
      v-model="dialogVisible"
      :editing-device="editingDevice"
      :protocol-options="CollectionProtocolOptions"
      :driver-definitions="driverDefinitions"
      :submitting="submitting"
      @submit="handleSubmit"
      @close="handleDialogClose"
    />
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责设备登记、通信配置和运行状态管理，保持前端交互与网关业务契约一致。
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { DataLine, Delete, Edit, Location, Plus, Refresh, Timer } from '@element-plus/icons-vue'
import PageHeader from '@/components/PageHeader.vue'
import AddCard from '@/components/AddCard.vue'
import DeviceDialog from '@/dialogs/device/DeviceDialog.vue'
import { useConfirmDelete } from '@/composables/useConfirmDelete'
import { createDevice, deleteDevice, getDevices, toggleDevice as apiToggle, updateDevice } from '@/api/device'
import { getCollectionProtocols } from '@/api/enums'
import { getDrivers } from '@/api/drivers'
import { formatInterval } from '@/api/constants'
import type { DeviceItem, DriverDefinitionItem } from '@/types'

const router = useRouter()
const { confirm: confirmDeleteFn } = useConfirmDelete()
const devices = ref<DeviceItem[]>([])
const CollectionProtocolOptions = ref<any[]>([])
const driverDefinitions = ref<DriverDefinitionItem[]>([])

const searchText = ref('')
const filterProtocol = ref<number | null>(null)
const dialogVisible = ref(false)
const editingDevice = ref<DeviceItem | null>(null)
const submitting = ref(false)
const autoRefreshEnabled = ref(true)
const refreshing = ref(false)

let refreshTimer: number | null = null
const REFRESH_INTERVAL = 3000

const loadCollectionProtocols = async () => {
  try {
    const res = await getCollectionProtocols()
    CollectionProtocolOptions.value = (res as any).data || []
  } catch (error) {
    console.error('加载采集协议失败:', error)
  }
}

const loadDrivers = async () => {
  try {
    const res = await getDrivers()
    driverDefinitions.value = (res as { data?: DriverDefinitionItem[] }).data ?? []
  } catch (error) {
    console.error('加载南向驱动配置失败:', error)
  }
}

function resolveProtocolValue(device: DeviceItem): number | null {
  const d = device as any
  if (typeof d.protocolValue === 'number') return d.protocolValue
  if (typeof d.protocol === 'number') return d.protocol
  if (typeof d.protocol === 'string') {
    const opt = CollectionProtocolOptions.value.find((o) => o.label === d.protocol)
    return opt ? opt.value : null
  }
  return null
}

const filteredDevices = computed(() => {
  const filterVal = filterProtocol.value
  return devices.value.filter((device) => {
    const matchText =
      !searchText.value ||
      device.name.includes(searchText.value) ||
      (device.code && device.code.includes(searchText.value))
    const deviceProtocolNum = resolveProtocolValue(device)
    const matchProtocol = !filterVal || deviceProtocolNum === filterVal
    return matchText && matchProtocol
  })
})

const getModbusSerialFrame = (device: DeviceItem) => {
  const parity = device.modbusParity === 1 ? 'E' : device.modbusParity === 2 ? 'O' : 'N'
  return `${device.modbusBaudRate ?? 9600} ${device.modbusDataBits ?? 8}${parity}${device.modbusStopBits ?? 1}`
}



const fetchDevices = async () => {
  try {
    const res = await getDevices()
    devices.value = ((res as { data?: DeviceItem[] })?.data ?? []) as DeviceItem[]
  } catch {
    // 静默失败，后续自动刷新会重试
  }
}

const startAutoRefresh = () => {
  if (!autoRefreshEnabled.value) return
  refreshTimer = window.setInterval(async () => {
    if (refreshing.value) return
    refreshing.value = true
    try {
      await fetchDevices()
    } catch (error) {
      console.error('自动刷新失败:', error)
    } finally {
      refreshing.value = false
    }
  }, REFRESH_INTERVAL)
}

const stopAutoRefresh = () => {
  if (refreshTimer) {
    clearInterval(refreshTimer)
    refreshTimer = null
  }
}

const manualRefresh = async () => {
  refreshing.value = true
  try {
    await fetchDevices()
    ElMessage.success('数据已刷新')
  } catch {
    ElMessage.error('刷新失败')
  } finally {
    refreshing.value = false
  }
}

const openCreate = async () => {
  if (driverDefinitions.value.length === 0) await loadDrivers()
  editingDevice.value = null
  dialogVisible.value = true
}

const openEdit = async (row: DeviceItem) => {
  if (driverDefinitions.value.length === 0) await loadDrivers()
  editingDevice.value = row
  dialogVisible.value = true
}

const handleSubmit = async (data: any) => {
  submitting.value = true
  try {
    if (editingDevice.value) {
      await updateDevice(editingDevice.value.id, data)
      ElMessage.success('设备更新成功')
    } else {
      await createDevice(data)
      ElMessage.success('设备创建成功')
    }
    dialogVisible.value = false
    await fetchDevices()
  } catch (error: any) {
    ElMessage.error(`操作失败：${error.message || '未知错误'}`)
  } finally {
    submitting.value = false
  }
}

const confirmDelete = (row: DeviceItem) => {
  confirmDeleteFn({
    message: `确定要删除设备“${row.name}”吗？此操作将同时移除相关数据点和映射关系。`,
    onConfirm: async () => {
      await deleteDevice(row.id)
      await fetchDevices()
    }
  })
}

const toggleDevice = async (row: DeviceItem) => {
  try {
    await apiToggle(row.id)
    row.isEnabled = !row.isEnabled
    ElMessage.success(row.isEnabled ? '设备已启用' : '设备已禁用')
    await fetchDevices()
  } catch (e: any) {
    ElMessage.error(`操作失败：${e.message || '未知错误'}`)
  }
}

const goDataPoints = (row: DeviceItem) => {
  router.push({ name: 'DataPoints', params: { id: row.id }, query: { deviceName: row.name } })
}

const handleDialogClose = () => {
  editingDevice.value = null
}

const getStatusClass = (device: DeviceItem) => {
  if (!device.isEnabled) return 'offline'

  switch (device.runtimeStatus) {
    case 'running':
      return 'online'
    case 'reconnecting':
      return 'warning'
    case 'warning':
    case 'error':
      return 'error'
    default:
      return device.isConnected ? 'online' : 'offline'
  }
}

const getStatusText = (device: DeviceItem) => {
  if (!device.isEnabled) return '已禁用'

  switch (device.runtimeStatus) {
    case 'running':
      return '运行中'
    case 'reconnecting':
      return '重连中'
    case 'warning':
      return '异常告警'
    case 'error':
      return '连接异常'
    default:
      return device.runtimeStatusMessage || '未运行'
  }
}

const formatDateTime = (value?: string | null) => {
  if (!value) return '-'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return `${date.toLocaleDateString()} ${date.toLocaleTimeString()}`
}

onMounted(() => {
  fetchDevices()
  loadCollectionProtocols()
  loadDrivers()
  startAutoRefresh()
})

onUnmounted(() => {
  stopAutoRefresh()
})
</script>

<style scoped lang="scss">
@use '@/styles/management-card' as cards;
@include cards.management-card;

.devices-view {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  min-width: 0;
  overflow: hidden;
}

.devices-view > :deep(.page-header) {
  flex: 0 0 auto;
  margin-bottom: 18px;
}

.devices-scroll {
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

.devices-scroll:focus-visible {
  outline: 1px solid var(--cyan);
  outline-offset: -1px;
  border-radius: 8px;
}

.toolbar {
  flex: 0 0 auto;
  display: flex;
  align-items: center;
  gap: 12px;
  min-height: 58px;
  min-width: 0;
  margin-bottom: 14px;
  padding: 10px 14px;
  flex-wrap: wrap;
}

.total-hint {
  font-size: 12px;
  color: var(--text-muted);
  margin-left: auto;
}























.device-runtime {
  display: flex;
  gap: 8px;
  font-size: 12px;
  line-height: 1.5;
}

.runtime-label {
  color: var(--text-muted);
  flex: 0 0 64px;
}

.runtime-value {
  color: var(--text-secondary);
  word-break: break-all;
}

.card-head {
  gap: 8px;
}

.card-head > .status-indicator,
.card-head > .el-switch {
  flex: none;
}

.runtime-error {
  flex: 1 1 0;
  min-width: 0;
  overflow: hidden;
  color: #ef6b73;
  font-size: 12px;
  line-height: 1.5;
  text-overflow: ellipsis;
  white-space: nowrap;
}















.device-card.add-card {
  min-height: 310px;
}

@media (max-width: 640px) {
  .toolbar > .el-input,
  .toolbar > .el-select { width: 100% !important; }
  .total-hint { width: 100%; margin-left: 0; }
  .devices-grid { gap: 14px; }
  .device-card { padding: 16px; }
  .card-foot { flex-direction: column; }
  .foot-actions { margin-left: 0; }
}
</style>
