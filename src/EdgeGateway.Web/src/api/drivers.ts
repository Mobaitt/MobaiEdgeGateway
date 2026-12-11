// 业务说明：本模块负责管理端设备接入、点位维护和数据通道配置，保持前端交互与网关业务契约一致。
import request from './request'

/** Returns compile-time registered southbound drivers and their configuration schemas. */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export const getDrivers = () => request.get('/drivers')
