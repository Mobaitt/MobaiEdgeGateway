// 业务说明：本模块负责用户登录、令牌管理和授权状态，保持前端交互与网关业务契约一致。
import request, { refreshCsrfToken } from './request'

/** 定义网关设备接入和采集管理所需的 AuthenticatedUser 数据结构，保持表单字段与后端接口契约一致。 */
export interface AuthenticatedUser {
  username: string
  permissions: string[]
}

/** 获取当前认证用户及其权限，供页面路由和操作按钮执行授权展示。 */
export const getCurrentUser = () => request.get<AuthenticatedUser, AuthenticatedUser>('/auth/me')

/** 提交账号和密码进行身份验证，并接收后续请求使用的登录凭据。 */
export const login = async (username: string, password: string) => {
  const user = await request.post<AuthenticatedUser, AuthenticatedUser>('/auth/login', { username, password })
  try {
    await refreshCsrfToken()
  } catch {
    // 登录会话已建立；后续写请求仍会在收到防伪失败时自动换取令牌并重试一次。
  }
  return user
}

/** 结束当前管理会话并清除客户端保存的认证状态。 */
export const logout = () => request.post('/auth/logout')
