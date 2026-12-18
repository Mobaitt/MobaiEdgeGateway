// 业务说明：本模块负责设备登记、通信配置和运行状态管理，保持前端交互与网关业务契约一致。
import request from './request'

/** 获取所有设备列表 */
export const getDevices = () => request.get('/devices')

/** 根据ID获取设备详情 */
export const getDevice = (id) => request.get(`/devices/${id}`)

/** 新增设备 */
export const createDevice = (data) => request.post('/devices', data)

/** 更新设备 */
export const updateDevice = (id, data) => request.put(`/devices/${id}`, data)

/** 删除设备 */
export const deleteDevice = (id) => request.delete(`/devices/${id}`)

/** 启用/禁用设备 */
export const toggleDevice = (id) => request.patch(`/devices/${id}/toggle`)

/** 获取设备下的数据点（分页） */
export const getDataPointsPaged = (deviceId, params?: {
  page?: number
  pageSize?: number
  search?: string
  dataType?: number
  isEnabled?: boolean
}) =>
  request.get(`/devices/${deviceId}/datapoints/paged`, { params })

/** 获取设备下的数据点 */
export const getDataPoints = (deviceId) =>
  request.get(`/devices/${deviceId}/datapoints`)

/** 批量导入设备数据点 */
export const importDataPoints = (deviceId: number, items: unknown[]) =>
  request.post(`/devices/${deviceId}/datapoints/import`, { items })

/** 获取所有数据点 */
export const getAllDataPoints = () =>
  request.get('/devices/datapoints')

/** 新增数据点 */
export const createDataPoint = (deviceId, data) =>
  request.post(`/devices/${deviceId}/datapoints`, data)

/** 删除数据点 */
export const deleteDataPoint = (deviceId, dataPointId) =>
  request.delete(`/devices/${deviceId}/datapoints/${dataPointId}`)

/** 更新数据点 */
export const updateDataPoint = (deviceId, dataPointId, data) =>
  request.put(`/devices/${deviceId}/datapoints/${dataPointId}`, data)

/** 切换数据点启用状态 */
export const toggleDataPoint = (deviceId, dataPointId, isEnabled) =>
  request.put(`/devices/${deviceId}/datapoints/${dataPointId}`, { isEnabled })

/** 获取设备数据点的实时数据 */
export const getDeviceRealtimeData = (deviceId) =>
  request.get(`/devices/${deviceId}/datapoints/realtime`)

/** 提交包含稳定幂等号、值语义和绝对截止时间的单次物理控制命令。 */
export const controlDataPoint = (
  tag: string,
  value: unknown,
  commandId: string,
  valueMode: 'Raw' | 'Engineering',
  expiresAt: string
) => request.post('/devices/datapoints/control', { tag, value, commandId, valueMode, expiresAt })

/** 查询原控制命令的只读审计状态，不会重新连接设备或发送命令。 */
export const getControlCommandStatus = (commandId: string) =>
  request.get(`/devices/datapoints/control-commands/${encodeURIComponent(commandId)}`)

/** 描述控制操作日志列表中的网关审计记录。 */
export interface ControlCommandAuditLogItem {
  commandId: string
  gatewayId: string
  deviceId: number
  deviceName: string | null
  dataPointId: number
  dataPointName: string | null
  tag: string
  actor: string
  status: 'Writing' | 'Confirmed' | 'Mismatch' | 'Unknown' | 'Rejected' | string
  createdAt: string
  updatedAt: string
  targetValue: unknown
  result: unknown
  failureCode: string | null
  failureMessage: string | null
}

/** 分页读取当前用户有权查看的控制操作审计记录。 */
export const getControlCommandAuditLogs = (params: {
  page?: number
  pageSize?: number
  deviceId?: number
  dataPointId?: number
  status?: string
}) => request.get('/devices/datapoints/control-commands', { params })


/** 描述点位单次 Modbus 读取诊断结果，包含原始寄存器、解析值、质量和耗时。 */
export interface DataPointDiagnostic {
  dataPointId: number; tag: string; address: string; dataType: string; byteOrder: string | null;
  functionCode: number | null; registerOffset: number | null; bitIndex: number | null; slaveId: number | null;
  registers: number[] | null; registersHex: string[] | null; rawValue: unknown; value: unknown;
  scale: number; offset: number; quality: string; errorMessage: string | null; timestamp: string; durationMs: number;
}
/** 对指定设备点位执行一次受控读取并返回寄存器与解析诊断信息；signal 用于关闭弹窗时取消请求。 */
export const readDataPointDiagnostic = (deviceId: number, pointId: number, signal?: AbortSignal) =>
  request.post<any, { data: DataPointDiagnostic }>(`/devices/${deviceId}/datapoints/${pointId}/read`, undefined, { signal, timeout: 65000 })
