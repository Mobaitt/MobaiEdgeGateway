// 业务说明：本模块负责点位规则的配置和管理，保持前端交互与网关业务契约一致。
import request from './request'
import type { Rule, RuleConfig, CreateRuleRequest, UpdateRuleRequest, RuleType, FailureAction } from '@/types/rule'

/** 定义网关设备接入和采集管理所需的 TestRuleData 数据结构，保持表单字段与后端接口契约一致。 */
export interface TestRuleData {
  dataPointId: number
  deviceId: number
  tag: string
  value: any
}

/** 定义网关设备接入和采集管理所需的 RuleExecutionResult 数据结构，保持表单字段与后端接口契约一致。 */
export interface RuleExecutionResult {
  success: boolean
  value: any
  quality: number
  errorMessage: string | null
  triggeredRules: string[]
  shouldReject: boolean
}

// 规则类型字符串到数字的映射
const ruleTypeMap: Record<string, RuleType> = {
  'Limit': 0,
  'Transform': 1,
  'Validation': 2,
  'Calculation': 3
}

// 失败处理方式字符串到数字的映射
const failureActionMap: Record<string, FailureAction> = {
  'Pass': 0,
  'Reject': 1,
  'DefaultValue': 2
}

/**
 * 将 API 返回的规则数据中的字符串枚举转换为数字
 */
function normalizeRule(rule: any): Rule {
  return {
    ...rule,
    ruleType: typeof rule.ruleType === 'string' ? ruleTypeMap[rule.ruleType] ?? 2 : rule.ruleType,
    onFailure: typeof rule.onFailure === 'string' ? failureActionMap[rule.onFailure] ?? 0 : rule.onFailure
  }
}

/**
 * 获取所有规则
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getRules() {
  return request<any[]>({
    url: '/rules',
    method: 'get'
  }).then(res => ({
    ...res,
    data: res.data.map(normalizeRule)
  }))
}

/**
 * 获取指定规则
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getRule(id: number) {
  return request<any>({
    url: `/rules/${id}`,
    method: 'get'
  }).then(res => ({
    ...res,
    data: normalizeRule(res.data)
  }))
}

/**
 * 获取数据点的规则
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getRulesByDataPoint(dataPointId: number) {
  return request<any[]>({
    url: `/rules/datapoint/${dataPointId}`,
    method: 'get'
  }).then(res => ({
    ...res,
    data: res.data.map(normalizeRule)
  }))
}

/**
 * 获取设备的规则
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getRulesByDevice(deviceId: number) {
  return request<any[]>({
    url: `/rules/device/${deviceId}`,
    method: 'get'
  }).then(res => ({
    ...res,
    data: res.data.map(normalizeRule)
  }))
}

/**
 * 获取全局规则
 */
/** 查询网关设备接入和采集管理数据，供管理页面展示并执行对应业务操作。 */
export function getGlobalRules() {
  return request<any[]>({
    url: '/rules/global',
    method: 'get'
  }).then(res => ({
    ...res,
    data: res.data.map(normalizeRule)
  }))
}

/**
 * 创建规则
 */
/** 创建网关设备接入和采集管理配置，并将页面表单提交到对应管理接口。 */
export function createRule(data: CreateRuleRequest) {
  return request<Rule>({
    url: '/rules',
    method: 'post',
    data
  })
}

/**
 * 更新规则
 */
/** 保存网关设备接入和采集管理的修改，并维持页面模型与后端数据契约一致。 */
export function updateRule(id: number, data: UpdateRuleRequest) {
  return request<Rule>({
    url: `/rules/${id}`,
    method: 'put',
    data
  })
}

/**
 * 删除规则
 */
/** 删除指定的网关设备接入和采集管理记录，调用方应在成功后刷新相关列表或映射。 */
export function deleteRule(id: number) {
  return request({
    url: `/rules/${id}`,
    method: 'delete'
  })
}

/**
 * 切换规则状态
 */
/** 切换网关设备接入和采集管理的启用状态，并让后端同步对应运行时行为。 */
export function toggleRule(id: number, isEnabled: boolean) {
  return request({
    url: `/rules/${id}/toggle`,
    method: 'patch',
    data: isEnabled
  })
}
