// 业务说明：本模块负责可复用的页面状态与交互行为，保持前端交互与网关业务契约一致。
import { computed, ref } from 'vue'

/** 定义网关设备接入和采集管理所需的 ThemeMode 数据结构，保持表单字段与后端接口契约一致。 */
export type ThemeMode = 'dark' | 'light'

const STORAGE_KEY = 'edge-gateway-theme'
const theme = ref<ThemeMode>('dark')
let initialized = false

function applyTheme(nextTheme: ThemeMode) {
  theme.value = nextTheme
  document.documentElement.setAttribute('data-theme', nextTheme)
  window.localStorage.setItem(STORAGE_KEY, nextTheme)
}

function resolveInitialTheme(): ThemeMode {
  const stored = window.localStorage.getItem(STORAGE_KEY)
  if (stored === 'dark' || stored === 'light')
    return stored

  return 'dark'
}

/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function initializeTheme() {
  if (initialized)
    return

  initialized = true
  applyTheme(resolveInitialTheme())
}

/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function useTheme() {
  const isDark = computed(() => theme.value === 'dark')

  const toggleTheme = () => {
    applyTheme(theme.value === 'dark' ? 'light' : 'dark')
  }

  const setTheme = (nextTheme: ThemeMode) => {
    applyTheme(nextTheme)
  }

  return {
    theme,
    isDark,
    toggleTheme,
    setTheme
  }
}
