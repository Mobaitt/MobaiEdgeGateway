// 业务说明：把已提交的通道配置变更与运行时应用状态分开跟踪，避免前端误报“已生效”。
import {onBeforeUnmount, ref} from 'vue'
import {ElMessage} from 'element-plus'
import {getChannelOperationStatus, retryChannelOperation} from '@/api/channel'
import {
  readChannelOperationMutation,
  isCurrentChannelOperationResponse,
  waitForChannelOperation,
  type ChannelOperationStatus
} from '@/utils/channelOperation'

export const useChannelOperationMonitor = (onSettled?: () => void) => {
  const statuses = ref<Record<number, ChannelOperationStatus>>({})
  const currentOperationIds = new Map<number, string>()
  const controllers = new Map<string, AbortController>()

  const observeMutation = (response: unknown, fallbackChannelId?: number): boolean => {
    const mutation = readChannelOperationMutation(response)
    if (!mutation) return false
    const channelId = mutation.channelId ?? fallbackChannelId
    if (channelId !== undefined) {
      const previousId = currentOperationIds.get(channelId)
      if (previousId && previousId !== mutation.operationId) {
        controllers.get(previousId)?.abort()
        delete statuses.value[channelId]
      }
      currentOperationIds.set(channelId, mutation.operationId)
    }
    controllers.get(mutation.operationId)?.abort()
    if (mutation.applied) {
      if (channelId !== undefined) {
        const next = { ...statuses.value }
        delete next[channelId]
        statuses.value = next
      }
      return true
    }

    const controller = new AbortController()
    controllers.set(mutation.operationId, controller)
    void poll(mutation.operationId, channelId, controller)
    return true
  }

  const poll = async (operationId: string, channelId: number | undefined, controller: AbortController) => {
    try {
      const finalStatus = await waitForChannelOperation(operationId, async (id, signal) => {
        const response = await getChannelOperationStatus(id, signal) as { data?: ChannelOperationStatus }
        const status = response?.data
        if (!status) throw new Error('通道变更状态响应为空。')
        const targetChannelId = status.channelId || channelId
        if (targetChannelId !== undefined && isCurrentChannelOperationResponse(currentOperationIds.get(targetChannelId), id))
          statuses.value = { ...statuses.value, [targetChannelId]: status }
        return status
      }, { signal: controller.signal, timeoutMs: 60_000 })

      if (!finalStatus) {
        ElMessage.warning('通道配置已保存，运行时仍在恢复；可稍后刷新查看状态。')
        return
      }

      const targetChannelId = finalStatus.channelId || channelId
      if (targetChannelId !== undefined && !isCurrentChannelOperationResponse(currentOperationIds.get(targetChannelId), operationId)) return
      if (finalStatus.status === 'Applied') {
        if (targetChannelId !== undefined) {
          const next = { ...statuses.value }
          delete next[targetChannelId]
          statuses.value = next
        }
        ElMessage.success('通道配置已在运行时生效。')
        onSettled?.()
      } else if (finalStatus.status === 'Superseded') {
        ElMessage.warning('该通道变更已被更新的配置覆盖。')
        onSettled?.()
      } else if (finalStatus.status === 'NeedsAttention') {
        ElMessage.error(finalStatus.lastFailure || '通道变更需要人工处理，可核对目标后重试。')
        onSettled?.()
      }
    } catch (error) {
      if (!controller.signal.aborted)
        ElMessage.error(`查询通道变更状态失败：${(error as Error)?.message || '未知错误'}`)
    } finally {
      if (controllers.get(operationId) === controller) controllers.delete(operationId)
    }
  }

  const restorePersistedOperations = (operations: ChannelOperationStatus[]) => {
    for (const controller of controllers.values()) controller.abort()
    controllers.clear()
    currentOperationIds.clear()
    statuses.value = {}

    for (const status of operations) {
      currentOperationIds.set(status.channelId, status.operationId)
      if (!['PendingApply', 'RetryWaiting', 'NeedsAttention'].includes(status.status)) continue

      statuses.value = {...statuses.value, [status.channelId]: status}
      if (status.status === 'NeedsAttention') continue

      const controller = new AbortController()
      controllers.set(status.operationId, controller)
      void poll(status.operationId, status.channelId, controller)
    }
  }

  const retry = async (operationId: string) => {
    try {
      const response = await retryChannelOperation(operationId)
      const mutation = readChannelOperationMutation(response)
      if (mutation?.applied) {
        if (mutation.channelId !== undefined) {
          const previousId = currentOperationIds.get(mutation.channelId)
          if (previousId && previousId !== operationId) controllers.get(previousId)?.abort()
          currentOperationIds.set(mutation.channelId, operationId)
          const next = { ...statuses.value }
          delete next[mutation.channelId]
          statuses.value = next
        }
        controllers.get(operationId)?.abort()
        ElMessage.success('通道变更已在运行时生效。')
      } else {
        observeMutation(response)
      }
      onSettled?.()
    } catch (error) {
      ElMessage.error(`重试通道变更失败：${(error as Error)?.message || '未知错误'}`)
    }
  }

  onBeforeUnmount(() => {
    for (const controller of controllers.values()) controller.abort()
    controllers.clear()
  })

  return {statuses, observeMutation, restorePersistedOperations, retry}
}
