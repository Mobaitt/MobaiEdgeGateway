/// <reference types="vite/client" />
// 业务说明：声明 Vue 单文件组件的 TypeScript 模块类型，使管理端页面可以导入并接受类型检查。

declare module '*.vue' {
  import type { DefineComponent } from 'vue'
  const component: DefineComponent<{}, {}, any>
  export default component
}
