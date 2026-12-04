// 数字值沿用现有数据库枚举，仅将可选类型及显示名称与参考项目对齐。
export const modbusDataTypes = [
  { value: 1, label: 'Bool' },
  { value: 2, label: 'Int16' },
  { value: 3, label: 'UInt16' },
  { value: 4, label: 'Int32' },
  { value: 5, label: 'UInt32' },
  { value: 6, label: 'Float32' },
  { value: 9, label: 'Float64' }
]

export const isModbusBitTable = (address: string) => /^[01]\d{4,5}$/.test(address.trim())

export function modbusByteOrders(dataType: number | null, bitTable = false) {
  if (bitTable) return []
  const labels = dataType === 9 ? ['ABCDEFGH', 'BADCFEHG', 'GHEFCDAB', 'HGFEDCBA']
    : [4, 5, 6].includes(dataType ?? 0) ? ['ABCD', 'BADC', 'CDAB', 'DCBA'] : ['AB', 'BA']
  return labels.map((label, index) => ({ label, value: index + 1 }))
}
