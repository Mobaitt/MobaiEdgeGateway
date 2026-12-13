// 业务说明：本模块负责前后端共享的业务数据契约和枚举，保持前端交互与网关业务契约一致。
import type { CollectionProtocol } from './enums'

/**
 * 设备实体
 */
/** 定义网关设备接入和采集管理所需的 Device 数据结构，保持表单字段与后端接口契约一致。 */
export interface Device {
  id: number
  name: string
  code: string
  description: string | null
  protocol: CollectionProtocol
  address: string
  port: number | null
  isEnabled: boolean
  pollingIntervalMs: number
  createdAt: string
  updatedAt: string
  dataPoints?: DataPoint[]
}

/**
 * 数据点实体
 */
/** 定义网关设备接入和采集管理所需的 DataPoint 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPoint {
  id: number
  deviceId: number
  name: string
  tag: string
  description: string | null
  address: string
  dataType: number
  unit: string | null
  modbusSlaveId: number | null
  modbusByteOrder: number | null
  registerLength: number
  isEnabled: boolean
  isControllable?: boolean
  controlPolicyConfirmed?: boolean
  controlPolicyVersion?: number
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
  createdAt: string
}

/**
 * 创建设备请求
 */
/** 定义网关设备接入和采集管理所需的 CreateDeviceRequest 数据结构，保持表单字段与后端接口契约一致。 */
export interface CreateDeviceRequest {
  name: string
  code: string
  description?: string
  protocol: CollectionProtocol
  address: string
  port?: number
  pollingIntervalMs?: number
  isEnabled?: boolean
}

/**
 * 更新设备请求
 */
/** 定义网关设备接入和采集管理所需的 UpdateDeviceRequest 数据结构，保持表单字段与后端接口契约一致。 */
export interface UpdateDeviceRequest {
  id: number
  name: string
  code: string
  description?: string
  protocol: CollectionProtocol
  address: string
  port?: number
  isEnabled: boolean
  pollingIntervalMs: number
}

/**
 * 创建数据点请求
 */
/** 定义网关设备接入和采集管理所需的 CreateDataPointRequest 数据结构，保持表单字段与后端接口契约一致。 */
export interface CreateDataPointRequest {
  deviceId: number
  name: string
  tag: string
  description?: string
  address: string
  dataType: number
  unit?: string
  modbusSlaveId?: number
  modbusByteOrder?: number
  registerLength?: number
  isEnabled?: boolean
  isControllable?: boolean
  controlPolicyConfirmed?: boolean
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
}

/**
 * 更新数据点请求
 */
/** 定义网关设备接入和采集管理所需的 UpdateDataPointRequest 数据结构，保持表单字段与后端接口契约一致。 */
export interface UpdateDataPointRequest {
  id: number
  name: string
  tag: string
  description?: string
  address: string
  dataType: number
  unit?: string
  modbusSlaveId?: number
  modbusByteOrder?: number
  registerLength?: number
  isEnabled: boolean
  isControllable?: boolean
  controlPolicyConfirmed?: boolean
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
}
