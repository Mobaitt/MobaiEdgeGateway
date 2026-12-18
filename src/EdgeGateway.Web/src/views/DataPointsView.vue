<template>
  <div class="datapoints-view page-content page-enter">
    <div class="page-header">
      <div class="header-left">
        <el-button :icon="ArrowLeft" class="back-btn" @click="router.back()">返回设备列表</el-button>
        <div class="title-block">
          <h1 class="page-title">数据点管理</h1>
          <div class="device-tag mono">{{ route.query.deviceName || `设备 #${route.params.id}` }}</div>
          <el-tag v-if="deviceEnabled" size="small" type="success">采集中</el-tag>
          <el-tag v-else size="small" type="info">已停止</el-tag>
        </div>
      </div>
    </div>

    <div class="stats-bar">
      <div class="stat-item">
        <span class="s-num mono">{{ pagination.total }}</span>
        <span class="s-label">总点位</span>
      </div>
      <div class="stat-item">
        <span class="s-num mono success">{{ enabledCount }}</span>
        <span class="s-label">已启用</span>
      </div>
      <div class="stat-item">
        <span class="s-num mono muted">{{ pagination.total - enabledCount }}</span>
        <span class="s-label">已禁用</span>
      </div>
      <div class="stat-item tail">
        <span class="s-num mono cyan">{{ lastUpdateTime ? formatDateTime(lastUpdateTime) : '-' }}</span>
        <span class="s-label">最后更新</span>
      </div>
    </div>

    <div class="main-content">
      <div class="toolbar eg-toolbar-surface">
        <div class="toolbar-left">
          <el-input
            v-model="searchText"
            placeholder="搜索 Tag / 名称 / 地址..."
            clearable
            style="width: 280px"
            @change="handleFilterChange"
          />
          <el-select v-model="filterDataType" clearable placeholder="数据类型" style="width: 140px" @change="handleFilterChange">
            <el-option v-for="item in DataValueTypeOptions" :key="item.value" :label="item.label" :value="item.value" />
          </el-select>
          <el-select v-model="filterQuality" clearable placeholder="数据质量" style="width: 140px">
            <el-option label="Good" value="Good" />
            <el-option label="Bad" value="Bad" />
            <el-option label="Uncertain" value="Uncertain" />
            <el-option label="Rejected" value="Rejected" />
          </el-select>

        </div>
        <div class="toolbar-right">
          <el-button class="eg-circle-action" :icon="Refresh" circle :loading="refreshing" @click="refreshData" />
          <el-button type="primary" :icon="Plus" @click="openCreate">新增数据点</el-button>
          <el-dropdown trigger="click" @command="handleCsvCommand">
            <el-button :icon="Download" :loading="csvBusy">导入 / 导出</el-button>
            <template #dropdown>
              <el-dropdown-menu>
                <el-dropdown-item command="export">导出全部点位 CSV</el-dropdown-item>
                <el-dropdown-item command="import">导入点位 CSV</el-dropdown-item>
                <el-dropdown-item command="template">下载导入模板</el-dropdown-item>
              </el-dropdown-menu>
            </template>
          </el-dropdown>
          <input ref="csvInput" class="csv-file-input" type="file" accept=".csv,text/csv" @change="handleCsvFile" />
          <el-button class="template-action" @click="saveAsTemplate" :disabled="normalDataPointCount === 0">保存为模板</el-button>
          <el-select
            v-model="selectedTemplateId"
            class="template-select"
            placeholder="套用模板"
            :disabled="templates.length === 0"
            popper-class="datapoints-dropdown-popper"
            @change="handleTemplateSelection"
          >
            <el-option v-for="template in templates" :key="template.id" :label="template.name" :value="template.id">
              <span class="template-option-name">{{ template.name }}</span>
              <span class="template-option-count">{{ template.pointCount }} 点</span>
            </el-option>
          </el-select>
        </div>
      </div>

      <div class="table-wrap">
        <DataPointTable
          :data="filteredDataPoints"
          :loading="loading"
          :device-enabled="deviceEnabled"
          :realtime-data="realtimeData"
          :pending-control-commands="pendingControlCommands"
          :page="pagination.page"
          :page-size="pagination.pageSize"
          :total="pagination.total"
          :get-data-type-label="getDataTypeLabel"
          :format-row-value="formatRowValue"
          :get-quality-class="getQualityClass"
          @toggle-data-point="handleTableToggleDataPoint"
          @control="openControl"
          @diagnose="openDiagnostic"
          @edit="handleTableEdit"
          @delete="handleTableDelete"
          @size-change="handleTableSizeChange"
          @page-change="handleTablePageChange"
        />
      </div>
    </div>

    <DataPointDialog
      v-model="dialogVisible"
      :editing-data-point="editingDataPoint"
      :device-code="deviceCode"
      :device-protocol="deviceProtocol"
      :data-type-options="DataValueTypeOptions"
      :submitting="submitting"
      @submit="handleSubmit"
      @close="handleDialogClose"
    />

    <DataPointDiagnosticDialog
      v-model="diagnosticVisible"
      :device-id="deviceId"
      :point="diagnosticPoint"
      :pending-control-command="diagnosticPendingControlCommand"
      @acknowledge-pending-command="acknowledgePendingControlCommand"
    />

    <DataPointControlDialog
      v-model="controlDialogVisible"
      :data-point="controllingDataPoint"
      :current-value="controllingCurrentValue"
      :submitting="controlSubmitting"
      @submit="handleControlSubmit"
      @close="handleControlClose"
    />
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowLeft, Download, Plus, Refresh } from '@element-plus/icons-vue'
import {
  createDataPoint,
  controlDataPoint,
  deleteDataPoint,
  getDataPoints,
  getDataPointsPaged,
  getControlCommandStatus,
  getDevice,
  getDeviceRealtimeData,
  importDataPoints as apiImportDataPoints,
  toggleDataPoint as apiToggleDataPoint,
  updateDataPoint
} from '@/api/device'
import { getDataValueTypes } from '@/api/enums'
import { getCurrentUser } from '@/api/auth'
import { getGatewayStatus } from '@/api/gateway'
import { modbusDataTypes, modbusByteOrders, isModbusBitTable } from '@/utils/modbusFormat'
import { CollectionProtocol, formatDateTime } from '@/api/constants'
import type { DataPointItem, DataPointTemplateItem, RealtimeDataItem } from '@/types'
import {
  clearPendingControlCommand,
  controlCommandIdentity,
  controlTargetText,
  findPendingControlCommand,
  isCurrentControlCommand,
  pruneControlCommandRegistry,
  readControlCommandRegistry,
  reuseOrCreateControlCommand,
  savePendingControlCommand,
  updatePendingControlCommand
} from '@/utils/controlCommand'
import type { PendingControlCommand } from '@/utils/controlCommand'
import { applyDataPointTemplate, createDataPointTemplateFromDevice, getDataPointTemplates } from '@/api/dataPointTemplate'
import DataPointDialog from '@/dialogs/dataPoint/DataPointDialog.vue'
import DataPointDiagnosticDialog from '@/dialogs/dataPoint/DataPointDiagnosticDialog.vue'
import DataPointControlDialog from '@/dialogs/dataPoint/DataPointControlDialog.vue'
import DataPointTable from '@/components/DataPointTable.vue'
import { createDataPointImportTemplate, downloadCsv, exportDataPointsCsv, parseDataPointsCsv } from '@/utils/dataPointCsv'

type DataPointForm = {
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
  modbusSlaveId: number
  modbusByteOrder: number
  registerLength: number
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
}

const route = useRoute()
const router = useRouter()
const deviceId = computed(() => Number(route.params.id))

const DataValueTypeOptions = ref<any[]>([])
const loading = ref(false)
const refreshing = ref(false)
const dataPoints = ref<DataPointItem[]>([])
const deviceEnabled = ref(false)
const deviceCode = ref('')
const deviceProtocol = ref<number | null>(null)
const searchText = ref('')
const filterDataType = ref<number | null>(null)
const filterQuality = ref<string | null>(null)
const lastUpdateTime = ref<Date | null>(null)
const realtimeData = ref<Record<string, RealtimeDataItem>>({})
let realtimeTimer: number | null = null

const pagination = ref({
  page: 1,
  pageSize: 50,
  total: 0
})

const dialogVisible = ref(false)
const submitting = ref(false)
const editingDataPoint = ref<DataPointItem | null>(null)

const diagnosticVisible = ref(false)
const diagnosticPoint = ref<DataPointItem | null>(null)
const diagnosticPendingControlCommand = ref<PendingControlCommand | null>(null)
const openDiagnostic = (point: DataPointItem) => {
  diagnosticPoint.value = point
  const command = pendingControlCommands.value[point.id]
  diagnosticPendingControlCommand.value = command && ['Unknown', 'Mismatch', 'Expired'].includes(command.state) ? command : null
  diagnosticVisible.value = true
}
const controlDialogVisible = ref(false)
const controllingDataPoint = ref<DataPointItem | null>(null)
const controlSubmitting = ref(false)
const pendingControlCommand = ref<PendingControlCommand | null>(null)
const pendingControlCommands = ref<Record<number, PendingControlCommand>>({})
const controlRegistryScope = ref<{ gatewayId: string; username: string } | null>(null)
const templates = ref<DataPointTemplateItem[]>([])
const selectedTemplateId = ref<number | null>(null)
const csvInput = ref<HTMLInputElement | null>(null)
const csvBusy = ref(false)

const enabledCount = ref(0)
const normalDataPointCount = computed(() => dataPoints.value.length)

// 从当前用户隔离的会话登记中构建点位状态索引，让命令提示贴近对应点位显示。
const refreshPendingControlCommands = () => {
  const scope = controlRegistryScope.value
  if (!scope) {
    pendingControlCommands.value = {}
    return
  }

  const commandsByPoint: Record<number, PendingControlCommand> = {}
  for (const command of readControlCommandRegistry(scope.gatewayId, scope.username)) {
    if (command.deviceId === deviceId.value) commandsByPoint[command.dataPointId] = command
  }
  pendingControlCommands.value = commandsByPoint
}

const filteredDataPoints = computed(() => {
  return dataPoints.value.filter(item => {

    if (filterDataType.value !== null && getRowDataTypeValue(item) !== filterDataType.value) {
      return false
    }

    if (filterQuality.value) {
      const quality = getRealtimeData(item)?.quality
      if (quality !== filterQuality.value) return false
    }

    return true
  })
})

const controllingCurrentValue = computed(() => {
  if (!controllingDataPoint.value) return undefined
  return getRealtimeData(controllingDataPoint.value)?.value
})

const loadDataValueTypes = async () => {
  const res = await getDataValueTypes()
  DataValueTypeOptions.value = deviceProtocol.value === CollectionProtocol.Modbus.value ? modbusDataTypes : (res as any).data || []
}


const fetchDevice = async () => {
  const res = await getDevice(deviceId.value)
  const device = (res as { data?: any }).data
  if (!device) return

  deviceEnabled.value = device.isEnabled
  deviceProtocol.value = device.protocolValue ?? device.protocol ?? null
  deviceCode.value = device.code ?? ''
  await fetchTemplates()
}

const fetchTemplates = async () => {
  const res = await getDataPointTemplates(deviceProtocol.value ?? undefined)
  templates.value = ((res as { data?: DataPointTemplateItem[] }).data || [])
}

const fetchDataPoints = async () => {
  loading.value = true
  try {
    const res = await getDataPointsPaged(deviceId.value, {
      page: pagination.value.page,
      pageSize: pagination.value.pageSize,
      search: searchText.value || undefined,
      dataType: filterDataType.value ?? undefined
    })

    const responseData = (res as { data?: { items: DataPointItem[]; total: number; enabledTotal: number } }).data
    dataPoints.value = responseData?.items || []
    pagination.value.total = responseData?.total || 0
    enabledCount.value = responseData?.enabledTotal ?? 0
  } finally {
    loading.value = false
  }
}

const fetchRealtimeData = async () => {
  const res = await getDeviceRealtimeData(deviceId.value)
  const dataList = ((res as { data?: RealtimeDataItem[] }).data || []) as RealtimeDataItem[]

  const snapshot = { ...realtimeData.value }
  let changed = false

  for (const item of dataList) {
    if (!item.tag) continue

    const old = snapshot[item.tag]
    if (!old || old.value !== item.value || old.quality !== item.quality || old.timestamp !== item.timestamp) {
      snapshot[item.tag] = item
      changed = true
    }
  }

  if (changed) {
    realtimeData.value = snapshot
    lastUpdateTime.value = new Date()
  }
}

const startRealtimePolling = () => {
  void fetchRealtimeData()
  realtimeTimer = window.setInterval(() => {
    void fetchRealtimeData()
  }, 500)
}

const stopRealtimePolling = () => {
  if (realtimeTimer) {
    clearInterval(realtimeTimer)
    realtimeTimer = null
  }
}

const refreshData = async () => {
  refreshing.value = true
  try {
    pagination.value.page = 1
    await fetchDataPoints()
    await fetchRealtimeData()
    ElMessage.success('数据已刷新')
  } finally {
    refreshing.value = false
  }
}

const handleCsvCommand = async (command: string) => {
  if (command === 'template') {
    downloadCsv('点位导入模板.csv', createDataPointImportTemplate())
    return
  }
  if (command === 'import') {
    if (deviceProtocol.value === null) await fetchDevice()
    csvInput.value?.click()
    return
  }
  if (command !== 'export') return

  csvBusy.value = true
  try {
    const response = await getDataPoints(deviceId.value)
    const points = ((response as { data?: DataPointItem[] }).data || [])
    downloadCsv(
      `点位_${deviceCode.value || deviceId.value}.csv`,
      exportDataPointsCsv(points, deviceCode.value, DataValueTypeOptions.value, deviceProtocol.value === CollectionProtocol.Modbus.value)
    )
    ElMessage.success(`已导出 ${points.length} 个点位`)
  } catch (error: any) {
    ElMessage.error(error.message || '点位导出失败')
  } finally {
    csvBusy.value = false
  }
}

const handleCsvFile = async (event: Event) => {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return

  csvBusy.value = true
  try {
    if (deviceProtocol.value === null) await fetchDevice()
    if (!DataValueTypeOptions.value.length) await loadDataValueTypes()
    const parsed = parseDataPointsCsv(
      await file.text(),
      deviceCode.value,
      DataValueTypeOptions.value,
      deviceProtocol.value === CollectionProtocol.Modbus.value
    )
    if (parsed.errors.length) {
      await ElMessageBox.alert(parsed.errors.join('\n') + (parsed.errorCount > parsed.errors.length ? `\n另有 ${parsed.errorCount - parsed.errors.length} 条错误未显示` : ''), '导入文件有误', {
        confirmButtonText: '知道了',
        customClass: 'data-point-import-errors'
      })
      return
    }
    if (!parsed.items.length) {
      ElMessage.warning('CSV 中没有可导入的点位')
      return
    }
    await ElMessageBox.confirm(`读取到 ${parsed.items.length} 个点位。已存在的 Tag 将自动跳过，是否继续？`, '导入点位', {
      confirmButtonText: '开始导入',
      cancelButtonText: '取消',
      type: 'info'
    })
    const response = await apiImportDataPoints(deviceId.value, parsed.items)
    const result = (response as { data?: { created: number; skipped: number } }).data
    pagination.value.page = 1
    await fetchDataPoints()
    await fetchRealtimeData()
    ElMessage.success(`导入完成：新增 ${result?.created ?? 0}，跳过 ${result?.skipped ?? 0}`)
  } catch (error: any) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error.message || '点位导入失败')
  } finally {
    csvBusy.value = false
  }
}

const handleFilterChange = () => {
  pagination.value.page = 1
  void fetchDataPoints()
}

const saveAsTemplate = async () => {
  try {
    const { value: name } = await ElMessageBox.prompt('模板会保存当前设备的全部数据点配置。', '保存点位模板', {
      confirmButtonText: '保存',
      cancelButtonText: '取消',
      inputPlaceholder: '例如：标准水泵点位',
      inputValidator: value => value.trim().length > 0 || '请输入模板名称'
    })
    await createDataPointTemplateFromDevice(deviceId.value, { name: name.trim() })
    await fetchTemplates()
    ElMessage.success('模板已保存')
  } catch {
    // 用户取消时不提示错误。
  }
}

const applyTemplate = async (templateId: number) => {
  const template = templates.value.find(item => item.id === templateId)
  if (!template) return

  try {
    await ElMessageBox.confirm(
      `将套用模板“${template.name}”，同名 Tag 会跳过，是否继续？`,
      '套用点位模板',
      { confirmButtonText: '套用', cancelButtonText: '取消', type: 'warning' }
    )
    const res = await applyDataPointTemplate(deviceId.value, templateId)
    const result = (res as { data?: { created: number; overwritten: number; skipped: number } }).data
    await fetchDataPoints()
    await fetchRealtimeData()
    ElMessage.success(`模板已套用：新增 ${result?.created ?? 0}，跳过 ${result?.skipped ?? 0}`)
  } catch {
    // 用户取消时不提示错误。
  }
}

const handleTemplateSelection = async (templateId: number | null) => {
  if (templateId === null || templateId === undefined) return
  selectedTemplateId.value = null
  await applyTemplate(templateId)
}

const getRealtimeData = (row: DataPointItem): RealtimeDataItem | null => realtimeData.value[row.tag] || null

const getQualityClass = (quality: string) => {
  if (quality === 'Good') return 'good'
  if (quality === 'Bad') return 'bad'
  if (quality === 'Uncertain') return 'uncertain'
  if (quality === 'Rejected') return 'rejected'
  return ''
}

const getRowDataTypeValue = (item: DataPointItem) => {
  return 'dataTypeValue' in item && typeof item.dataTypeValue === 'number'
    ? item.dataTypeValue
    : Number(item.dataType)
}

const getDataTypeLabel = (row: DataPointItem) => {
  const dataType = getRowDataTypeValue(row)

  if (deviceProtocol.value !== CollectionProtocol.Modbus.value) {
    if (typeof row.dataType === 'number') {
      const option = DataValueTypeOptions.value.find(item => item.value === dataType)
      return option?.label || String(dataType)
    }
    return String(row.dataType)
  }

  const label = modbusDataTypes.find(option => option.value === dataType)?.label || String(row.dataType)
  const order = modbusByteOrders(dataType, isModbusBitTable(row.address)).find(option => option.value === (row.modbusByteOrder || 1))?.label
  return order ? label + ' / ' + order : label
}

const formatRowValue = (row: DataPointItem) => {
  const data = getRealtimeData(row)
  if (!data || data.value === null || data.value === undefined) return '-'
  return String(data.value)
}

const toggleDataPoint = async (row: DataPointItem) => {
  try {
    await apiToggleDataPoint(deviceId.value, row.id, row.isEnabled)
    enabledCount.value = Math.max(0, enabledCount.value + (row.isEnabled ? 1 : -1))
    ElMessage.success(row.isEnabled ? '数据点已启用' : '数据点已禁用')
  } catch (error: any) {
    row.isEnabled = !row.isEnabled
    ElMessage.error(error.message || '操作失败')
  }
}

const openCreate = () => {
  editingDataPoint.value = null
  dialogVisible.value = true
}

const openEdit = (row: DataPointItem) => {
  editingDataPoint.value = row
  dialogVisible.value = true
}

const openControl = (row: DataPointItem) => {
  controlSubmitting.value = false
  controllingDataPoint.value = row as DataPointItem
  const pendingCommand = findPendingControlCommand(
    readControlCommandRegistry(controlRegistryScope.value?.gatewayId ?? '', controlRegistryScope.value?.username ?? ''),
    deviceId.value,
    row.id
  )
  refreshPendingControlCommands()
  controlDialogVisible.value = true
  if (pendingCommand) void refreshPendingControlStatus(row)
}

const handleSubmit = async (data: DataPointForm) => {
  submitting.value = true
  try {
    if (editingDataPoint.value) {
      await updateDataPoint(deviceId.value, editingDataPoint.value.id, data)
      ElMessage.success('数据点更新成功')
    } else {
      await createDataPoint(deviceId.value, data)
      ElMessage.success('数据点创建成功')
    }

    dialogVisible.value = false
    await fetchDataPoints()
    await fetchRealtimeData()
  } catch (error: any) {
    ElMessage.error(error.message || '操作失败')
  } finally {
    submitting.value = false
  }
}

const handleControlSubmit = async (request: { value: unknown; valueMode: 'Raw' | 'Engineering' }) => {
  if (!controllingDataPoint.value) return
  const targetPoint = controllingDataPoint.value
  const targetDeviceId = deviceId.value
  const { value, valueMode } = request

  const scope = controlRegistryScope.value
  if (!scope) {
    ElMessage.error('无法确认当前网关和登录账号，暂不能安全登记控制命令。')
    return
  }

  const identity = controlCommandIdentity(targetPoint.tag, valueMode, value)
  const storedCommands = readControlCommandRegistry(scope.gatewayId, scope.username)
  const previous = findPendingControlCommand(storedCommands, targetDeviceId, targetPoint.id)
  if (previous && previous.state === 'Writing') {
    ElMessage.warning(`命令 ${previous.commandId} 仍在处理中。请先查询状态并读取设备当前值，不要并行下发。`)
    return
  }
  if (previous && ['Unknown', 'Mismatch', 'Expired'].includes(previous.state)) {
    try {
      await ElMessageBox.confirm(
        `命令 ${previous.commandId} 的状态为 ${previous.state}，这不代表设备一定没有执行。请先读取设备当前值并人工核对；完成核对后，才可登记新的命令。是否已完成现场核对并继续？`,
        '核对未确认命令',
        { type: 'warning', confirmButtonText: '已核对，继续', cancelButtonText: '返回核对' }
      )
    } catch {
      return
    }
    clearPendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, targetPoint.id)
    refreshPendingControlCommands()
  }

  try {
    await ElMessageBox.confirm(
      `确认向点位「${targetPoint.name}」发送 ${valueMode} 指令值「${String(value)}」吗？`,
      '确认发送指令',
      {
        type: 'warning',
        confirmButtonText: '发送',
        cancelButtonText: '取消'
      }
    )
  } catch {
    return
  }

  controlSubmitting.value = true
  const command = {
    ...reuseOrCreateControlCommand(identity, null),
    deviceId: targetDeviceId,
    dataPointId: targetPoint.id,
    tag: targetPoint.tag,
    valueMode,
    exactValue: controlTargetText(value),
    isBoolean: typeof value === 'boolean',
    state: 'Writing' as const
  }
  const { commandId, expiresAt } = command
  try {
    savePendingControlCommand(scope.gatewayId, scope.username, command)
  } catch (error: any) {
    controlSubmitting.value = false
    ElMessage.error(error.message || '无法保存命令登记，未发送设备指令。')
    return
  }
  pendingControlCommand.value = command
  refreshPendingControlCommands()
  try {
    const res = await controlDataPoint(command.tag, value, commandId, valueMode, expiresAt)
    const latest = (res as { data?: RealtimeDataItem }).data

    if (targetDeviceId === deviceId.value && latest?.tag) {
      realtimeData.value = {
        ...realtimeData.value,
        [latest.tag]: latest
      }
      lastUpdateTime.value = new Date()
    } else if (targetDeviceId === deviceId.value) {
      await fetchRealtimeData()
    }

    updatePendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, command.dataPointId, {
      state: 'Confirmed', lastCheckedAt: new Date().toISOString()
    }, window.sessionStorage, Date.now(), commandId)
    refreshPendingControlCommands()
    if (isCurrentControlCommand(pendingControlCommand.value?.commandId, commandId,
      deviceId.value, targetDeviceId, controllingDataPoint.value?.id, command.dataPointId)) {
      controlDialogVisible.value = false
      ElMessage.success('指令发送成功，设备读回已确认')
    }
  } catch (error: any) {
    const errorCode = error.response?.data?.errorCode
    const responseStatus = Number(error.response?.status ?? 0)
    if (errorCode === 'CONTROL_VALUE_MISMATCH') {
      updatePendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, command.dataPointId, {
        state: 'Mismatch', lastCheckedAt: new Date().toISOString()
      }, window.sessionStorage, Date.now(), commandId)
      refreshPendingControlCommands()
      const evidence = error.response?.data?.errorDetails
      const actual = evidence?.actualRawValue !== undefined ? `；设备回读 ${String(evidence.actualRawValue)}` : ''
      if (isCurrentControlCommand(pendingControlCommand.value?.commandId, commandId,
        deviceId.value, targetDeviceId, controllingDataPoint.value?.id, command.dataPointId))
        ElMessage.warning(`设备回读与目标不一致${actual}，请读取当前值并人工核对。`)
    } else if (errorCode === 'CONTROL_OUTCOME_UNKNOWN' || !error.response || responseStatus >= 500) {
      updatePendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, command.dataPointId, {
        state: 'Unknown', lastCheckedAt: new Date().toISOString()
      }, window.sessionStorage, Date.now(), commandId)
      refreshPendingControlCommands()
      if (isCurrentControlCommand(pendingControlCommand.value?.commandId, commandId,
        deviceId.value, targetDeviceId, controllingDataPoint.value?.id, command.dataPointId))
        ElMessage.error('设备是否执行暂时无法确认。请读取设备当前值；本页面不会自动重发该命令。')
    } else {
      updatePendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, command.dataPointId, {
        state: 'Rejected', lastCheckedAt: new Date().toISOString()
      }, window.sessionStorage, Date.now(), commandId)
      refreshPendingControlCommands()
      if (isCurrentControlCommand(pendingControlCommand.value?.commandId, commandId,
        deviceId.value, targetDeviceId, controllingDataPoint.value?.id, command.dataPointId))
        ElMessage.error(error.message || '指令发送失败')
    }
  } finally {
    if (pendingControlCommand.value?.commandId === commandId) controlSubmitting.value = false
  }
}

const confirmDelete = (row: DataPointItem) => {
  ElMessageBox.confirm(`确定删除数据点 "${row.tag}" 吗？`, '删除确认', {
    type: 'warning',
    confirmButtonText: '删除',
    cancelButtonText: '取消'
  }).then(async () => {
    await deleteDataPoint(deviceId.value, row.id)
    delete realtimeData.value[row.tag]
    await fetchDataPoints()
    ElMessage.success('删除成功')
  }).catch(() => {})
}

const handleTableToggleDataPoint = (row: DataPointItem) => {
  void toggleDataPoint(row)
}

const handleTableEdit = (row: DataPointItem) => {
  openEdit(row)
}

const handleTableDelete = (row: DataPointItem) => {
  confirmDelete(row)
}

const handleTableSizeChange = (value: number) => {
  pagination.value.pageSize = value
  pagination.value.page = 1
  void fetchDataPoints()
}

const handleTablePageChange = (value: number) => {
  pagination.value.page = value
  void fetchDataPoints()
}

const handleDialogClose = () => {
  editingDataPoint.value = null
}

const handleControlClose = () => {
  controllingDataPoint.value = null
  pendingControlCommand.value = null
}

// 用户完成一次 Good 质量读取并明确确认后，只清除本地阻止登记，服务端审计继续保留。
const acknowledgePendingControlCommand = (command: PendingControlCommand) => {
  const scope = controlRegistryScope.value
  if (!scope) return
  const current = findPendingControlCommand(
    readControlCommandRegistry(scope.gatewayId, scope.username), command.deviceId, command.dataPointId
  )
  if (current?.commandId !== command.commandId) return

  clearPendingControlCommand(scope.gatewayId, scope.username, command.deviceId, command.dataPointId)
  refreshPendingControlCommands()
  diagnosticPendingControlCommand.value = null
  diagnosticVisible.value = false
  ElMessage.success('已解除本地点位的待核对标记；服务端命令审计仍保留。')
}

const refreshPendingControlStatus = async (row: DataPointItem) => {
  const scope = controlRegistryScope.value
  if (!scope) return
  const targetDeviceId = deviceId.value
  let command = findPendingControlCommand(
    readControlCommandRegistry(scope.gatewayId, scope.username), targetDeviceId, row.id
  )
  if (!command) return

  for (let attempt = 0; attempt < 8; attempt++) {
    let state: PendingControlCommand['state'] = 'Unknown'
    let auditLookup: PendingControlCommand['auditLookup'] = 'Unavailable'
    try {
      const response = await getControlCommandStatus(command.commandId) as {
        data?: { status?: string }
      }
      const status = response.data?.status
      if (status === 'Writing' || status === 'Confirmed' || status === 'Mismatch' || status === 'Rejected' || status === 'Unknown') {
        state = status
        auditLookup = 'Available'
      }
    } catch (error: any) {
      auditLookup = Number(error.response?.status) === 404 ? 'NotFound' : 'Unavailable'
      // 查不到审计或查询暂时失败均保持 Unknown，不推断设备未执行，也不自动重发。
    }
    updatePendingControlCommand(scope.gatewayId, scope.username, targetDeviceId, row.id, {
      state, auditLookup, lastCheckedAt: new Date().toISOString()
    }, window.sessionStorage, Date.now(), command.commandId)
    refreshPendingControlCommands()
    command = findPendingControlCommand(
      readControlCommandRegistry(scope.gatewayId, scope.username), targetDeviceId, row.id
    )
    if (state !== 'Writing' || attempt === 7) return
    await new Promise(resolve => window.setTimeout(resolve, 1000))
  }
}

onMounted(() => {
  void (async () => {
    try {
      const [user, gatewayResponse] = await Promise.all([getCurrentUser(), getGatewayStatus()])
      const gatewayId = (gatewayResponse as { data?: { gatewayId?: string } }).data?.gatewayId
      if (gatewayId && user.username)
        controlRegistryScope.value = { gatewayId, username: user.username }
      if (controlRegistryScope.value) {
        const removed = pruneControlCommandRegistry(controlRegistryScope.value.gatewayId, controlRegistryScope.value.username)
        if (removed > 0) ElMessage.warning(`已清理 ${removed} 条超过保留期的已完成本地登记；如需核对，请查询服务端命令审计。`)
        refreshPendingControlCommands()
      }
    } catch {
      // 无法建立隔离键时禁用物理写入，避免命令无法被后续核对。
    }
    await fetchDevice()
    await fetchDataPoints()
    await loadDataValueTypes()
    startRealtimePolling()
  })()
})

onUnmounted(() => {
  stopRealtimePolling()
})
</script>

<style scoped lang="scss">
.page-enter {
  animation: fadeIn 0.2s ease-in-out;
}

.page-content {
  height: 100%;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.page-header,
.header-left,
.title-block,
.toolbar,
.toolbar-left,
.toolbar-right,
.stats-bar,
.stat-item {
  display: flex;
  align-items: center;
}

.page-header,
.toolbar {
  justify-content: space-between;
}

.page-header {
  margin-bottom: 20px;
}

.header-left,
.toolbar-left,
.title-block,
.stats-bar {
  gap: 12px;
}

.back-btn {
  height: 34px;
  padding: 0 11px !important;
  border: 1px solid rgba(120, 155, 190, .2) !important;
  border-radius: 9px;
  background: var(--action-bg) !important;
  color: var(--action-text) !important;
  transition: all .2s ease;
}

.back-btn:hover {
  border-color: var(--action-border-hover) !important;
  background: var(--action-bg-hover) !important;
  color: var(--action-text-hover) !important;
  transform: translateX(-1px);
}

.page-title {
  font-size: 22px;
  font-weight: 800;
  color: var(--text-primary);
}

.device-tag {
  font-size: 12px;
  color: var(--cyan);
  background: var(--cyan-dim);
  padding: 2px 10px;
  border-radius: 10px;
}

.stats-bar,
.toolbar,
.table-wrap {
  background: var(--bg-card);
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius-lg);
}

.stats-bar {
  margin-bottom: 16px;
  padding: 14px 20px;
}

.stat-item.tail {
  margin-left: auto;
}

.s-num {
  font-size: 22px;
  font-weight: 700;
  color: var(--text-primary);
}

.s-num.success {
  color: var(--text-success);
}

.s-num.muted {
  color: var(--text-muted);
}

.s-num.cyan {
  color: var(--cyan);
  font-size: 14px;
}

.s-label {
  color: var(--text-muted);
}

.main-content {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.toolbar {
  padding: 12px 16px;
  margin-bottom: 16px;
}

.toolbar-right {
  gap: 10px;
  flex-wrap: wrap;
  justify-content: flex-end;
}
.toolbar-left { flex-wrap: wrap; }
.csv-file-input { display: none; }

.template-action.el-button {
  height: 38px;
  padding: 0 14px;
  border: 1px solid rgba(120, 155, 190, .22) !important;
  border-radius: 10px;
  background: var(--action-bg) !important;
  color: var(--action-text) !important;
  box-shadow: none !important;
  transition: all .2s ease;
}

.template-action.el-button:hover:not(:disabled) {
  border-color: var(--action-border-hover) !important;
  background: var(--action-bg-hover) !important;
  color: var(--action-text-hover) !important;
  transform: translateY(-1px);
}

.template-action.el-button:disabled {
  opacity: .45;
}

.template-select {
  width: 126px;
}

.template-select :deep(.el-select__wrapper) {
  min-height: 38px;
  height: 38px;
  padding: 0 12px;
  border: 1px solid rgba(120, 155, 190, .22) !important;
  border-radius: 10px;
  background: var(--action-bg) !important;
  box-shadow: none !important;
  transition: all .2s ease;
}

.template-select :deep(.el-select__wrapper:hover),
.template-select :deep(.el-select__wrapper.is-focused) {
  border-color: var(--action-border-hover) !important;
  background: var(--action-bg-hover) !important;
  box-shadow: 0 0 0 2px rgba(56, 220, 196, .04) !important;
}

.template-select :deep(.el-select__placeholder) {
  color: var(--text-secondary);
}

.template-select :deep(.el-select__caret) {
  color: var(--text-muted);
}

.template-option-name {
  color: var(--text-primary);
}

.template-option-count {
  float: right;
  margin-left: 24px;
  color: var(--text-muted);
  font-family: var(--font-mono);
  font-size: 11px;
}

.table-wrap {
  flex: 1 1 auto;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
  box-shadow: 0 12px 32px rgba(0, 0, 0, .12);
}

</style>
