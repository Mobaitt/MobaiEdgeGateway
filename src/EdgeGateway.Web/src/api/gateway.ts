// 业务说明：本模块负责网关运行信息、集群管理和远程升级，保持前端交互与网关业务契约一致。
import request from './request'

/** 获取网关整体运行状态 */
export const getGatewayStatus = () => request.get('/gateway/status')

/** 获取本中心登记的网关心跳及在线状态 */
export const getManagedGateways = () => request.get('/gateway-management/gateways')

/** 获取各网关最新更新分配 */
export const getGatewayUpdateAssignments = () => request.get('/gateway-management/updates')

/** 发布一个按网关签名并分配的不可变镜像版本 */
export const createGatewayUpdateRelease = (payload: {
  version: string
  imageReference: string
  releaseNotes?: string
  gatewayIds: string[]
}) => request.post('/gateway-management/updates/releases', payload)

/** 健康检查 */
export const healthCheck = () => request.get('/gateway/health')

/** 停止指定设备采集 */
export const stopDeviceCollection = (deviceId) =>
  request.post(`/gateway/devices/${deviceId}/stop`)
