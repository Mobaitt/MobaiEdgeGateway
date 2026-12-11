// 业务说明：本模块负责管理端设备接入、点位维护和数据通道配置，保持前端交互与网关业务契约一致。
import axios from 'axios'
import { ElMessage } from 'element-plus'

const request = axios.create({
  baseURL: '/api',
  timeout: 10000,
  withCredentials: true,
  headers: { 'Content-Type': 'application/json' }
})

let csrfToken: string | null = null
let csrfRequest: Promise<string> | null = null

const getCsrfToken = async () => {
  if (csrfToken) return csrfToken
  if (!csrfRequest) {
    csrfRequest = fetch('/api/auth/csrf', { credentials: 'same-origin' })
      .then(async (response) => {
        const body = await response.json() as { requestToken?: string; message?: string }
        if (!response.ok) throw new Error(body.message || '无法初始化安全请求令牌')
        if (!body.requestToken) throw new Error('安全请求令牌为空')
        csrfToken = body.requestToken
        return csrfToken
      })
      .finally(() => { csrfRequest = null })
  }
  return csrfRequest
}

request.interceptors.request.use(
  async (config) => {
    const method = config.method?.toUpperCase() ?? 'GET'
    if (!['GET', 'HEAD', 'OPTIONS', 'TRACE'].includes(method)) {
      config.headers['X-CSRF-TOKEN'] = await getCsrfToken()
    }
    return config
  },
  (error) => Promise.reject(error)
)

request.interceptors.response.use(
  (response) => {
    const data = response.data

    if (data && typeof data === 'object' && 'success' in data && data.success === false) {
      const message = (data as { message?: string }).message || 'Request failed'
      ElMessage.error(message)
      return Promise.reject(new Error(message))
    }

    return data
  },
  (error) => {
    if (axios.isCancel(error)) return Promise.reject(error)
    const status = error?.response?.status
    const url = String(error?.config?.url ?? '')
    const isAuthEndpoint = url.startsWith('/auth/')
    if (status === 401 && !isAuthEndpoint) {
      window.dispatchEvent(new Event('gateway-auth-expired'))
    }
    if (isAuthEndpoint) return Promise.reject(error)
    const msg =
      error?.response?.data?.message ||
      error?.message ||
      'Network error, please check your connection'

    ElMessage.error(msg)
    return Promise.reject(error)
  }
)

export default request
