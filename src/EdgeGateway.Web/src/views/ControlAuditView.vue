<template>
  <div class="control-audit-view page-content page-enter">
    <PageHeader title="控制日志" desc="查询点位控制命令、设备回读结果和失败原因">
    </PageHeader>

    <div class="audit-toolbar eg-toolbar-surface">
      <div class="audit-filter-group">
        <el-input v-model="deviceIdInput" clearable placeholder="设备编号" class="filter-number eg-search-input" @keyup.enter="applyFilters" />
        <el-input v-model="dataPointIdInput" clearable placeholder="点位编号" class="filter-number eg-search-input" @keyup.enter="applyFilters" />
        <el-select v-model="statusFilter" clearable placeholder="全部状态" class="filter-status">
          <el-option label="处理中" value="Writing" />
          <el-option label="已确认" value="Confirmed" />
          <el-option label="回读不一致" value="Mismatch" />
          <el-option label="结果未知" value="Unknown" />
          <el-option label="已拒绝" value="Rejected" />
        </el-select>
        <el-button type="primary" class="template-search-btn" @click="applyFilters">查询</el-button>
      </div>
      <div class="audit-toolbar-actions">
        <el-button class="eg-circle-action" :icon="Refresh" circle title="刷新日志" :loading="loading" @click="fetchLogs" />
        <span class="audit-total mono">共 {{ total }} 条记录</span>
      </div>
    </div>

    <div class="audit-table-wrap">
      <AppTable :data="items" :loading="loading" row-key="commandId" table-layout="auto" class="audit-table">
        <el-table-column type="index" label="#" width="58" align="center" />
        <el-table-column prop="commandId" label="命令编号" min-width="230">
          <template #default="{ row }"><span class="mono command-id">{{ row.commandId }}</span></template>
        </el-table-column>
        <el-table-column prop="tag" label="点位 Tag" min-width="180" show-overflow-tooltip>
          <template #default="{ row }"><span class="mono">{{ row.tag }}</span></template>
        </el-table-column>
        <el-table-column label="名称" min-width="220" show-overflow-tooltip>
          <template #default="{ row }">
            <span>{{ auditNames(row) }}</span>
          </template>
        </el-table-column>
        <el-table-column prop="actor" label="操作用户" min-width="130" show-overflow-tooltip />
        <el-table-column prop="status" label="状态" min-width="118" align="center">
          <template #default="{ row }"><el-tag class="audit-status-tag" :type="statusType(row.status)" effect="dark">{{ statusLabel(row.status) }}</el-tag></template>
        </el-table-column>
        <el-table-column label="目标值" min-width="130" show-overflow-tooltip>
          <template #default="{ row }"><span class="mono">{{ compactValue(row.targetValue) }}</span></template>
        </el-table-column>
        <el-table-column label="设备回读" min-width="130" show-overflow-tooltip>
          <template #default="{ row }"><span class="mono">{{ resultSummary(row.result, row.status) }}</span></template>
        </el-table-column>
        <el-table-column prop="createdAt" label="操作时间" min-width="180">
          <template #default="{ row }"><span class="mono time-text">{{ formatDateTime(row.createdAt) }}</span></template>
        </el-table-column>
        <el-table-column label="操作" width="100" align="right" header-align="right" class-name="audit-actions-column">
          <template #default="{ row }"><el-button size="small" text type="primary" @click="openDetails(row)">详情</el-button></template>
        </el-table-column>
      </AppTable>

      <div class="pagination-bar eg-pagination-bar">
        <el-pagination
          v-model:current-page="page"
          v-model:page-size="pageSize"
          :page-sizes="[20, 50, 100]"
          :total="total"
          layout="total, sizes, prev, pager, next, jumper"
          @current-change="fetchLogs"
          @size-change="handlePageSizeChange"
        />
      </div>
    </div>

    <el-dialog v-model="detailVisible" title="控制命令详情" width="760px" class="app-dialog" destroy-on-close>
      <el-descriptions v-if="selectedItem" :column="2" border>
        <el-descriptions-item label="命令编号" :span="2"><span class="mono">{{ selectedItem.commandId }}</span></el-descriptions-item>
        <el-descriptions-item label="网关">{{ selectedItem.gatewayId }}</el-descriptions-item>
        <el-descriptions-item label="操作用户">{{ selectedItem.actor }}</el-descriptions-item>
        <el-descriptions-item label="设备编号">{{ selectedItem.deviceId }}</el-descriptions-item>
        <el-descriptions-item label="点位编号">{{ selectedItem.dataPointId }}</el-descriptions-item>
        <el-descriptions-item label="设备.点位名称" :span="2">{{ auditNames(selectedItem) }}</el-descriptions-item>
        <el-descriptions-item label="点位 Tag" :span="2"><span class="mono">{{ selectedItem.tag }}</span></el-descriptions-item>
        <el-descriptions-item label="状态">{{ statusLabel(selectedItem.status) }}</el-descriptions-item>
        <el-descriptions-item label="操作时间">{{ formatDateTime(selectedItem.createdAt) }}</el-descriptions-item>
        <el-descriptions-item label="提交目标值">{{ formatAuditValue(resultData?.requestedValue ?? selectedItem.targetValue) }} {{ resultData?.unit || '' }}</el-descriptions-item>
        <el-descriptions-item v-if="resultData?.valueMode !== undefined" label="值语义">{{ valueModeLabel(resultData.valueMode) }}</el-descriptions-item>
        <el-descriptions-item v-if="resultData?.dataType !== undefined" label="数据类型">{{ dataTypeLabel(resultData.dataType) }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.targetRawValue)" label="目标原始值">{{ formatAuditValue(resultData?.targetRawValue) }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.targetEngineeringValue)" label="目标工程值">{{ resultData?.targetEngineeringValue }} {{ resultData?.unit || '' }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.actualRawValue)" label="设备回读原始值">{{ formatAuditValue(resultData?.actualRawValue) }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.actualEngineeringValue)" label="设备回读工程值">{{ resultData?.actualEngineeringValue }} {{ resultData?.unit || '' }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.displayValue)" label="设备显示值">{{ formatAuditValue(resultData?.displayValue) }} {{ resultData?.unit || '' }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.quality)" label="读回质量">{{ resultData?.quality }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.readBackAt)" label="设备读回时间">{{ formatDateTime(String(resultData?.readBackAt)) }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.completedAt)" label="完成时间">{{ formatDateTime(String(resultData?.completedAt)) }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.failureCode ?? selectedItem.failureCode)" label="失败代码">{{ resultData?.failureCode ?? selectedItem.failureCode }}</el-descriptions-item>
        <el-descriptions-item v-if="hasAuditValue(resultData?.failureMessage ?? selectedItem.failureMessage)" label="失败原因" :span="2">{{ resultData?.failureMessage ?? selectedItem.failureMessage }}</el-descriptions-item>
        <el-descriptions-item v-if="!resultData" label="执行结果" :span="2">{{ selectedItem.failureMessage || '暂无结构化回读结果' }}</el-descriptions-item>
      </el-descriptions>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
// 业务说明：本页面按当前账号权限展示控制命令的持久化服务端日志，便于追溯物理写入及回读结果。
import { computed, onMounted, ref } from 'vue'
import { Refresh } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import { formatDateTime } from '@/api/constants'
import { getControlCommandAuditLogs, type ControlCommandAuditLogItem } from '@/api/device'
import AppTable from '@/components/AppTable.vue'
import PageHeader from '@/components/PageHeader.vue'

const items = ref<ControlCommandAuditLogItem[]>([])
const loading = ref(false)
const page = ref(1)
const pageSize = ref(50)
const total = ref(0)
const deviceIdInput = ref('')
const dataPointIdInput = ref('')
const statusFilter = ref('')
const detailVisible = ref(false)
const selectedItem = ref<ControlCommandAuditLogItem | null>(null)

const statusLabels: Record<string, string> = {
  Writing: '处理中',
  Confirmed: '已确认',
  Mismatch: '回读不一致',
  Unknown: '结果未知',
  Rejected: '已拒绝'
}

const statusLabel = (status: string) => statusLabels[status] ?? status
const auditNames = (item: ControlCommandAuditLogItem) =>
  `${item.deviceName || `设备 #${item.deviceId}`}.${item.dataPointName || item.tag}`
const statusType = (status: string) => ({
  Writing: 'warning', Confirmed: 'success', Mismatch: 'danger', Unknown: 'warning', Rejected: 'info'
} as Record<string, 'success' | 'warning' | 'danger' | 'info'>)[status] ?? 'info'

const formatJson = (value: unknown) => {
  if (value === null || value === undefined) return '-'
  if (typeof value === 'string') return value
  return JSON.stringify(value, null, 2) ?? '-'
}

const asRecord = (value: unknown): Record<string, any> | null =>
  value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, any> : null

const resultData = computed(() => asRecord(selectedItem.value?.result))
const hasAuditValue = (value: unknown) => value !== undefined && value !== null && value !== ''
const formatAuditValue = (value: unknown) => {
  if (value === null || value === undefined) return '-'
  if (typeof value === 'boolean') return value ? '开（true）' : '关（false）'
  if (typeof value === 'object') return JSON.stringify(value) ?? '-'
  return String(value)
}

const dataTypeLabels: Record<number, string> = {
  1: 'Bool', 2: 'Int16', 3: 'UInt16', 4: 'Int32', 5: 'UInt32', 6: 'Float32',
  7: 'Int64', 8: 'UInt64', 9: 'Float64', 10: 'String', 11: 'Hex', 12: 'Binary'
}
const dataTypeLabel = (value: unknown) => typeof value === 'number' ? dataTypeLabels[value] ?? `类型 ${value}` : String(value)
const valueModeLabel = (value: unknown) => value === 0 || value === 'Raw' ? '原始值' : value === 1 || value === 'Engineering' ? '工程值' : String(value)

const compactValue = (value: unknown) => {
  const formatted = formatJson(value).replace(/\s+/g, ' ')
  return formatted.length > 48 ? `${formatted.slice(0, 45)}…` : formatted
}

const resultSummary = (value: unknown, status: string) => {
  const result = asRecord(value)
  const actual = result?.actualEngineeringValue ?? result?.actualRawValue ?? result?.displayValue
  if (!hasAuditValue(actual)) return statusLabel(String(result?.outcome ?? status))
  return `${formatAuditValue(actual)}${result?.unit ? ` ${result.unit}` : ''}`
}

const fetchLogs = async () => {
  loading.value = true
  try {
    const deviceId = deviceIdInput.value.trim() ? Number(deviceIdInput.value) : undefined
    const dataPointId = dataPointIdInput.value.trim() ? Number(dataPointIdInput.value) : undefined
    const response = await getControlCommandAuditLogs({
      page: page.value,
      pageSize: pageSize.value,
      deviceId,
      dataPointId,
      status: statusFilter.value || undefined
    }) as { data?: { items?: ControlCommandAuditLogItem[]; total?: number } }
    items.value = response.data?.items ?? []
    total.value = response.data?.total ?? 0
  } catch {
    items.value = []
    total.value = 0
  } finally {
    loading.value = false
  }
}

const applyFilters = () => {
  const invalidId = [deviceIdInput.value, dataPointIdInput.value]
    .some(value => value.trim() && (!/^\d+$/.test(value.trim()) || Number(value) < 1))
  if (invalidId) {
    ElMessage.warning('设备编号和点位编号需填写大于 0 的整数')
    return
  }
  page.value = 1
  void fetchLogs()
}

const handlePageSizeChange = () => {
  page.value = 1
  void fetchLogs()
}

const openDetails = (item: ControlCommandAuditLogItem) => {
  selectedItem.value = item
  detailVisible.value = true
}

onMounted(() => { void fetchLogs() })
</script>

<style scoped lang="scss">
.control-audit-view { display: flex; flex-direction: column; min-height: 0; height: 100%; }
.audit-toolbar { display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 10px; min-height: 58px; padding: 10px 14px; margin-bottom: 16px; }
.audit-filter-group, .audit-toolbar-actions { display: flex; align-items: center; gap: 10px; }
.audit-filter-group { flex: 1 1 auto; flex-wrap: wrap; min-width: 0; }
.audit-toolbar-actions { flex: 0 0 auto; margin-left: auto; gap: 12px; }
.filter-number { width: 220px; }
.filter-status { width: 160px; }
.template-search-btn {
  height: 36px;
  min-width: 64px;
  padding: 0 16px;
  border-radius: 9px;
  border-color: rgba(66, 153, 225, .34) !important;
  background: var(--bg-active) !important;
  color: var(--text-primary) !important;
  box-shadow: none !important;
  font-weight: 700;
}
.template-search-btn:hover {
  border-color: rgba(90, 165, 230, .52) !important;
  background: var(--bg-hover) !important;
  color: var(--text-primary) !important;
  box-shadow: none !important;
}
.audit-toolbar :deep(.filter-status .el-select__wrapper) {
  height: 36px;
  min-height: 36px;
  border: 1px solid var(--border-muted);
  border-radius: 8px;
  background: var(--bg-base);
  box-shadow: none;
}
.audit-total { color: var(--text-muted); font-size: 12px; white-space: nowrap; }
.audit-table-wrap { display: flex; flex: 1 1 auto; flex-direction: column; min-height: 0; min-width: 0; overflow: hidden; border: 1px solid var(--border-subtle); border-radius: var(--radius-lg); background: var(--bg-card); }
.audit-table-wrap :deep(.audit-table) { flex: 1 1 auto; min-height: 0; }
.command-id { display: inline-block; max-width: 210px; overflow: hidden; color: var(--cyan); text-overflow: ellipsis; white-space: nowrap; vertical-align: bottom; }
.audit-status-tag { min-width: 72px; justify-content: center; }
.time-text { color: var(--text-muted); }

@media (max-width: 1100px) {
  .audit-toolbar-actions { margin-left: auto; }
  .filter-number { width: min(220px, 28vw); }
}

@media (max-width: 700px) {
  .audit-toolbar { align-items: stretch; padding: 10px; }
  .audit-filter-group { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .filter-number, .filter-status { width: 100%; }
  .audit-toolbar-actions { justify-content: space-between; }
}
</style>
