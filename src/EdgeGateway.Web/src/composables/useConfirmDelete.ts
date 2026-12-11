// 业务说明：本模块负责可复用的页面状态与交互行为，保持前端交互与网关业务契约一致。
import { ElMessageBox, ElMessage } from 'element-plus'

/** 定义网关设备接入和采集管理所需的 ConfirmDeleteOptions 数据结构，保持表单字段与后端接口契约一致。 */
export interface ConfirmDeleteOptions {
  title?: string
  message: string
  confirmText?: string
  cancelText?: string
  onConfirm: () => Promise<void> | void
  successMessage?: string
}

/**
 * 统一的删除确认弹窗逻辑，执行成功后可选刷新列表并提示
 */
/** 删除指定的网关设备接入和采集管理记录，调用方应在成功后刷新相关列表或映射。 */
export function useConfirmDelete() {
  const confirm = async (options: ConfirmDeleteOptions) => {
    const {
      title = '删除确认',
      message,
      confirmText = '删除',
      cancelText = '取消',
      onConfirm,
      successMessage = '删除成功'
    } = options

    try {
      await ElMessageBox.confirm(message, title, {
        type: 'warning',
        confirmButtonText: confirmText,
        cancelButtonText: cancelText,
        confirmButtonClass: 'el-button--danger'
      })
      await onConfirm()
      ElMessage.success(successMessage)
    } catch (e) {
      if (e !== 'cancel') throw e
    }
  }
  return { confirm }
}
