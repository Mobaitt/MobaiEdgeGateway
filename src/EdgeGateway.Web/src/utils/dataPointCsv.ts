// 业务说明：本模块负责点位配置、Modbus 地址解析、诊断和控制，保持前端交互与网关业务契约一致。
import type { DataPointItem } from '@/types'
import { isModbusBitTable, modbusByteOrders } from '@/utils/modbusFormat'

/** 定义点位表格导入导出所需的 DataPointCsvTypeOption 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPointCsvTypeOption {
  value: number
  label: string
}

/** 定义点位表格导入导出所需的 DataPointImportItem 数据结构，保持表单字段与后端接口契约一致。 */
export interface DataPointImportItem {
  name: string
  tag: string
  description?: string
  address: string
  dataType: number
  unit?: string
  scale: number
  offset: number
  modbusSlaveId: number
  modbusByteOrder: number | null
  registerLength: number
  isEnabled: boolean
  isControllable: boolean
  controlPolicyConfirmed: boolean
  controlMin: string | null
  controlMax: string | null
  controlTolerance: string | null
}

const headers = [
  '名称', 'Tag后缀', '描述', '地址', '数据类型', '单位', '从站地址', '字节序',
  '寄存器长度', '倍率', '偏移', '启用', '允许控制', '控制策略已确认', '工程下限', '工程上限', '回读容差'
]

const aliases: Record<string, string[]> = {
  name: ['名称', '点位名称', 'name'],
  tag: ['tag后缀', 'tag suffix', 'tagsuffix', 'tag', '点位编码'],
  description: ['描述', 'description'],
  address: ['地址', 'modbus地址', 'address'],
  dataType: ['数据类型', 'datatype', '类型'],
  unit: ['单位', 'unit'],
  slaveId: ['从站地址', '站号', 'slaveid', 'modbusslaveid'],
  byteOrder: ['字节序', 'byteorder', 'modbusbyteorder'],
  registerLength: ['寄存器长度', '寄存器数', 'registerlength'],
  scale: ['倍率', 'scale'],
  offset: ['偏移', 'offset'],
  isEnabled: ['启用', 'isenabled'],
  isControllable: ['允许控制', '可控制', 'iscontrollable'],
  controlPolicyConfirmed: ['控制策略已确认', '策略已确认', 'controlpolicyconfirmed'],
  controlMin: ['工程下限', '控制下限', 'controlmin'],
  controlMax: ['工程上限', '控制上限', 'controlmax'],
  controlTolerance: ['回读容差', '控制容差', 'controltolerance']
}

const normalizeHeader = (value: string) => value.replace(/^\uFEFF/, '').trim().toLowerCase().replace(/[\s_-]/g, '')

function parseRows(text: string): string[][] {
  const input = text.replace(/^\uFEFF/, '')
  const rows: string[][] = []
  let row: string[] = []
  let field = ''
  let quoted = false

  for (let index = 0; index < input.length; index++) {
    const char = input[index]
    if (char === '"') {
      if (quoted && input[index + 1] === '"') {
        field += '"'
        index++
      } else {
        quoted = !quoted
      }
    } else if (char === ',' && !quoted) {
      row.push(field)
      field = ''
    } else if ((char === '\n' || char === '\r') && !quoted) {
      if (char === '\r' && input[index + 1] === '\n') index++
      row.push(field)
      if (row.some(cell => cell.trim() !== '')) rows.push(row)
      row = []
      field = ''
    } else {
      field += char
    }
  }

  row.push(field)
  if (row.some(cell => cell.trim() !== '')) rows.push(row)
  return rows
}

function encodeCell(value: unknown): string {
  const text = value === null || value === undefined ? '' : String(value)
  return `"${text.replace(/"/g, '""')}"`
}

function serializeRows(rows: unknown[][]): string {
  return `\uFEFF${rows.map(row => row.map(encodeCell).join(',')).join('\r\n')}\r\n`
}

/** 创建点位表格导入导出配置，并将页面表单提交到对应管理接口。 */
export function createDataPointImportTemplate(): string {
  return serializeRows([
    ['#说明：Tag后缀会自动加上当前设备编码；Modbus 位地址可填写 40001.4；倍率和偏移留空时分别按 1 和 0 处理'],
    headers
  ])
}

/** 按当前点位配置生成可交付的导出文件，保留名称、编码和协议映射字段。 */
export function exportDataPointsCsv(
  points: DataPointItem[],
  deviceCode: string,
  typeOptions: DataPointCsvTypeOption[],
  isModbus: boolean
): string {
  const prefix = `${deviceCode}.`
  const rows = points.map(point => {
    const typeValue = point.dataTypeValue ?? Number(point.dataType)
    const suffix = point.tag.startsWith(prefix) ? point.tag.slice(prefix.length) : point.tag
    const byteOrder = isModbus
      ? modbusByteOrders(typeValue, isModbusBitTable(point.address)).find(option => option.value === point.modbusByteOrder)?.label || ''
      : ''

    return [
      point.name,
      suffix,
      point.description || '',
      point.address,
      typeOptions.find(option => option.value === typeValue)?.label || point.dataType,
      point.unit || '',
      isModbus ? point.modbusSlaveId ?? 1 : '',
      byteOrder,
      point.registerLength ?? 1,
      point.scale ?? 1,
      point.offset ?? 0,
      point.isEnabled ? '是' : '否',
      point.isControllable ? '是' : '否',
      point.controlPolicyConfirmed ? '是' : '否',
      point.controlMin ?? '',
      point.controlMax ?? '',
      point.controlTolerance ?? ''
    ]
  })

  return serializeRows([headers, ...rows])
}

/** 解析点位表格导入导出输入并校验列值，避免无效数据进入设备配置。 */
export function parseDataPointsCsv(
  text: string,
  deviceCode: string,
  typeOptions: DataPointCsvTypeOption[],
  isModbus: boolean
): { items: DataPointImportItem[]; errors: string[]; errorCount: number } {
  const rows = parseRows(text)
  const headerIndex = rows.findIndex(row => !row[0]?.trim().startsWith('#'))
  if (headerIndex < 0 || rows.length <= headerIndex + 1) return { items: [], errors: ['CSV 文件没有点位数据'], errorCount: 1 }

  const normalizedHeaders = rows[headerIndex].map(normalizeHeader)
  const indexes = Object.fromEntries(Object.entries(aliases).map(([field, names]) => [
    field,
    normalizedHeaders.findIndex(header => names.some(name => normalizeHeader(name) === header))
  ])) as Record<keyof typeof aliases, number>
  const requiredFields: Array<keyof typeof aliases> = ['name', 'tag', 'address', 'dataType']
  const missing = requiredFields.filter(field => indexes[field] < 0)
  if (missing.length) return {
    items: [],
    errors: [`缺少必需列：${missing.map(field => aliases[field][0]).join('、')}`],
    errorCount: 1
  }

  const errors: string[] = []
  const items: DataPointImportItem[] = []
  let errorCount = 0
  const prefix = `${deviceCode}.`

  const cell = (row: string[], field: keyof typeof aliases) => {
    const index = indexes[field]
    return index >= 0 ? (row[index] ?? '').trim() : ''
  }
  const parseBoolean = (value: string, fallback: boolean): boolean | null => {
    if (!value) return fallback
    if (['是', 'true', '1', '启用', 'yes'].includes(value.toLowerCase())) return true
    if (['否', 'false', '0', '禁用', 'no'].includes(value.toLowerCase())) return false
    return null
  }
  const parseFinite = (value: string, fallback: number): number | null => {
    if (!value) return fallback
    const number = Number(value)
    return Number.isFinite(number) ? number : null
  }

  const dataRows = rows.slice(headerIndex + 1).filter(row => !row[0]?.trim().startsWith('#'))
  if (dataRows.length > 2000) {
    return { items: [], errors: ['单次最多导入 2000 个点位'], errorCount: 1 }
  }

  for (let index = headerIndex + 1; index < rows.length; index++) {
    const row = rows[index]
    if (row[0]?.trim().startsWith('#')) continue
    const rowNumber = index + 1
    const name = cell(row, 'name')
    const tagValue = cell(row, 'tag')
    const address = cell(row, 'address')
    const typeText = cell(row, 'dataType')
    const rowErrors: string[] = []

    if (!name) rowErrors.push('名称不能为空')
    if (name.length > 100) rowErrors.push('名称不能超过 100 个字符')
    if (!tagValue) rowErrors.push('Tag 后缀不能为空')
    if (!address) rowErrors.push('地址不能为空')
    if (address.length > 200) rowErrors.push('地址不能超过 200 个字符')

    let typeOption = typeOptions.find(option =>
      String(option.value) === typeText || option.label.trim().toLowerCase() === typeText.toLowerCase()
    )
    const legacyTypeValue = ({ float: 6, double: 9 } as Record<string, number>)[typeText.toLowerCase()]
    if (!typeOption && legacyTypeValue !== undefined) typeOption = typeOptions.find(option => option.value === legacyTypeValue)
    if (!typeOption) rowErrors.push(`数据类型“${typeText || '空'}”无效`)
    const dataType = typeOption?.value ?? 0

    const tag = tagValue.toLowerCase().startsWith(prefix.toLowerCase())
      ? `${prefix}${tagValue.slice(prefix.length)}`
      : `${prefix}${tagValue}`
    if (tag.length > 200) rowErrors.push('Tag 超过 200 个字符')
    const unit = cell(row, 'unit')
    if (unit.length > 20) rowErrors.push('单位不能超过 20 个字符')

    const scale = parseFinite(cell(row, 'scale'), 1)
    const offset = parseFinite(cell(row, 'offset'), 0)
    if (scale === null) rowErrors.push('倍率必须是有效数值')
    if (offset === null) rowErrors.push('偏移必须是有效数值')

    const slaveIdText = cell(row, 'slaveId')
    const slaveId = slaveIdText ? Number(slaveIdText) : 1
    if (!Number.isInteger(slaveId) || slaveId < 1 || slaveId > 247) rowErrors.push('从站地址必须是 1–247 的整数')

    const defaultRegisterLength = [4, 5, 6].includes(dataType) ? 2 : [7, 8, 9].includes(dataType) ? 4 : 1
    const registerLengthText = cell(row, 'registerLength')
    const registerLength = registerLengthText ? Number(registerLengthText) : defaultRegisterLength
    if (![1, 2, 4].includes(registerLength)) rowErrors.push('寄存器长度只能是 1、2 或 4')

    const byteOrderText = cell(row, 'byteOrder')
    const availableByteOrders = isModbus ? modbusByteOrders(dataType, isModbusBitTable(address)) : []
    const byteOrderOption = byteOrderText
      ? availableByteOrders.find(option => option.label.toLowerCase() === byteOrderText.toLowerCase() || String(option.value) === byteOrderText)
      : undefined
    if (byteOrderText && !byteOrderOption) rowErrors.push(`字节序“${byteOrderText}”与数据类型或地址不匹配`)

    const isEnabled = parseBoolean(cell(row, 'isEnabled'), true)
    const isControllable = parseBoolean(cell(row, 'isControllable'), false)
    const controlPolicyConfirmed = parseBoolean(cell(row, 'controlPolicyConfirmed'), false)
    if (isEnabled === null) rowErrors.push('启用字段请填写 是/否')
    if (isControllable === null) rowErrors.push('允许控制字段请填写 是/否')
    if (controlPolicyConfirmed === null) rowErrors.push('控制策略确认字段请填写 是/否')
    const controlMin = cell(row, 'controlMin') || null
    const controlMax = cell(row, 'controlMax') || null
    const controlTolerance = cell(row, 'controlTolerance') || null

    if (rowErrors.length) {
      errorCount++
      if (errors.length < 20) errors.push(`第 ${rowNumber} 行：${rowErrors.join('；')}`)
      continue
    }

    items.push({
      name,
      tag,
      description: cell(row, 'description') || undefined,
      address,
      dataType,
      unit: unit || undefined,
      scale: scale!,
      offset: offset!,
      modbusSlaveId: slaveId,
      modbusByteOrder: byteOrderOption?.value ?? null,
      registerLength,
      isEnabled: isEnabled!,
      isControllable: isControllable!,
      controlPolicyConfirmed: controlPolicyConfirmed!,
      controlMin,
      controlMax,
      controlTolerance
    })
  }

  return { items, errors, errorCount }
}

/** 把生成内容交给浏览器下载，不在页面逻辑中维护临时文件。 */
export function downloadCsv(filename: string, content: string): void {
  const blob = new Blob([content], { type: 'text/csv;charset=utf-8' })
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = filename
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 0)
}
