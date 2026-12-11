<template>
  <div class="empty-state">
    <el-icon v-if="icon" size="48" color="var(--border-muted)">
      <component :is="icon" />
    </el-icon>
    <div v-if="message" class="empty-message">{{ message }}</div>
    <slot />
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责管理页面共用的展示与表单交互，保持前端交互与网关业务契约一致。
defineProps<{
  message?: string
  icon?: string
}>()
</script>

<style scoped>
.empty-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 48px 20px;
}
.empty-message {
  margin-top: 12px;
  color: var(--text-muted);
  font-size: 14px;
}
.empty-state > :deep(.el-button) {
  margin-top: 12px;
}
</style>
