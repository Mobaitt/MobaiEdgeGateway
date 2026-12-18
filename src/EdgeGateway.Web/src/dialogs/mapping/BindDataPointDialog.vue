<template>
  <el-dialog
    :model-value="modelValue"
    title="编辑通道数据点映射"
    width="min(1100px, calc(100vw - 32px))"
    destroy-on-close
    class="app-dialog bind-dialog"
    align-center
    @update:model-value="$emit('update:modelValue', $event)"
    @close="handleClose"
  >
    <div class="transfer-layout">
      <section class="transfer-panel">
        <header class="panel-header">
          <div class="panel-heading">
            <div class="panel-title"><el-icon><Monitor /></el-icon>可选数据点</div>
            <el-tag size="small" effect="plain">{{ availableCount }} 个</el-tag>
          </div>
          <el-input
            v-model="availableSearch"
            placeholder="搜索设备、点位名称或 Tag"
            :prefix-icon="Search"
            clearable
          />
        </header>

        <div class="tree-content">
          <el-tree
            ref="treeRef"
            :data="availableTreeData"
            :props="treeProps"
            node-key="key"
            show-checkbox
            default-expand-all
            :expand-on-click-node="false"
            :filter-node-method="filterTreeNode"
            @check="handleAvailableTreeCheck"
          >
            <template #default="{ data }">
              <div class="tree-node" :class="{ 'tree-node--device': data.kind === 'device' }">
                <span class="tree-node-copy">
                  <span class="tree-node-title">{{ data.title }}</span>
                  <span v-if="data.description" class="tree-node-description">{{ data.description }}</span>
                </span>
                <el-tag v-if="data.status" size="small" :type="data.status === '已绑定' ? 'success' : 'warning'" effect="plain">{{ data.status }}</el-tag>
              </div>
            </template>
          </el-tree>
          <div v-if="availableCount === 0" class="empty-hint">没有可选的数据点</div>
        </div>
      </section>

      <div class="transfer-actions">
        <el-button
          type="primary"
          :icon="ArrowRight"
          circle
          :disabled="checkedAvailableCount === 0"
          aria-label="添加选中数据点"
          title="添加选中数据点"
          @click="moveCheckedToSelected"
        />
        <el-button
          :icon="ArrowLeft"
          circle
          :disabled="checkedSelectedCount === 0"
          aria-label="移除选中数据点"
          title="移除选中数据点"
          @click="moveCheckedToAvailable"
        />
      </div>

      <section class="transfer-panel">
        <header class="panel-header selected-header">
          <div class="panel-heading">
            <div class="panel-title"><el-icon><Connection /></el-icon>通道内数据点</div>
            <el-tag size="small" type="success" effect="plain">{{ selectedIds.size }} 个</el-tag>
          </div>
          <el-input
            v-model="selectedSearch"
            placeholder="搜索通道内点位"
            :prefix-icon="Search"
            clearable
          />
        </header>

        <div class="tree-content">
          <el-tree
            ref="selectedTreeRef"
            :data="selectedTreeData"
            :props="treeProps"
            node-key="key"
            show-checkbox
            default-expand-all
            :expand-on-click-node="false"
            :filter-node-method="filterTreeNode"
            @check="handleSelectedTreeCheck"
          >
            <template #default="{ data }">
              <div class="tree-node" :class="{ 'tree-node--device': data.kind === 'device' }">
                <span class="tree-node-copy">
                  <span class="tree-node-title">{{ data.title }}</span>
                  <span v-if="data.description" class="tree-node-description">{{ data.description }}</span>
                </span>
                <el-tag v-if="data.status" size="small" :type="data.status === '已绑定' ? 'success' : 'warning'" effect="plain">{{ data.status }}</el-tag>
              </div>
            </template>
          </el-tree>
          <div v-if="selectedIds.size === 0" class="empty-hint">右侧暂无点位，从左侧勾选后添加</div>
        </div>
      </section>
    </div>

    <template #footer>
      <el-button @click="handleCancel">取消</el-button>
      <el-button type="primary" :loading="loading" @click="handleSubmit">
        保存映射{{ selectedIds.size > 0 ? ` (${selectedIds.size})` : '' }}
      </el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：按设备层级展示可选和已映射点位，并把最终映射集合提交给当前发送通道。
import { computed, nextTick, ref, watch } from 'vue'
import { ArrowLeft, ArrowRight, Connection, Monitor, Search } from '@element-plus/icons-vue'
import type { DeviceNode } from '@/types'

interface TransferTreeNode {
  key: number | string
  title: string
  description?: string
  searchText: string
  kind: 'device' | 'point'
  status?: string
  dataPointId?: number
  children?: TransferTreeNode[]
}

interface TreeInstance {
  filter: (value: string) => void
  getCheckedNodes: (leafOnly?: boolean, includeHalfChecked?: boolean) => TransferTreeNode[]
  setCheckedKeys: (keys: Array<string | number>, leafOnly?: boolean) => void
}

const props = defineProps<{
  modelValue: boolean
  deviceTree: DeviceNode[]
  mappedIds: Set<number>
  loading: boolean
}>()

const emit = defineEmits<{
  (event: 'update:modelValue', value: boolean): void
  (event: 'submit', selectedIds: Set<number>): void
  (event: 'close'): void
}>()

const treeRef = ref<TreeInstance>()
const selectedTreeRef = ref<TreeInstance>()
const availableSearch = ref('')
const selectedSearch = ref('')
const selectedIds = ref(new Set<number>())
const checkedAvailableCount = ref(0)
const checkedSelectedCount = ref(0)
const treeProps = { label: 'title', children: 'children' }

const createTreeData = (showSelected: boolean): TransferTreeNode[] => props.deviceTree.flatMap(device => {
  const points = device.dataPoints.filter(point => selectedIds.value.has(point.id) === showSelected)
  if (points.length === 0) return []

  const children: TransferTreeNode[] = points.map(point => {
    const isMapped = props.mappedIds.has(point.id)
    return {
      key: point.id,
      title: point.name || point.tag,
      description: [point.tag, point.address, point.unit].filter(Boolean).join(' · '),
      searchText: [point.name, point.tag, point.address, point.unit].filter(Boolean).join(' ').toLocaleLowerCase(),
      kind: 'point' as const,
      status: isMapped ? (showSelected ? '已绑定' : '待解绑') : (showSelected ? '待新增' : undefined),
      dataPointId: point.id
    }
  })
  return [{
    key: `device-${device.id}`,
    title: device.name,
    description: device.code,
    searchText: [device.name, device.code, ...children.map(point => point.searchText)].join(' ').toLocaleLowerCase(),
    kind: 'device' as const,
    children
  }]
})

const availableTreeData = computed(() => createTreeData(false))
const selectedTreeData = computed(() => createTreeData(true))
const availableCount = computed(() => availableTreeData.value.reduce(
  (count, device) => count + (device.children?.length ?? 0),
  0
))
const filterTreeNode = (query: string, data: TransferTreeNode) =>
  !query || data.searchText.includes(query.trim().toLocaleLowerCase())

watch(availableSearch, value => treeRef.value?.filter(value))
watch(selectedSearch, value => selectedTreeRef.value?.filter(value))

watch(() => props.modelValue, async open => {
  if (!open) return
  availableSearch.value = ''
  selectedSearch.value = ''
  selectedIds.value = new Set(props.mappedIds)
  checkedAvailableCount.value = 0
  checkedSelectedCount.value = 0
  await nextTick()
  treeRef.value?.filter('')
  selectedTreeRef.value?.filter('')
  treeRef.value?.setCheckedKeys([])
  selectedTreeRef.value?.setCheckedKeys([])
})

const handleAvailableTreeCheck = (_data: TransferTreeNode, detail: { checkedNodes: TransferTreeNode[] }) => {
  checkedAvailableCount.value = detail.checkedNodes.filter(node => node.dataPointId !== undefined).length
}

const handleSelectedTreeCheck = (_data: TransferTreeNode, detail: { checkedNodes: TransferTreeNode[] }) => {
  checkedSelectedCount.value = detail.checkedNodes.filter(node => node.dataPointId !== undefined).length
}

const moveCheckedToSelected = () => {
  const checkedPoints = treeRef.value?.getCheckedNodes(true) ?? []
  const next = new Set(selectedIds.value)
  checkedPoints.forEach(node => {
    if (node.dataPointId !== undefined) next.add(node.dataPointId)
  })
  selectedIds.value = next
  checkedAvailableCount.value = 0
  treeRef.value?.setCheckedKeys([])
}

const moveCheckedToAvailable = () => {
  const checkedPoints = selectedTreeRef.value?.getCheckedNodes(true) ?? []
  const next = new Set(selectedIds.value)
  checkedPoints.forEach(node => {
    if (node.dataPointId !== undefined) next.delete(node.dataPointId)
  })
  selectedIds.value = next
  checkedSelectedCount.value = 0
  selectedTreeRef.value?.setCheckedKeys([])
}

const handleSubmit = () => emit('submit', new Set(selectedIds.value))
const handleCancel = () => emit('update:modelValue', false)
const handleClose = () => {
  selectedIds.value = new Set()
  checkedAvailableCount.value = 0
  checkedSelectedCount.value = 0
  emit('close')
}
</script>

<style scoped lang="scss">
:global(.el-overlay-dialog:has(.el-dialog.bind-dialog)) {
  display: flex;
  align-items: center;
  justify-content: center;
  overflow: hidden;
  padding: 24px 16px;
  box-sizing: border-box;
}

:global(.el-dialog.bind-dialog) {
  display: flex;
  flex-direction: column;
  max-height: calc(100dvh - 48px);
  overflow: hidden;
}

:global(.el-dialog.bind-dialog .el-dialog__header) {
  flex: 0 0 auto;
  margin-right: 0;
}

:global(.el-dialog.bind-dialog .el-dialog__body) {
  flex: 1 1 auto;
  min-height: 0;
  max-height: none !important;
  padding: 12px 20px;
  overflow: hidden !important;
}

:global(.el-dialog.bind-dialog .el-dialog__footer) {
  flex: 0 0 auto;
}

.transfer-layout {
  display: grid;
  grid-template-columns: minmax(0, 1fr) 48px minmax(0, 1fr);
  align-items: stretch;
  gap: 14px;
  height: min(68dvh, calc(100dvh - 190px), 660px);
  min-height: 0;
  padding: 4px;
}

.transfer-panel {
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow: hidden;
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius);
  background: var(--bg-base);
}

.panel-header {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 14px;
  border-bottom: 1px solid var(--border-subtle);
}

.panel-heading {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.panel-title {
  display: flex;
  align-items: center;
  gap: 8px;
  color: var(--text-primary);
  font-size: 13px;
  font-weight: 700;
}

.panel-title :deep(.el-icon) { color: var(--cyan); }
.panel-hint { color: var(--text-muted); font-size: 12px; }

.tree-content {
  flex: 1;
  min-height: 0;
  overflow-x: hidden;
  overflow-y: auto;
  padding: 8px;
}

.tree-content :deep(.el-tree) {
  background: transparent;
  color: var(--text-primary);
}

.tree-content :deep(.el-tree-node__content) {
  height: auto;
  min-height: 38px;
  border-radius: 6px;
}

.tree-content :deep(.el-tree-node__content:hover) { background: var(--bg-hover); }
.tree-content :deep(.el-checkbox) { margin-right: 8px; }

.tree-node {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  width: 100%;
  min-width: 0;
  padding: 5px 8px 5px 0;
}

.tree-node-copy {
  display: flex;
  flex-direction: column;
  min-width: 0;
  gap: 3px;
}

.tree-node--device .tree-node-title { font-weight: 700; }
.tree-node-title {
  overflow: hidden;
  color: var(--text-primary);
  font-size: 13px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tree-node-description {
  overflow: hidden;
  color: var(--text-muted);
  font-size: 11px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.transfer-actions {
  align-self: stretch;
  justify-self: center;
  display: grid;
  align-content: center;
  justify-items: center;
  gap: 12px;
  width: 48px;
}

.mono { font-family: var(--font-mono); }

.empty-hint {
  padding: 28px 12px;
  color: var(--text-muted);
  font-size: 12px;
  text-align: center;
}

@media (max-width: 760px) {
  .transfer-layout {
    grid-template-columns: minmax(0, 1fr);
    grid-template-rows: minmax(0, 1fr) 42px minmax(0, 0.8fr);
    height: min(64dvh, calc(100dvh - 190px), 600px);
    min-height: 0;
    gap: 8px;
  }

  .transfer-actions {
    grid-auto-flow: column;
    grid-template-columns: repeat(2, 32px);
    justify-content: center;
    width: auto;
  }
  .transfer-actions :deep(.el-button:first-child .el-icon) { transform: rotate(90deg); }
  .transfer-actions :deep(.el-button:last-child .el-icon) { transform: rotate(-90deg); }
}
</style>
