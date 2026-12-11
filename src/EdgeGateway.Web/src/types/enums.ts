// 业务说明：本模块负责前后端共享的业务数据契约和枚举，保持前端交互与网关业务契约一致。
/**
 * 采集协议类型
 */
/** 列举网关设备接入和采集管理使用的业务类别或状态，供页面选项与接口值保持一致。 */
export enum CollectionProtocol {
  Simulator = 0,
  Modbus = 1,
  OpcUa = 2,
  Mqtt = 5,
  S7 = 4
}

/**
 * 发送协议类型
 */
/** 列举网关设备接入和采集管理使用的业务类别或状态，供页面选项与接口值保持一致。 */
export enum SendProtocol {
  LocalFile = 0,
  Mqtt = 1,
  Http = 2,
  WebSocket = 3
}

/**
 * 数据类型
 */
/** 列举网关设备接入和采集管理使用的业务类别或状态，供页面选项与接口值保持一致。 */
export enum DataValueType {
  Bool = 1,
  Int16 = 2,
  UInt16 = 3,
  Int32 = 4,
  UInt32 = 5,
  Float32 = 6,
  Int64 = 7,
  UInt64 = 8,
  Float64 = 9,
  String = 10,
  Hex = 11,
  Binary = 12
}

/**
 * 计算类型
 */
/** 列举网关设备接入和采集管理使用的业务类别或状态，供页面选项与接口值保持一致。 */
export enum CalculationType {
  Custom = 0,
  Sum = 1,
  Average = 2,
  Max = 3,
  Min = 4,
  Count = 5,
  StandardDeviation = 6,
  WeightedAverage = 7
}
