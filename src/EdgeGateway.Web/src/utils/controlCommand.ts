// 业务说明：在标签页会话内登记未确认的点位命令，关闭弹窗或刷新页面后仍可核对原命令编号。

export type ControlValueMode = 'Raw' | 'Engineering'
export type ControlCommandState = 'Writing' | 'Confirmed' | 'Mismatch' | 'Unknown' | 'Rejected' | 'Expired'

export interface PendingControlCommand {
  deviceId: number
  dataPointId: number
  tag: string
  identity: string
  commandId: string
  valueMode: ControlValueMode
  exactValue: string
  isBoolean: boolean
  expiresAt: string
  state: ControlCommandState
  auditLookup?: 'Available' | 'NotFound' | 'Unavailable'
  registeredAt: string
  lastCheckedAt?: string
}

interface RegistryStorage {
  getItem(key: string): string | null
  setItem(key: string, value: string): void
  removeItem(key: string): void
}

const RegistryPrefix = 'edge-gateway.pending-control.v1'
const RetentionMs = 7 * 24 * 60 * 60 * 1000
const MaximumEntries = 100

/** 将用户提交的控制目标转换为身份比较文本，不经过 Number 等有损数值转换。 */
export const controlTargetText = (value: unknown): string =>
  typeof value === 'string' ? value : String(value)

/** 用点位、值模式和精确目标文本区分不同的物理控制请求。 */
export const controlCommandIdentity = (tag: string, mode: ControlValueMode, value: unknown): string =>
  JSON.stringify([tag, mode, controlTargetText(value)])

/** 相同请求重用原命令 ID 和绝对截止时间，新请求才创建新有效期。 */
export const reuseOrCreateControlCommand = (
  identity: string,
  current: PendingControlCommand | null,
  nowMs = Date.now(),
  createId: () => string = createControlCommandId
): PendingControlCommand => {
  if (current?.identity === identity) return current
  return {
    deviceId: 0,
    dataPointId: 0,
    tag: '',
    identity,
    commandId: createId(),
    valueMode: 'Raw',
    exactValue: '',
    isBoolean: false,
    expiresAt: new Date(nowMs + 30_000).toISOString(),
    state: 'Writing',
    registeredAt: new Date(nowMs).toISOString()
  }
}

/** 按网关和登录账号隔离标签页存储键，不在浏览器端保存任何认证材料。 */
export const controlRegistryKey = (gatewayId: string, username: string): string =>
  `${RegistryPrefix}:${encodeURIComponent(gatewayId)}:${encodeURIComponent(username)}`

/** 退出或认证过期时清除当前标签页的待核对索引，服务端控制审计仍保留为最终记录。 */
export const clearPendingControlRegistriesOnLogout = (
  storage: Pick<Storage, 'length' | 'key' | 'removeItem'> = window.sessionStorage
): void => {
  for (let index = storage.length - 1; index >= 0; index--) {
    const key = storage.key(index)
    if (key?.startsWith(`${RegistryPrefix}:`)) storage.removeItem(key)
  }
}

/** 读取命令登记并标记期限已过的记录；绝对期限不会因读取而延长。 */
export const readControlCommandRegistry = (
  gatewayId: string,
  username: string,
  storage: RegistryStorage = window.sessionStorage,
  nowMs = Date.now()
): PendingControlCommand[] => {
  const key = controlRegistryKey(gatewayId, username)
  try {
    const parsed = JSON.parse(storage.getItem(key) || '[]') as PendingControlCommand[]
    if (!Array.isArray(parsed)) return []
    return parsed
      .filter(isPendingCommand)
      .map(command => Date.parse(command.expiresAt) <= nowMs && command.state !== 'Confirmed' && command.state !== 'Rejected'
        ? { ...command, state: 'Expired' as const }
        : command)
  } catch {
    return []
  }
}

/** 按设备点位查找原命令，避免同一会话对未核实目标生成新编号。 */
export const findPendingControlCommand = (
  commands: PendingControlCommand[],
  deviceId: number,
  dataPointId: number
): PendingControlCommand | null => commands.find(command =>
  command.deviceId === deviceId && command.dataPointId === dataPointId) ?? null

/** 新命令登记先落入 sessionStorage，再进行网络请求，确保刷新或关闭弹窗后仍可追踪。 */
export const savePendingControlCommand = (
  gatewayId: string,
  username: string,
  command: PendingControlCommand,
  storage: RegistryStorage = window.sessionStorage,
  nowMs = Date.now()
): PendingControlCommand[] => {
  const existing = readControlCommandRegistry(gatewayId, username, storage, nowMs)
  const next = existing.filter(item => {
    const terminal = item.state === 'Confirmed' || item.state === 'Rejected'
    return !(terminal && nowMs - Date.parse(item.registeredAt) > RetentionMs) &&
      !(item.deviceId === command.deviceId && item.dataPointId === command.dataPointId)
  })
  next.push(command)
  if (next.length > MaximumEntries) {
    const removable = next.findIndex(item => item.state === 'Confirmed' || item.state === 'Rejected')
    if (removable >= 0) next.splice(removable, 1)
    else throw new Error('待核对命令登记已达上限，请先核对历史命令后再发送。')
  }
  storage.setItem(controlRegistryKey(gatewayId, username), JSON.stringify(next))
  return next
}

/** 清理保留期之外的已完成记录，并返回数量以便页面提示操作者核对旧命令审计。 */
export const pruneControlCommandRegistry = (
  gatewayId: string,
  username: string,
  storage: RegistryStorage = window.sessionStorage,
  nowMs = Date.now()
): number => {
  const commands = readControlCommandRegistry(gatewayId, username, storage, nowMs)
  const next = commands.filter(command => {
    const terminal = command.state === 'Confirmed' || command.state === 'Rejected'
    return !terminal || nowMs - Date.parse(command.registeredAt) <= RetentionMs
  })
  storage.setItem(controlRegistryKey(gatewayId, username), JSON.stringify(next))
  return commands.length - next.length
}

/** 更新服务端审计状态；不重建命令或变更其原始绝对期限。 */
export const updatePendingControlCommand = (
  gatewayId: string,
  username: string,
  deviceId: number,
  dataPointId: number,
  update: Partial<Pick<PendingControlCommand, 'state' | 'auditLookup' | 'lastCheckedAt'>>,
  storage: RegistryStorage = window.sessionStorage,
  nowMs = Date.now(),
  expectedCommandId?: string
): PendingControlCommand[] => {
  const commands = readControlCommandRegistry(gatewayId, username, storage, nowMs)
  const next = commands.map(command => command.deviceId === deviceId && command.dataPointId === dataPointId &&
    (expectedCommandId === undefined || command.commandId === expectedCommandId)
    ? { ...command, ...update }
    : command)
  storage.setItem(controlRegistryKey(gatewayId, username), JSON.stringify(next))
  return next
}

/** 异步命令响应仅能更新当前弹窗中同一设备和点位的原命令。 */
export const isCurrentControlCommand = (
  activeCommandId: string | undefined,
  responseCommandId: string,
  activeDeviceId: number | undefined,
  responseDeviceId: number,
  activeDataPointId: number | undefined,
  responseDataPointId: number
): boolean => activeCommandId === responseCommandId &&
  activeDeviceId === responseDeviceId && activeDataPointId === responseDataPointId

/** 仅在操作者明确完成现场核对后清除该点位的待核实登记。 */
export const clearPendingControlCommand = (
  gatewayId: string,
  username: string,
  deviceId: number,
  dataPointId: number,
  storage: RegistryStorage = window.sessionStorage
): PendingControlCommand[] => {
  const commands = readControlCommandRegistry(gatewayId, username, storage)
    .filter(command => command.deviceId !== deviceId || command.dataPointId !== dataPointId)
  storage.setItem(controlRegistryKey(gatewayId, username), JSON.stringify(commands))
  return commands
}

const isPendingCommand = (value: unknown): value is PendingControlCommand => {
  if (!value || typeof value !== 'object') return false
  const command = value as Partial<PendingControlCommand>
  return Number.isInteger(command.deviceId) && Number.isInteger(command.dataPointId) &&
    typeof command.tag === 'string' && typeof command.identity === 'string' &&
    typeof command.commandId === 'string' && typeof command.exactValue === 'string' &&
    typeof command.expiresAt === 'string' && typeof command.registeredAt === 'string' &&
    ['Raw', 'Engineering'].includes(command.valueMode ?? '') &&
    ['Writing', 'Confirmed', 'Mismatch', 'Unknown', 'Rejected', 'Expired'].includes(command.state ?? '') &&
    (command.auditLookup === undefined || ['Available', 'NotFound', 'Unavailable'].includes(command.auditLookup))
}

const createControlCommandId = (): string =>
  globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`
