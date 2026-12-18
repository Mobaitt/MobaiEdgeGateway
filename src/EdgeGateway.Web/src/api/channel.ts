// 业务说明：本模块负责发送通道配置、数据发送和点位映射，保持前端交互与网关业务契约一致。
import request from './request'

/** 获取所有发送通道 */
export const getChannels = () => request.get('/channels')

/** 新增发送通道 */
export const createChannel = (data) => request.post('/channels', data)

/** 更新发送通道 */
export const updateChannel = (channelId, data) => request.put(`/channels/${channelId}`, data)

/** 删除发送通道 */
export const deleteChannel = (channelId) => request.delete(`/channels/${channelId}`)

/** 批量绑定数据点到通道 */
export const bindDataPoints = (channelId, dataPointIds) =>
  request.post(`/channels/${channelId}/bind-datapoints`, { dataPointIds })

/** 获取通道的数据点映射列表（分页） */
export const getMappingsPaged = (channelId, params?: {
  page?: number
  pageSize?: number
  search?: string
  isEnabled?: boolean
}) =>
  request.get(`/channels/${channelId}/mappings/paged`, { params })

/** 获取通道的数据点映射列表 */
export const getMappings = (channelId) =>
  request.get(`/channels/${channelId}/mappings`)

/** 删除映射关系 */
export const deleteMapping = (mappingId) =>
  request.delete(`/channels/mappings/${mappingId}`)

/** 启用/停用发送通道 */
export const toggleChannel = (channelId) =>
  request.patch(`/channels/${channelId}/toggle`)

/** 查询通道配置操作的持久化和运行时状态。 */
export const getChannelOperationStatus = (operationId: string, signal?: AbortSignal) =>
  request.get(`/channels/operations/${encodeURIComponent(operationId)}`, { signal })

/** 页面刷新后读取每个通道最新持久操作及当前运行状态。 */
export const getLatestChannelOperations = () => request.get('/channels/operations/latest')

/** 页面刷新后读取指定通道最新持久操作及当前运行状态。 */
export const getLatestChannelOperation = (channelId: number) =>
  request.get(`/channels/${channelId}/operation-status`)

/** 经服务端目标代际校验后重试需要人工处理的通道配置操作。 */
export const retryChannelOperation = (operationId: string) =>
  request.post(`/channels/operations/${encodeURIComponent(operationId)}/retry`)
