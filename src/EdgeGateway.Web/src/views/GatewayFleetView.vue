<template>
  <div class="fleet-view page-enter">
    <PageHeader title="网关管理" desc="查看已登记网关的心跳与运行规模">
      <div class="fleet-actions">
        <el-button type="primary" :disabled="gateways.length === 0" @click="releaseDialogVisible = true">发布更新</el-button>
        <el-button class="eg-circle-action" :icon="Refresh" circle title="刷新网关状态" aria-label="刷新网关状态" :loading="loading" @click="fetchGateways" />
      </div>
    </PageHeader>

    <div class="fleet-summary">
      <div class="summary-card">
        <span class="summary-label">已登记网关</span>
        <strong>{{ gateways.length }}</strong>
      </div>
      <div class="summary-card online-card">
        <span class="summary-label">在线</span>
        <strong>{{ onlineCount }}</strong>
      </div>
      <div class="summary-card offline-card">
        <span class="summary-label">离线</span>
        <strong>{{ gateways.length - onlineCount }}</strong>
      </div>
      <div class="summary-card">
        <span class="summary-label">设备总数</span>
        <strong>{{ gateways.reduce((sum, gateway) => sum + gateway.totalDevices, 0) }}</strong>
      </div>
    </div>

    <section class="fleet-table eg-toolbar-surface" aria-label="网关心跳列表">
      <el-table v-loading="loading" :data="gateways" row-key="gatewayId" empty-text="暂无网关心跳">
        <el-table-column label="状态" width="100">
          <template #default="{ row }">
            <span class="status-cell" :class="row.isOnline ? 'online' : 'offline'">
              <i class="status-dot" />{{ row.isOnline ? '在线' : '离线' }}
            </span>
          </template>
        </el-table-column>
        <el-table-column prop="name" label="网关名称" min-width="180" show-overflow-tooltip />
        <el-table-column prop="gatewayId" label="网关 ID" min-width="190" class-name="mono" show-overflow-tooltip />
        <el-table-column prop="version" label="版本" width="110" />
        <el-table-column label="更新任务" min-width="155">
          <template #default="{ row }">
            <el-tag v-if="row.updateAssignment" :type="statusTagType(row.updateAssignment.status)" size="small" effect="dark">
              {{ row.updateAssignment.version }} · {{ statusLabel(row.updateAssignment.status) }}
            </el-tag>
            <span v-else class="muted-value">—</span>
          </template>
        </el-table-column>
        <el-table-column label="设备" width="140" align="center">
          <template #default="{ row }">{{ row.enabledDevices }} / {{ row.totalDevices }}</template>
        </el-table-column>
        <el-table-column label="通道" width="140" align="center">
          <template #default="{ row }">{{ row.enabledChannels }} / {{ row.totalChannels }}</template>
        </el-table-column>
        <el-table-column prop="totalDataPoints" label="点位" width="90" align="right" />
        <el-table-column label="最后心跳" min-width="180">
          <template #default="{ row }">{{ formatTime(row.lastHeartbeatAt) }}</template>
        </el-table-column>
      </el-table>
      <div class="table-footnote">在线状态按中心端最后收到的心跳时间计算。</div>
    </section>

    <el-dialog v-model="releaseDialogVisible" title="发布网关更新" width="620px" destroy-on-close>
      <el-form label-position="top" class="release-form">
        <el-form-item label="版本号" required>
          <el-input v-model="releaseForm.version" maxlength="64" placeholder="例如 2.1.0" />
        </el-form-item>
        <el-form-item label="镜像地址（必须固定 sha256 digest）" required>
          <el-input v-model="releaseForm.imageReference" maxlength="512" placeholder="registry.example.com/mobai/edge@sha256:..." />
        </el-form-item>
        <el-form-item label="目标网关" required>
          <el-select v-model="releaseForm.gatewayIds" multiple filterable collapse-tags collapse-tags-tooltip placeholder="选择要更新的网关">
            <el-option
              v-for="gateway in gateways"
              :key="gateway.gatewayId"
              :label="gateway.name + '（' + gateway.gatewayId + '）'"
              :value="gateway.gatewayId"
            />
          </el-select>
        </el-form-item>
        <el-form-item label="发布说明">
          <el-input v-model="releaseForm.releaseNotes" type="textarea" :rows="3" maxlength="1000" show-word-limit placeholder="可选" />
        </el-form-item>
        <p class="release-hint">中心端会按目标网关分别签名。网关主机代理校验签名后才会拉取镜像；此操作不会发送脚本或命令。</p>
      </el-form>
      <template #footer>
        <el-button @click="releaseDialogVisible = false">取消</el-button>
        <el-button type="primary" :loading="submittingRelease" @click="submitRelease">签名并分配</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责网关运行信息、集群管理和远程升级，保持前端交互与网关业务契约一致。
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue'
import { Refresh } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import PageHeader from '@/components/PageHeader.vue'
import { createGatewayUpdateRelease, getGatewayUpdateAssignments, getManagedGateways } from '@/api/gateway'
import type { GatewayUpdateAssignmentItem, ManagedGatewayItem } from '@/types'

interface FleetGatewayRow extends ManagedGatewayItem {
  updateAssignment?: GatewayUpdateAssignmentItem
}

const gateways = ref<FleetGatewayRow[]>([])
const loading = ref(false)
const releaseDialogVisible = ref(false)
const submittingRelease = ref(false)
const releaseForm = reactive({
  version: '',
  imageReference: '',
  releaseNotes: '',
  gatewayIds: [] as string[]
})
const onlineCount = computed(() => gateways.value.filter(gateway => gateway.isOnline).length)
let refreshTimer: ReturnType<typeof setInterval> | undefined

async function fetchGateways() {
  if (loading.value) return
  loading.value = true
  try {
    const [gatewayResponse, assignmentResponse] = await Promise.all([
      getManagedGateways() as Promise<{ data?: ManagedGatewayItem[] }>,
      getGatewayUpdateAssignments() as Promise<{ data?: GatewayUpdateAssignmentItem[] }>
    ])
    const assignments = new Map((assignmentResponse.data ?? []).map(item => [item.gatewayId, item]))
    gateways.value = (gatewayResponse.data ?? []).map(gateway => ({
      ...gateway,
      updateAssignment: assignments.get(gateway.gatewayId)
    }))
  } catch {
    // The shared request interceptor displays the API error.
  } finally {
    loading.value = false
  }
}

function statusLabel(status: string) {
  const labels: Record<string, string> = {
    Pending: '待更新',
    Downloading: '下载中',
    Verifying: '校验中',
    Applying: '安装中',
    Applied: '已完成',
    RolledBack: '已回滚',
    Failed: '失败'
  }
  return labels[status] ?? status
}

function statusTagType(status: string): 'success' | 'danger' | 'warning' | 'info' {
  if (status === 'Applied') return 'success'
  if (status === 'Failed') return 'danger'
  if (status === 'RolledBack') return 'warning'
  return 'info'
}

async function submitRelease() {
  const version = releaseForm.version.trim()
  const imageReference = releaseForm.imageReference.trim()
  const digestPinnedImage = /^[a-z0-9][a-z0-9.:/_-]*@sha256:[a-f0-9]{64}$/.test(imageReference)
  if (!/^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$/.test(version)) {
    ElMessage.warning('请填写有效的版本号。')
    return
  }
  if (!digestPinnedImage) {
    ElMessage.warning('镜像地址必须包含完整的 sha256 digest。')
    return
  }
  if (releaseForm.gatewayIds.length === 0) {
    ElMessage.warning('请至少选择一个目标网关。')
    return
  }

  submittingRelease.value = true
  try {
    await createGatewayUpdateRelease({
      version,
      imageReference,
      releaseNotes: releaseForm.releaseNotes.trim(),
      gatewayIds: [...releaseForm.gatewayIds]
    })
    ElMessage.success('更新已签名并分配。')
    releaseDialogVisible.value = false
    releaseForm.version = ''
    releaseForm.imageReference = ''
    releaseForm.releaseNotes = ''
    releaseForm.gatewayIds = []
    await fetchGateways()
  } catch {
    // The shared request interceptor displays the API error.
  } finally {
    submittingRelease.value = false
  }
}

function formatTime(value: string) {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString('zh-CN', { hour12: false })
}

onMounted(() => {
  void fetchGateways()
  refreshTimer = setInterval(() => void fetchGateways(), 15000)
})

onUnmounted(() => {
  if (refreshTimer) clearInterval(refreshTimer)
})
</script>

<style scoped>
.fleet-view { display: flex; flex-direction: column; gap: 18px; min-height: 100%; }
.fleet-actions { display: flex; align-items: center; gap: 10px; }
.fleet-summary { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; }
.summary-card { min-height: 88px; padding: 16px 18px; display: flex; flex-direction: column; justify-content: space-between; border: 1px solid var(--border-subtle); border-radius: 12px; background: var(--bg-panel); }
.summary-label { color: var(--text-muted); font-size: 12px; }
.summary-card strong { color: var(--text-primary); font-size: 24px; line-height: 1; }
.online-card strong { color: var(--success, #36d399); }
.offline-card strong { color: var(--danger, #f87171); }
.fleet-table { padding: 12px; border-radius: 12px; }
.status-cell { display: inline-flex; align-items: center; gap: 7px; font-size: 12px; }
.status-cell.online { color: var(--success, #36d399); }
.status-cell.offline { color: var(--text-muted); }
.status-dot { width: 7px; height: 7px; border-radius: 50%; background: currentColor; }
.muted-value { color: var(--text-muted); }
.table-footnote { padding: 12px 4px 2px; color: var(--text-muted); font-size: 11px; }
.release-form :deep(.el-select) { width: 100%; }
.release-hint { margin: 0; color: var(--text-muted); font-size: 12px; line-height: 1.6; }
@media (max-width: 900px) { .fleet-summary { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
</style>
