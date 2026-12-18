<template>
  <div v-if="loading" class="auth-loading" role="status">正在验证登录状态…</div>
  <LoginView v-else-if="!authenticated" @authenticated="handleAuthenticated" />
  <router-view v-else />
</template>

<script setup lang="ts">
// 业务说明：本模块负责管理端设备接入、点位维护和数据通道配置，保持前端交互与网关业务契约一致。
import { onMounted, onUnmounted, ref } from 'vue'
import LoginView from '@/views/LoginView.vue'
import { getCurrentUser } from '@/api/auth'
import type { AuthenticatedUser } from '@/api/auth'
import { useAuthSession } from '@/composables/useAuthSession'
import { clearPendingControlRegistriesOnLogout } from '@/utils/controlCommand'

const loading = ref(true)
const authenticated = ref(false)
const { setCurrentUser, clearCurrentUser } = useAuthSession()

const handleAuthExpired = () => {
  clearPendingControlRegistriesOnLogout()
  clearCurrentUser()
  authenticated.value = false
}

const handleAuthenticated = (user: AuthenticatedUser) => {
  setCurrentUser(user)
  authenticated.value = true
}

onMounted(async () => {
  window.addEventListener('gateway-auth-expired', handleAuthExpired)
  try {
    setCurrentUser(await getCurrentUser())
    authenticated.value = true
  } catch {
    authenticated.value = false
  } finally {
    loading.value = false
  }
})

onUnmounted(() => window.removeEventListener('gateway-auth-expired', handleAuthExpired))
</script>

<style scoped>
.auth-loading {
  min-height: 100vh;
  display: grid;
  place-items: center;
  color: var(--text-secondary, #8ea4c7);
  background: var(--bg-base, #0b1220);
}
</style>
