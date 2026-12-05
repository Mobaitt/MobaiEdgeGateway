/**
 * 全局共享类型定义，与后端模型、API 响应保持一致
 */

/** 设备 */
export interface DeviceItem {
  id: number
  name: string
  code: string
  description?: string
  protocol?: number
  protocolValue: number
  address: string
  port?: number | null
  modbusMode?: number
  modbusBaudRate?: number
  modbusDataBits?: number
  modbusParity?: number
  modbusStopBits?: number
  pollingIntervalMs: number
  isEnabled: boolean
  reconnectEnabled?: boolean
  reconnectRetryCount?: number
  reconnectRetryDelayMs?: number
  reconnectIntervalMs?: number
  maxConsecutiveReadFailures?: number
  readFailureWindowSize?: number
  readFailureRateThresholdPercent?: number
  runtimeStatus?: string
  runtimeStatusMessage?: string
  lastError?: string | null
  lastConnectedAt?: string | null
  lastReadAt?: string | null
  lastFailureAt?: string | null
  consecutiveReadFailures?: number
  readFailureRatePercent?: number
  currentReconnectRound?: number
  currentReconnectAttempt?: number
  isConnected?: boolean
  dataPointCount: number
  createdAt?: string
}

/** 数据点 */
export interface DataPointItem {
  id: number
  deviceId?: number
  name: string
  tag: string
  description?: string
  address: string
  dataType: string | number
  dataTypeValue?: number
  unit?: string
  isEnabled: boolean
  isControllable?: boolean
  createdAt?: string
  modbusSlaveId?: number
  modbusByteOrder?: number
  registerLength?: number
  scale?: number
  offset?: number
}

export interface DataPointTemplateItem {
  id: number
  name: string
  description?: string | null
  protocol: string
  pointCount: number
  createdAt: string
  updatedAt: string
}

/** 通道映射项 */
export interface MappingItem {
  id: number
  dataPointId?: number
  dataPointTag: string
  dataPointName: string
  isEnabled: boolean
  createdAt?: string
}

/** 发送通道 */
export interface ChannelItem {
  id: number
  name: string
  code: string
  description?: string
  protocol: string
  protocolValue: number
  endpoint: string
  mqttTopic?: string
  mqttClientId?: string
  mqttUsername?: string
  mqttPassword?: string
  mqttQos?: number
  httpMethod?: string
  httpToken?: string
  httpTimeout?: number
  httpMode?: string
  wsSubscribeTopic?: string
  wsHeartbeatInterval?: number
  fileFormat?: string
  filePath?: string
  mappedDataPointCount: number
  isEnabled: boolean
  createdAt?: string
}

/** 网关状态（总览） */
export interface GatewayStatus {
  isRunning?: boolean
  totalDevices?: number
  enabledDevices?: number
  totalChannels?: number
  enabledChannels?: number
  totalDataPoints?: number
}

/** 设备树节点（映射页用） */
export interface DeviceNode {
  id: number
  name: string
  code: string
  dataPoints: DataPointItem[]
}

/** 实时数据点 */
export interface RealtimeDataItem {
  errorMessage?: string | null
  dataPointId: number
  tag: string
  value: unknown
  quality: string
  timestamp: string
}
