// 业务说明：在应用范围内共享已验证用户及其权限，避免登录后页面各自异步取权限造成短暂误判。
import { readonly, shallowRef } from 'vue'
import type { AuthenticatedUser } from '@/api/auth'

const authenticatedUser = shallowRef<AuthenticatedUser | null>(null)

export const useAuthSession = () => ({
  currentUser: readonly(authenticatedUser),
  setCurrentUser: (user: AuthenticatedUser) => { authenticatedUser.value = user },
  clearCurrentUser: () => { authenticatedUser.value = null }
})
