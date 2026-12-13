// 业务说明：验证控制命令身份、重试有效期和大整数文本保持与设备控制契约一致。
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {test} from 'node:test'
import ts from 'typescript'

const source = readFileSync(new URL('../src/utils/controlCommand.ts', import.meta.url), 'utf8')
const compiled = ts.transpileModule(source, {
  compilerOptions: {
    module: ts.ModuleKind.ES2022,
    target: ts.ScriptTarget.ES2022
  }
}).outputText
const contract = await import(`data:text/javascript;base64,${Buffer.from(compiled).toString('base64')}`)

test('64 位控制目标保持原始十进制文本并区分相邻值', () => {
  const first = '9007199254740992'
  const next = '9007199254740993'

  assert.equal(contract.controlTargetText(first), first)
  assert.notEqual(
    contract.controlCommandIdentity('device.point', 'Raw', first),
    contract.controlCommandIdentity('device.point', 'Raw', next)
  )
})

test('同一点位、模式和值重试时复用原命令 ID 与绝对截止时间', () => {
  const identity = contract.controlCommandIdentity('device.point', 'Engineering', '15.0')
  let idCount = 0
  const createId = () => `command-${++idCount}`
  const first = contract.reuseOrCreateControlCommand(identity, null, 1000, createId)
  const retry = contract.reuseOrCreateControlCommand(identity, first, 90_000, createId)

  assert.deepEqual(retry, first)
  assert.equal(idCount, 1)
  assert.equal(first.expiresAt, new Date(31_000).toISOString())
})

test('改变点位、值模式或精确目标时创建新命令身份', () => {
  const original = contract.controlCommandIdentity('device.point', 'Raw', '10')
  const changedMode = contract.controlCommandIdentity('device.point', 'Engineering', '10')
  const changedTarget = contract.controlCommandIdentity('device.point', 'Raw', '11')
  const changedTag = contract.controlCommandIdentity('device.other', 'Raw', '10')

  assert.notEqual(original, changedMode)
  assert.notEqual(original, changedTarget)
  assert.notEqual(original, changedTag)
})
