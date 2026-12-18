<template>
  <main class="login-page">
    <section class="login-card">
      <div class="brand-mark"><el-icon><Connection /></el-icon></div>
      <p class="eyebrow">EDGE GATEWAY</p>
      <h1>登录网关</h1>
      <p class="subtitle">使用已配置的网关账号继续</p>

      <el-form class="login-form" @submit.prevent="submit">
        <el-form-item label="用户名">
          <el-input v-model.trim="username" autocomplete="username" autofocus />
        </el-form-item>
        <el-form-item label="密码">
          <el-input
            v-model="password"
            type="password"
            autocomplete="current-password"
            show-password
            @keyup.enter="submit"
          />
        </el-form-item>
        <el-button type="primary" class="submit-button" :loading="submitting" :disabled="retryAfterSeconds > 0" @click="submit">
          {{ retryAfterSeconds > 0 ? `${retryAfterSeconds} 秒后重试` : '登录' }}
        </el-button>
      </el-form>
    </section>
  </main>
</template>

<script setup lang="ts">
// 业务说明：本模块负责管理用户身份验证和登录状态，保持前端交互与网关业务契约一致。
import { onUnmounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { login, type AuthenticatedUser } from '@/api/auth'

const emit = defineEmits<{ authenticated: [user: AuthenticatedUser] }>()
const username = ref('')
const password = ref('')
const submitting = ref(false)
const retryAfterSeconds = ref(0)
let retryCountdown: number | null = null

const startRetryCountdown = (seconds: number) => {
  retryAfterSeconds.value = seconds
  if (retryCountdown !== null) window.clearInterval(retryCountdown)
  retryCountdown = window.setInterval(() => {
    retryAfterSeconds.value = Math.max(0, retryAfterSeconds.value - 1)
    if (retryAfterSeconds.value === 0 && retryCountdown !== null) {
      window.clearInterval(retryCountdown)
      retryCountdown = null
    }
  }, 1000)
}

const submit = async () => {
  if (submitting.value || retryAfterSeconds.value > 0) return
  if (!username.value || !password.value) {
    ElMessage.warning('请输入用户名和密码')
    return
  }

  submitting.value = true
  try {
    const user = await login(username.value, password.value)
    password.value = ''
    emit('authenticated', user)
  } catch (error: unknown) {
    const response = (error as { response?: { status?: number; headers?: Record<string, string>; data?: { message?: string } } })?.response
    const retryAfter = Number(response?.headers?.['retry-after']) || 60
    const responseMessage = Number(response?.status) === 429
      ? `登录请求过于频繁，请等待 ${retryAfter} 秒后再试`
      : response?.data?.message
    if (Number(response?.status) === 429) startRetryCountdown(retryAfter)
    const errorMessage = error instanceof Error ? error.message : undefined
    ElMessage.error(responseMessage || errorMessage || '登录失败，请检查账号配置后重试')
  } finally {
    submitting.value = false
  }
}

onUnmounted(() => {
  if (retryCountdown !== null) window.clearInterval(retryCountdown)
})
</script>

<style scoped>
.login-page {
  min-height: 100vh;
  display: grid;
  place-items: center;
  padding: 24px;
  color: var(--text-primary, #e8eef8);
  background:
    radial-gradient(ellipse at 50% 0%, rgba(56, 220, 196, .10), transparent 48%),
    var(--bg-base, #0b1220);
}
.login-card {
  width: min(100%, 400px);
  padding: 36px;
  border: 1px solid var(--border-subtle, #25334a);
  border-radius: 16px;
  background: var(--bg-panel, #111b2c);
  box-shadow: 0 24px 70px rgba(0, 0, 0, .32);
}
.brand-mark {
  width: 44px;
  height: 44px;
  display: grid;
  place-items: center;
  border-radius: 12px;
  color: #38dcc4;
  background: rgba(56, 220, 196, .12);
  font-size: 22px;
}
.eyebrow { margin-top: 24px; color: #38dcc4; font-size: 11px; letter-spacing: .16em; }
h1 { margin-top: 6px; font-size: 24px; }
.subtitle { margin-top: 6px; color: var(--text-secondary, #8ea4c7); font-size: 13px; }
.login-form { margin-top: 28px; }
.submit-button { width: 100%; margin-top: 6px; }
</style>
