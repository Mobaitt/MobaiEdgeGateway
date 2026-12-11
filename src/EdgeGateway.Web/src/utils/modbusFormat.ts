// 业务说明：本模块负责Modbus 地址、数据类型和字节序显示，保持前端交互与网关业务契约一致。
// 数字值沿用现有数据库枚举，仅将可选类型及显示名称与参考项目对齐。
/** 点位编辑和诊断界面共用的数据类型选项；数值与后端枚举保持一致。 */
export const modbusDataTypes = [
  { value: 1, label: 'Bool' },
  { value: 2, label: 'Int16' },
  { value: 3, label: 'UInt16' },
  { value: 4, label: 'Int32' },
  { value: 5, label: 'UInt32' },
  { value: 6, label: 'Float32' },
  { value: 9, label: 'Float64' }
]

/** 判断点位地址是否属于 Modbus 线圈或离散量地址表，以选择对应的解析规则。 */
export const isModbusBitTable = (address: string) => /^[01]\d{4,5}$/.test(address.trim())

/** 根据 Modbus 数据类型返回兼容的字节序选项，避免不同寄存器长度使用无效排列。 */
export function modbusByteOrders(dataType: number | null, bitTable = false) {
  if (bitTable) return []
  const labels = dataType === 9 ? ['ABCDEFGH', 'BADCFEHG', 'GHEFCDAB', 'HGFEDCBA']
    : [4, 5, 6].includes(dataType ?? 0) ? ['ABCD', 'BADC', 'CDAB', 'DCBA'] : ['AB', 'BA']
  return labels.map((label, index) => ({ label, value: index + 1 }))
}
