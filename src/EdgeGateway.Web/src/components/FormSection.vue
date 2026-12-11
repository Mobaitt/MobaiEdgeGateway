<template>
  <div class="form-section">
    <div v-if="title || $slots.title" class="section-title">
      <slot name="icon">
        <el-icon v-if="icon"><component :is="icon" /></el-icon>
      </slot>
      <span class="section-title-text"><slot name="title">{{ title }}</slot></span>
      <slot name="actions" />
    </div>
    <slot />
  </div>
</template>

<script setup lang="ts">
// 业务说明：本模块负责管理页面共用的展示与表单交互，保持前端交互与网关业务契约一致。
defineProps<{
  title?: string
  icon?: string
}>()
</script>

<style scoped>
.form-section {
  margin-bottom: 16px;
  padding: 14px;
  background: var(--bg-base);
  border-radius: var(--radius);
  border: 1px solid var(--border-subtle);
}
.form-section:last-child {
  margin-bottom: 0;
}
.section-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-primary);
  margin-bottom: 12px;
  padding-bottom: 6px;
  border-bottom: 1px solid var(--border-subtle);
}
.section-title :deep(.el-icon) {
  color: var(--cyan);
  font-size: 14px;
}
.section-title-text {
  flex: 1;
  min-width: 0;
}
</style>
