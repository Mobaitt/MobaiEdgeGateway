// 业务说明：本模块负责前后端共享的业务数据契约和枚举，保持前端交互与网关业务契约一致。
/**
 * 全局共享类型定义，与后端模型、API 响应保持一致
 */

/** 设备 */
export interface DeviceItem {
  id: number
  connectionId?: number | null
  name: string
  code: string
  description?: string
  protocol?: number
  driverId?: string
  driverConfigurationJson?: string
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

/** Backend registered southbound driver and its UI configuration schema. */
/** 定义网关设备接入和采集管理所需的 DriverDefinitionItem 数据结构，保持表单字段与后端接口契约一致。 */
export interface DriverDefinitionItem {
  id: string
  name: string
  legacyProtocol: number
  capabilities: number
  configurationVersion: number
  configurationSchema: string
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
  controlPolicyConfirmed?: boolean
  controlPolicyVersion?: number
  controlMin?: string | null
  controlMax?: string | null
  controlTolerance?: string | null
}

/** 定义网关设备接入和采集管理所需的 DataPointTemplateItem 数据结构，保持表单字段与后端接口契约一致。 */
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
  mqttPassword?: never
  hasMqttPassword?: boolean
  mqttQos?: number
  httpMethod?: string
  httpToken?: never
  hasHttpToken?: boolean
  httpTimeout?: number
  httpMode?: string
  httpAllowAnonymous?: boolean
  wsSubscribeTopic?: string
  wsHeartbeatInterval?: number
  fileFormat?: string
  filePath?: string
  sendIntervalMs?: number
  sendTimeoutMs?: number
  enableOfflineStorage?: boolean
  reliableConfirmationBoundary?: string
  maxRetries?: number
  mappedDataPointCount: number
  ingressReady?: boolean
  workerState?: string
  transportState?: string
  workerRestartCount?: number
  generation?: number
  resourcesReleased?: boolean
  lastError?: string
  configurationErrorCode?: string
  configurationError?: string
  lastSuccessAt?: string
  nextRetryAt?: string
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

/** 定义网关设备接入和采集管理所需的 ManagedGatewayItem 数据结构，保持表单字段与后端接口契约一致。 */
export interface ManagedGatewayItem {
  gatewayId: string
  name: string
  version: string
  lastHeartbeatAt: string
  isOnline: boolean
  totalDevices: number
  enabledDevices: number
  totalChannels: number
  enabledChannels: number
  totalDataPoints: number
}

/** 定义网关设备接入和采集管理所需的 GatewayUpdateAssignmentItem 数据结构，保持表单字段与后端接口契约一致。 */
export interface GatewayUpdateAssignmentItem {
  gatewayId: string
  releaseId: string
  version: string
  imageReference: string
  status: string
  statusMessage?: string | null
  updatedAt: string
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
  exactValue?: string | null
  valueMode?: string | null
  targetRawValue?: unknown
  actualRawValue?: unknown
  actualEngineeringValue?: string | null
  unit?: string | null
  outcome?: string | null
  quality: string
  timestamp: string
}
