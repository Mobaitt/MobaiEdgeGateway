// 业务说明：本模块负责管理端设备接入、点位维护和数据通道配置，保持前端交互与网关业务契约一致。
import axios, { type InternalAxiosRequestConfig } from 'axios'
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

/** 登录后刷新与新认证身份匹配的请求令牌，避免匿名令牌被已登录会话拒绝。 */
export const refreshCsrfToken = async () => {
  csrfToken = null
  return getCsrfToken()
}

type CsrfRetryConfig = InternalAxiosRequestConfig & { _csrfRetry?: boolean }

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
    const isCommandStatusEndpoint = url.includes('/devices/datapoints/control-commands/')
    const responseData = error?.response?.data as { errorCode?: string } | undefined
    const config = error?.config as CsrfRetryConfig | undefined

    // 防伪 Cookie 或页面令牌失效时取新令牌重试一次，避免用户必须手动刷新整页。
    if (status === 400 && responseData?.errorCode === 'ANTIFORGERY_VALIDATION_FAILED' && config && !config._csrfRetry) {
      config._csrfRetry = true
      return refreshCsrfToken().then(() => request(config))
    }

    if (status === 401 && !isAuthEndpoint) {
      window.dispatchEvent(new Event('gateway-auth-expired'))
    }
    if (isAuthEndpoint || (isCommandStatusEndpoint && status === 404)) return Promise.reject(error)
    const msg =
      error?.response?.data?.message ||
      error?.message ||
      'Network error, please check your connection'

    ElMessage.error(msg)
    return Promise.reject(error)
  }
)

export default request
