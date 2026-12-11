<template>
  <el-dialog :model-value="modelValue" title="绑定数据点到通道" width="900px" destroy-on-close class="app-dialog bind-dialog" align-center @update:model-value="$emit('update:modelValue', $event)" @close="handleClose">
    <div class="bind-layout">
      <div class="device-selector">
        <div class="selector-header">
          <div class="selector-title"><el-icon><Monitor /></el-icon>选择数据点</div>
          <el-input v-model="searchText" placeholder="搜索数据点或设备..." :prefix-icon="Search" size="small" clearable class="search-input" />
        </div>
        <div class="scroll-content"><div class="device-tree">
          <div v-for="dev in filteredDeviceTree" :key="dev.id" class="dev-group">
            <div class="dev-group-title">
              <el-checkbox :model-value="isDeviceAllSelected(dev)" :indeterminate="isDeviceIndeterminate(dev)" @change="toggleDevice(dev)" />
              <el-icon size="13"><Monitor /></el-icon><span>{{ dev.name }}</span><span class="mono">{{ dev.code }}</span>
            </div>
            <div class="dp-list"><div v-for="dp in dev.dataPoints" :key="dp.id" class="dp-item" :class="{already: isMapped(dp.id)}">
              <el-checkbox :model-value="selectedIds.has(dp.id)" :disabled="isMapped(dp.id)" @change="value => toggleDp(dp.id, Boolean(value))" />
              <div class="dp-info"><span class="mono">{{ dp.tag }}</span><span v-if="dp.name" class="dp-name">· {{ dp.name }}</span><span v-if="dp.unit" class="dp-unit">· {{ dp.unit }}</span><el-tag v-if="isMapped(dp.id)" size="small" type="info">已绑定</el-tag></div>
            </div></div>
          </div>
          <div v-if="filteredDeviceTree.length === 0" class="empty-hint">无可用数据点</div>
        </div></div>
      </div>
      <div class="selected-preview">
        <div class="selector-title"><el-icon><Connection /></el-icon>已选 {{ selectedIds.size }} 个</div>
        <div class="selected-list">
          <div v-for="id in [...selectedIds]" :key="id" class="selected-item"><span class="selected-text">{{ getDataPointDisplay(id) }}</span><el-button size="small" text circle @click="selectedIds.delete(id)"><el-icon size="12"><Close /></el-icon></el-button></div>
          <div v-if="selectedIds.size === 0" class="empty-hint">从左侧选择数据点</div>
        </div>
      </div>
    </div>
    <template #footer><el-button @click="handleCancel">取消</el-button><el-button type="primary" :loading="loading" :disabled="selectedIds.size === 0" @click="handleSubmit">绑定 {{ selectedIds.size > 0 ? '(' + selectedIds.size + ')' : '' }}</el-button></template>
  </el-dialog>
</template>

<script setup lang="ts">
// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import { ref, computed, watch } from 'vue'
import { Monitor, Connection, Close, Search } from '@element-plus/icons-vue'
import type { DeviceNode } from '@/types'
const props = defineProps<{modelValue: boolean; deviceTree: DeviceNode[]; mappedIds: Set<number>; loading: boolean}>()
const emit = defineEmits<{(e: 'update:modelValue', value: boolean): void; (e: 'submit', selectedIds: Set<number>): void; (e: 'close'): void}>()
const searchText = ref('')
const selectedIds = ref(new Set<number>())
watch(() => props.modelValue, open => { if (open) { selectedIds.value = new Set(); searchText.value = '' } })
const isMapped = (id: number) => props.mappedIds.has(id)
const filteredDeviceTree = computed(() => {
  const text = searchText.value.trim().toLowerCase()
  return props.deviceTree.map(device => ({ ...device, dataPoints: device.dataPoints.filter(dp => !text || device.name.toLowerCase().includes(text) || device.code.toLowerCase().includes(text) || dp.tag.toLowerCase().includes(text) || dp.name.toLowerCase().includes(text)) })).filter(device => device.dataPoints.length > 0)
})
const isDeviceAllSelected = (device: DeviceNode) => device.dataPoints.every(dp => isMapped(dp.id) || selectedIds.value.has(dp.id))
const isDeviceIndeterminate = (device: DeviceNode) => {
  const selectable = device.dataPoints.filter(dp => !isMapped(dp.id))
  const count = selectable.filter(dp => selectedIds.value.has(dp.id)).length
  return count > 0 && count < selectable.length
}
const toggleDevice = (device: DeviceNode) => {
  const remove = isDeviceAllSelected(device)
  device.dataPoints.filter(dp => !isMapped(dp.id)).forEach(dp => { if (remove) selectedIds.value.delete(dp.id); else selectedIds.value.add(dp.id) })
}
const toggleDp = (id: number, checked: boolean) => { if (checked) selectedIds.value.add(id); else selectedIds.value.delete(id) }
const getDataPointDisplay = (id: number) => {
  const point = props.deviceTree.flatMap(d => d.dataPoints).find(dp => dp.id === id)
  return point ? [point.tag, point.name, point.unit].filter(Boolean).join(' · ') : String(id)
}
const handleSubmit = () => emit('submit', selectedIds.value)
const handleCancel = () => emit('update:modelValue', false)
const handleClose = () => emit('close')
</script>

<style scoped lang="scss">
.bind-layout {
  display: grid;
  grid-template-columns: 1fr 220px;
  gap: 16px;
  height: 75vh;
  min-height: 500px;
  overflow: hidden;
  padding: 16px;
}

.device-selector,
.selected-preview {
  display: flex;
  flex-direction: column;
  gap: 8px;
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius);
  padding: 12px;
  overflow: hidden;
  background: var(--bg-base);
  height: 100%;
}

.selector-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex-shrink: 0;
}

.selector-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  font-weight: 700;
  color: var(--text-primary);
  letter-spacing: 0.06em;
  text-transform: uppercase;
  white-space: nowrap;

  .el-icon {
    color: var(--cyan);
  }
}

.search-input {
  flex-shrink: 0;
  width: 200px;
}

:deep(.search-input .el-input__wrapper) {
  height: 28px;
}

.scroll-content {
  flex: 1;
  overflow-y: auto;
  overflow-x: hidden;
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-height: 0;
}

.device-tree {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.selected-list {
  flex: 1;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-height: 0;
}

.dev-group-title {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 4px;
  font-size: 13px;
  font-weight: 700;
  color: var(--text-primary);
  border-bottom: 1px solid var(--border-subtle);
  margin-bottom: 4px;
}

.dp-list {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding-left: 12px;
}

.dp-item {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 5px 8px;
  border-radius: 4px;
  transition: background 0.15s;

  &:hover {
    background: var(--bg-hover);
  }

  &.already {
    opacity: 0.5;
  }
}

.dp-info {
  display: flex;
  align-items: center;
  gap: 6px;
  flex: 1;
  flex-wrap: wrap;
}

.dp-name,
.dp-unit,
.vp-name,
.vp-unit {
  color: var(--text-secondary);
  font-size: 12px;
}

.selected-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 5px 8px;
  border-radius: 4px;
  background: var(--bg-card);
  border: 1px solid var(--border-subtle);
}

.selected-text {
  font-size: 12px;
  color: var(--text-primary);
  word-break: break-all;

}

.empty-hint {
  font-size: 12px;
  color: var(--text-muted);
  text-align: center;
  padding: 20px;
}
</style>
