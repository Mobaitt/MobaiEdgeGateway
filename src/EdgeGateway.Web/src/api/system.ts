// 业务说明：本模块负责管理端设备接入、点位维护和数据通道配置，保持前端交互与网关业务契约一致。
import request from './request'

/**
 * 获取演示模式状态
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getDemoModeStatus() {
  return request<{ enabled: boolean; message: string }>({
    url: '/system/demo-mode',
    method: 'get'
  })
}
