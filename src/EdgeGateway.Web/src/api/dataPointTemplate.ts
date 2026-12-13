// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import request from './request'

/** 定义点位模板所需的 DataPointTemplateItem 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPointTemplateItem {
  id: number
  name: string
  description?: string | null
  protocol: string
  pointCount: number
  createdAt: string
  updatedAt: string
}

/** 定义点位模板所需的 DataPointTemplatePoint 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPointTemplatePoint {
  name: string
  tagSuffix: string
  description?: string | null
  address: string
  dataType: number
  scale: number
  offset: number
  unit?: string | null
  modbusSlaveId?: number | null
  modbusByteOrder?: number | null
  registerLength: number
  isEnabled: boolean
  isControllable: boolean
  controlPolicyConfirmed?: boolean
  controlPolicyVersion?: number
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
}

/** 定义点位模板所需的 DataPointTemplateDetail 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPointTemplateDetail extends DataPointTemplateItem {
  points: DataPointTemplatePoint[]
}

/** 查询点位模板数据，供管理页面展示并执行对应业务操作。 */
export const getDataPointTemplates = (protocol?: number) =>
  request.get('/datapoint-templates', { params: protocol === undefined ? undefined : { protocol } })

/** 创建点位模板配置，并将页面表单提交到对应管理接口。 */
export const createDataPointTemplateFromDevice = (deviceId: number, data: { name: string; description?: string }) =>
  request.post(`/datapoint-templates/from-device/${deviceId}`, data)

/** 把已保存的点位模板应用到指定设备，并由后端处理覆盖和兼容规则。 */
export const applyDataPointTemplate = (deviceId: number, templateId: number, overwriteExisting = false) =>
  request.post(`/devices/${deviceId}/datapoints/templates/${templateId}/apply`, { overwriteExisting })

/** 删除指定的点位模板记录，调用方应在成功后刷新相关列表或映射。 */
export const deleteDataPointTemplate = (templateId: number) =>
  request.delete(`/datapoint-templates/${templateId}`)

/** 查询点位模板数据，供管理页面展示并执行对应业务操作。 */
export const getDataPointTemplatesPaged = (params: { page?: number; pageSize?: number; search?: string; protocol?: number }) =>
  request.get('/datapoint-templates/paged', { params })

/** 查询点位模板数据，供管理页面展示并执行对应业务操作。 */
export const getDataPointTemplate = (templateId: number) =>
  request.get(`/datapoint-templates/${templateId}`)

/** 保存点位模板的修改，并维持页面模型与后端数据契约一致。 */
export const updateDataPointTemplate = (templateId: number, data: { name: string; description?: string; points: DataPointTemplatePoint[] }) =>
  request.put(`/datapoint-templates/${templateId}`, data)
