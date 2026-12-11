// 业务说明：本模块负责创建 Vue 管理端应用并装配路由、状态和 UI 组件，保持前端交互与网关业务契约一致。
import { createApp } from 'vue'
import { createPinia } from 'pinia'
import ElementPlus from 'element-plus'
import * as ElementPlusIconsVue from '@element-plus/icons-vue'
import zhCn from 'element-plus/es/locale/lang/zh-cn'
import router from './router'
import App from './App.vue'
import { initializeTheme } from './composables/useTheme'
// 先加载组件库默认样式，再加载项目主题，避免默认白色按钮覆盖深色主题。
import 'element-plus/dist/index.css'
import './styles/theme.css'
import './styles/global.css'
import './styles/page-patterns.css'
import './styles/dialogs.scss'

// 应用启动前先恢复主题变量，避免页面首屏出现样式闪烁。
initializeTheme()

const app = createApp(App)

// 注册所有 Element Plus 图标
for (const [key, component] of Object.entries(ElementPlusIconsVue)) {
  app.component(key, component)
}

app.use(createPinia())
app.use(router)
app.use(ElementPlus, { locale: zhCn })

app.mount('#app')
