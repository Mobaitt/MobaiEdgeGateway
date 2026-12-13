// 业务说明：统一生成点位控制请求身份与有效期，保证同一操作重试沿用同一命令且大整数保留文本精度。

export type ControlValueMode = 'Raw' | 'Engineering'

export interface PendingControlCommand {
  identity: string
  commandId: string
  expiresAt: string
}

/** 将用户提交的控制目标转换为身份比较文本，不经过 Number 等有损数值转换。 */
export const controlTargetText = (value: unknown): string =>
  typeof value === 'string' ? value : String(value)

/** 用点位、值模式和精确目标文本区分不同的物理控制请求。 */
export const controlCommandIdentity = (tag: string, mode: ControlValueMode, value: unknown): string =>
  JSON.stringify([tag, mode, controlTargetText(value)])

/** 相同请求重用原命令 ID 和截止时间，新请求才创建新有效期。 */
export const reuseOrCreateControlCommand = (
  identity: string,
  current: PendingControlCommand | null,
  nowMs = Date.now(),
  createId: () => string = createControlCommandId
): PendingControlCommand => {
  if (current?.identity === identity) return current
  return {
    identity,
    commandId: createId(),
    expiresAt: new Date(nowMs + 30_000).toISOString()
  }
}

const createControlCommandId = (): string =>
  globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`
