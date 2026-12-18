// 业务说明：本模块负责页面路由、登录拦截和访问权限，保持前端交互与网关业务契约一致。
import { createRouter, createWebHashHistory, type RouteRecordRaw } from 'vue-router'

const routes: RouteRecordRaw[] = [
  {
    path: '/',
    component: () => import('@/layouts/MainLayout.vue'),
    redirect: '/dashboard',
    children: [
      {
        path: 'dashboard',
        name: 'Dashboard',
        component: () => import('@/views/DashboardView.vue'),
        meta: { title: '系统总览', icon: 'DataAnalysis' }
      },
      {
        path: 'devices',
        name: 'Devices',
        component: () => import('@/views/DevicesView.vue'),
        meta: { title: '设备管理', icon: 'Monitor' }
      },
      {
        path: 'devices/:id/datapoints',
        name: 'DataPoints',
        component: () => import('@/views/DataPointsView.vue'),
        meta: { title: '数据点管理', hidden: true }
      },
      {
        path: 'datapoint-templates',
        name: 'DataPointTemplates',
        component: () => import('@/views/DataPointTemplatesView.vue'),
        meta: { title: '点位模板', icon: 'Files' }
      },
      {
        path: 'channels',
        name: 'Channels',
        component: () => import('@/views/ChannelsView.vue'),
        meta: { title: '发送通道', icon: 'Share' }
      },
      {
        path: 'channels/:id/mappings',
        name: 'Mappings',
        component: () => import('@/views/MappingsView.vue'),
        meta: { title: '数据点映射', hidden: true }
      },
      {
        path: 'rules',
        name: 'Rules',
        component: () => import('@/views/RulesView.vue'),
        meta: { title: '规则管理', icon: 'Setting' }
      },
      {
        path: 'gateway-fleet',
        name: 'GatewayFleet',
        component: () => import('@/views/GatewayFleetView.vue'),
        meta: { title: '网关管理', icon: 'Connection', systemAdminOnly: true }
      },
      {
        path: 'control-logs',
        name: 'ControlLogs',
        component: () => import('@/views/ControlAuditView.vue'),
        meta: { title: '控制日志', icon: 'Document', controlAuditVisible: true }
      }
    ]
  }
]

const router = createRouter({
  history: createWebHashHistory(),
  routes
})

router.afterEach((to) => {
  const title = typeof to.meta.title === 'string' ? to.meta.title : ''
  document.title = title ? `${title} - EdgeGateway` : 'EdgeGateway'
})

export default router
