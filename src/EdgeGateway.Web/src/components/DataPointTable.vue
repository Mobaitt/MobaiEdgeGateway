<template>
  <div class="data-point-table">
    <AppTable :data="data" :loading="loading" row-key="id" table-layout="auto">
      <el-table-column type="index" label="#" min-width="50" align="center" header-align="left" />

      <el-table-column prop="tag" label="Tag" min-width="180" header-align="left" show-overflow-tooltip>
        <template #default="{ row }">
          <div class="tag-cell">
            <span class="mono tag-text">{{ row.tag }}</span>
            <el-tag v-if="getVisiblePendingCommand(row.id)?.state === 'Writing'" size="small" type="warning" effect="dark" class="pending-command-tag">
              命令处理中
            </el-tag>
            <el-tooltip v-else-if="getVisiblePendingCommand(row.id)" content="点击读取当前设备值，与本次命令目标核对" placement="top">
              <el-button size="small" link type="warning" class="pending-command-action" @click.stop="emit('diagnose', row)">
                读取核对
              </el-button>
            </el-tooltip>
          </div>
        </template>
      </el-table-column>

      <el-table-column prop="name" label="名称" min-width="120" header-align="left" show-overflow-tooltip />

      <el-table-column prop="address" label="地址" min-width="100" header-align="left">
        <template #default="{ row }">
          <span class="mono addr-text">
            {{ row.address }}
          </span>
        </template>
      </el-table-column>

      <el-table-column prop="dataType" label="类型" min-width="120" align="center" header-align="left">
        <template #default="{ row }">
          <span class="badge info mono">{{ getDataTypeLabel(row) }}</span>
        </template>
      </el-table-column>

      <el-table-column prop="unit" label="单位" min-width="80" align="center" header-align="left" />

      <el-table-column label="实时值" min-width="120" align="center" header-align="left">
        <template #default="{ row }">
          <span v-if="getRealtimeData(row)" class="badge mono realtime-value">
            {{ formatRowValue(row) }}
            <span v-if="row.unit" class="value-unit">{{ row.unit }}</span>
          </span>
          <span v-else class="empty-text">-</span>
        </template>
      </el-table-column>

      <el-table-column label="质量" min-width="100" align="center" header-align="left">
        <template #default="{ row }">
          <span v-if="getRealtimeData(row)" class="badge mono" :title="getRealtimeData(row)!.errorMessage || undefined" :class="getQualityClass(getRealtimeData(row)!.quality)">
            {{ getRealtimeData(row)!.quality }}
          </span>
          <span v-else class="empty-text">-</span>
        </template>
      </el-table-column>

      <el-table-column label="启用" min-width="80" align="center" header-align="left">
        <template #default="{ row }">
          <el-switch
            v-model="row.isEnabled"
            size="small"
            active-color="#38dcc4"
            inactive-color="#999"
            @change="emit('toggle-data-point', row)"
          />
        </template>
      </el-table-column>

      <el-table-column prop="createdAt" label="创建时间" min-width="160" header-align="left">
        <template #default="{ row }">
          <span class="mono time-text">{{ formatDateTime(row.createdAt) }}</span>
        </template>
      </el-table-column>

      <el-table-column label="操作" min-width="250" align="right" header-align="right" class-name="data-point-actions-column">
        <template #default="{ row }">
          <el-button
            v-if="row.isControllable"
            size="small"
            text
            type="warning"
            :disabled="!row.isEnabled || !deviceEnabled"
            @click="emit('control', row)"
          >
            发送指令
          </el-button>
          <el-button size="small" text type="info" @click="emit('diagnose', row)">诊断</el-button>
          <el-button size="small" text type="primary" @click="emit('edit', row)">编辑</el-button>
          <el-button size="small" text type="danger" @click="emit('delete', row)">删除</el-button>
        </template>
      </el-table-column>
    </AppTable>

    <div class="pagination-bar eg-pagination-bar">
      <el-pagination
        :current-page="page"
        :page-size="pageSize"
        :page-sizes="[20, 50, 100, 200]"
        :total="total"
        layout="total, sizes, prev, pager, next, jumper"
        @size-change="value => emit('size-change', value)"
        @current-change="value => emit('page-change', value)"
      />
    </div>
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { toRefs } from 'vue'
import { formatDateTime } from '@/api/constants'
import type { DataPointItem, RealtimeDataItem } from '@/types'
import type { PendingControlCommand } from '@/utils/controlCommand'
import AppTable from '@/components/AppTable.vue'

type DataPointRow = DataPointItem

const props = defineProps<{
  data: DataPointRow[]
  loading: boolean
  deviceEnabled: boolean
  realtimeData: Record<string, RealtimeDataItem>
  pendingControlCommands: Record<number, PendingControlCommand>
  page: number
  pageSize: number
  total: number
  getDataTypeLabel: (row: DataPointRow) => string
  formatRowValue: (row: DataPointRow) => string
  getQualityClass: (quality: string) => string
}>()

const { data, loading, deviceEnabled, page, pageSize, total, getDataTypeLabel, formatRowValue, getQualityClass } = toRefs(props)

const emit = defineEmits<{
  (event: 'toggle-data-point', row: DataPointRow): void
  (event: 'control', row: DataPointRow): void
  (event: 'edit', row: DataPointRow): void
  (event: 'diagnose', row: DataPointRow): void
  (event: 'delete', row: DataPointRow): void
  (event: 'size-change', value: number): void
  (event: 'page-change', value: number): void
}>()

const getRealtimeData = (row: DataPointRow) => props.realtimeData[row.tag] || null

// 只在点位行标记仍需处理或人工核对的命令；已完成和已拒绝的历史记录不占用表格空间。
const getVisiblePendingCommand = (dataPointId: number): PendingControlCommand | null => {
  const command = props.pendingControlCommands[dataPointId]
  return command && ['Writing', 'Unknown', 'Mismatch', 'Expired'].includes(command.state) ? command : null
}

</script>

<style scoped lang="scss">
.data-point-table {
  display: flex;
  flex-direction: column;
  flex: 1 1 auto;
  min-height: 0;
  min-width: 0;
}

.tag-text { color: var(--cyan); }
.tag-cell { display: flex; flex-direction: column; align-items: flex-start; gap: 5px; min-width: 0; }
.pending-command-tag { max-width: 100%; font-size: 11px; }
.pending-command-action { height: 20px; padding: 0; font-size: 11px; }
.mono { font-family: var(--font-mono); }
.addr-text, .time-text, .empty-text, .value-unit { color: var(--text-muted); }
.realtime-value { font-weight: 600; color: var(--text-primary); background: var(--bg-card); border-color: var(--border-muted); }
.realtime-value.good, .badge.good { color: var(--text-success); }
.realtime-value.bad, .badge.bad { color: var(--text-danger); }
.realtime-value.uncertain, .badge.uncertain { color: var(--text-warn); }
.realtime-value.rejected, .badge.rejected { color: var(--text-warn); }
.badge.info { color: var(--text-secondary); }

.pagination-bar { min-height: 58px; padding: 11px 16px; }

:deep(.app-table) {
  display: flex;
  flex: 1 1 auto;
  flex-direction: column;
  min-height: 0;
  min-width: 0;
}

:deep(.app-table .data-point-actions-column .cell) {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  flex-wrap: nowrap;
  gap: 4px;
  overflow: visible;
  white-space: nowrap;
}

:deep(.app-table .data-point-actions-column .el-button) {
  flex: 0 0 auto;
  margin-left: 0;
  white-space: nowrap;
}

:deep(.app-table .el-table__inner-wrapper) {
  display: flex;
  flex: 1 1 auto;
  flex-direction: column;
  min-height: 0;
}

:deep(.app-table .el-table__header-wrapper) { flex-shrink: 0; }

:deep(.el-table__body-wrapper) {
  flex: 1 1 auto;
  max-height: none;
  overflow-y: auto;
}

:deep(.el-table__inner-wrapper::before) {
  background-color: rgba(120, 155, 190, .16);
}

:deep(.pagination-bar .el-pagination .btn-prev),
:deep(.pagination-bar .el-pagination .btn-next),
:deep(.pagination-bar .el-pagination__sizes .el-input__wrapper),
:deep(.pagination-bar .el-pagination__jump .el-input__wrapper) {
  border-color: var(--border-subtle);
  background: var(--bg-card);
  color: var(--text-secondary);
}

:deep(.pagination-bar .el-pager li) {
  border: 1px solid var(--border-subtle);
  border-radius: 9px;
  background: var(--bg-card);
  color: var(--text-secondary);
}

:deep(.pagination-bar .el-pager li.is-active) {
  border-color: rgba(56, 220, 196, .58) !important;
  background: var(--theme-button-highlight) !important;
  color: #f3fffd !important;
  box-shadow: 0 6px 16px rgba(56, 220, 196, .18);
}

:deep(.pagination-bar .el-pager li:hover),
:deep(.pagination-bar .el-pagination .btn-prev:hover),
:deep(.pagination-bar .el-pagination .btn-next:hover) {
  border-color: rgba(56, 220, 196, .34);
  background: rgba(56, 220, 196, .08);
  color: var(--cyan);
}
</style>
