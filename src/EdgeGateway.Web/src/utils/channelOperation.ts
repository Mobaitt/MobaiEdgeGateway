// 业务说明：按服务端持久化状态跟踪通道配置代际，区分已生效、被覆盖和需要人工处理。

export interface ChannelOperationStatus {
  operationId: string
  channelId: number
  targetRevision: number
  operationType: string
  status: 'PendingApply' | 'RetryWaiting' | 'Applied' | 'Superseded' | 'NeedsAttention' | string
  attempts: number
  lastFailure?: string | null
  createdAtUtc: string
  updatedAtUtc: string
  nextAttemptAtUtc?: string | null
  completedAtUtc?: string | null
  runtimeWorkerState?: string
  runtimeTransportState?: string
  runtimeIngressReady?: boolean
  runtimeGeneration?: number
  runtimeResourcesReleased?: boolean
}

export interface ChannelOperationMutation {
  operationId: string
  channelId?: number
  targetRevision: number
  applied: boolean
  status: string
  message?: string | null
}

/** 从普通响应或 ApiResponse.data 读取已提交操作，不把 HTTP 202 当作运行时成功。 */
export const readChannelOperationMutation = (response: unknown): ChannelOperationMutation | null => {
  if (!response || typeof response !== 'object') return null
  const body = response as Record<string, unknown>
  const candidate = (body.data && typeof body.data === 'object' ? body.data : body) as Record<string, unknown>
  if (typeof candidate.operationId !== 'string' || typeof candidate.applied !== 'boolean' ||
      typeof candidate.status !== 'string') return null
  return {
    operationId: candidate.operationId,
    channelId: typeof candidate.channelId === 'number' ? candidate.channelId : undefined,
    targetRevision: typeof candidate.targetRevision === 'number' ? candidate.targetRevision : 0,
    applied: candidate.applied,
    status: candidate.status,
    message: typeof candidate.message === 'string' ? candidate.message : null
  }
}

/** 仅接受当前通道最新操作的异步响应，防止旧轮询覆盖后续保存结果。 */
export const isCurrentChannelOperationResponse = (currentOperationId: string | undefined, incomingOperationId: string): boolean =>
  currentOperationId === incomingOperationId

/** 依服务端重试时间有界轮询；终态或标签页卸载时立即停止。 */
export const waitForChannelOperation = async (
  operationId: string,
  readStatus: (id: string, signal: AbortSignal) => Promise<ChannelOperationStatus>,
  options: { signal: AbortSignal; timeoutMs?: number; now?: () => number } 
): Promise<ChannelOperationStatus | null> => {
  const now = options.now ?? Date.now
  const deadline = now() + (options.timeoutMs ?? 60_000)
  let status: ChannelOperationStatus | null = null

  while (!options.signal.aborted && now() < deadline) {
    status = await readStatus(operationId, options.signal)
    if (['Applied', 'Superseded', 'NeedsAttention'].includes(status.status)) return status

    const timeUntilRetry = status.nextAttemptAtUtc
      ? Date.parse(status.nextAttemptAtUtc) - now()
      : 1000
    const delayMs = Math.min(5000, Math.max(250, Number.isFinite(timeUntilRetry) ? timeUntilRetry : 1000))
    await delay(delayMs, options.signal)
  }

  return null
}

const delay = (milliseconds: number, signal: AbortSignal): Promise<void> => new Promise((resolve, reject) => {
  if (signal.aborted) {
    reject(new DOMException('通道状态查询已取消。', 'AbortError'))
    return
  }

  const timer = setTimeout(() => {
    signal.removeEventListener('abort', abort)
    resolve()
  }, milliseconds)
  const abort = () => {
    clearTimeout(timer)
    signal.removeEventListener('abort', abort)
    reject(new DOMException('通道状态查询已取消。', 'AbortError'))
  }
  signal.addEventListener('abort', abort, { once: true })
})
