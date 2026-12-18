// 业务说明：验证通道配置已提交与运行时真正生效之间的异步状态契约。
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {test} from 'node:test'
import ts from 'typescript'

const compileTypeScript = path => {
  const source = readFileSync(new URL(path, import.meta.url), 'utf8')
  const compiled = ts.transpileModule(source, {
    compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022}
  }).outputText
  return import(`data:text/javascript;base64,${Buffer.from(compiled).toString('base64')}`)
}

const [channelOperation, controlCommand] = await Promise.all([
  compileTypeScript('../src/utils/channelOperation.ts'),
  compileTypeScript('../src/utils/controlCommand.ts')
])

test('HTTP 202 的嵌套响应保持待应用状态，不被当成运行时成功', () => {
  const mutation = channelOperation.readChannelOperationMutation({
    data: {operationId: 'op-42', channelId: 7, targetRevision: 9, applied: false, status: 'RetryWaiting'}
  })

  assert.deepEqual(mutation, {
    operationId: 'op-42', channelId: 7, targetRevision: 9, applied: false, status: 'RetryWaiting', message: null
  })
  assert.equal(channelOperation.readChannelOperationMutation({status: 202}), null)
})

test('已应用或被覆盖的通道操作进入终态后只查询一次', async () => {
  for (const finalState of ['Applied', 'Superseded', 'NeedsAttention']) {
    let reads = 0
    const result = await channelOperation.waitForChannelOperation('op-42', async id => {
      reads += 1
      assert.equal(id, 'op-42')
      return {operationId: id, channelId: 7, targetRevision: 9, operationType: 'Update', status: finalState,
        attempts: 1, createdAtUtc: '', updatedAtUtc: ''}
    }, {signal: new AbortController().signal, now: () => 0})

    assert.equal(result.status, finalState)
    assert.equal(reads, 1)
  }
})

test('新通道操作到达后，旧轮询响应不再匹配当前代际', () => {
  const current = new Map([[7, 'new-operation']])
  assert.equal(channelOperation.isCurrentChannelOperationResponse(current.get(7), 'old-operation'), false)
  assert.equal(channelOperation.isCurrentChannelOperationResponse(current.get(7), 'new-operation'), true)

  const monitor = readFileSync(new URL('../src/composables/useChannelOperationMonitor.ts', import.meta.url), 'utf8')
  assert.match(monitor, /isCurrentChannelOperationResponse\(currentOperationIds\.get\(targetChannelId\), id\)/)
  assert.match(monitor, /previousId !== mutation\.operationId/)
  assert.match(monitor, /restorePersistedOperations/)
  assert.match(monitor, /status\.status === 'NeedsAttention'/)

  const channelsPage = readFileSync(new URL('../src/views/ChannelsView.vue', import.meta.url), 'utf8')
  const mappingsPage = readFileSync(new URL('../src/views/MappingsView.vue', import.meta.url), 'utf8')
  assert.match(channelsPage, /getLatestChannelOperations\(\)/)
  assert.match(channelsPage, /restorePersistedOperations\(operationResponse\?\.data \?\? \[\]\)/)
  assert.match(mappingsPage, /getLatestChannelOperation\(channelId\.value\)/)
})

test('点位命令只接受当前弹窗的响应，且旧查询不能改写新命令登记', () => {
  assert.equal(controlCommand.isCurrentControlCommand('new-command', 'old-command', 6, 6, 12, 12), false)
  assert.equal(controlCommand.isCurrentControlCommand('new-command', 'new-command', 6, 6, 12, 12), true)
  assert.equal(controlCommand.isCurrentControlCommand('new-command', 'new-command', 8, 6, 12, 12), false)

  const values = new Map()
  const storage = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, value),
    removeItem: key => values.delete(key)
  }
  const command = (commandId, state) => ({
    deviceId: 6, dataPointId: 12, tag: 'unit.point', identity: commandId, commandId,
    valueMode: 'Raw', exactValue: '1', isBoolean: false, expiresAt: '2099-01-01T00:00:00.000Z',
    state, registeredAt: '2026-12-18T00:00:00.000Z'
  })
  controlCommand.savePendingControlCommand('gateway-a', 'operator-a', command('new-command', 'Writing'), storage)
  controlCommand.updatePendingControlCommand('gateway-a', 'operator-a', 6, 12,
    {state: 'Confirmed'}, storage, Date.now(), 'old-command')
  const latest = controlCommand.findPendingControlCommand(
    controlCommand.readControlCommandRegistry('gateway-a', 'operator-a', storage), 6, 12)
  assert.equal(latest.commandId, 'new-command')
  assert.equal(latest.state, 'Writing')

  const page = readFileSync(new URL('../src/views/DataPointsView.vue', import.meta.url), 'utf8')
  assert.match(page, /isCurrentControlCommand\(pendingControlCommand\.value\?\.commandId, commandId/)
  assert.match(page, /Date\.now\(\), commandId\)/)
})

test('认证过期只清理当前标签页命令索引，不碰服务端审计或其他会话数据', () => {
  const values = new Map([
    ['edge-gateway.pending-control.v1:gateway-a:operator-a', 'pending-command'],
    ['edge-gateway.pending-control.v1:gateway-b:operator-b', 'other-session'],
    ['ui.theme', 'dark']
  ])
  const storage = {
    get length() { return values.size },
    key: index => [...values.keys()][index] ?? null,
    removeItem: key => values.delete(key)
  }

  controlCommand.clearPendingControlRegistriesOnLogout(storage)

  assert.deepEqual([...values.keys()], ['ui.theme'])
})
