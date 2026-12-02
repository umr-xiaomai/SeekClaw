import { describe, expect, it } from 'vitest'
import { acpModeChoices, decodeAcpHistoryPreview, decodeAcpSession, decodeAcpStatus, decodeAcpUsage, isLocalAcpEvent, resolveAcpMode, stampClientSurface } from './acp.js'

describe('ACP desktop contract', () => {
  it('keeps missing or disabled status separate from enabled with an empty probe cache', () => {
    expect(decodeAcpStatus(undefined)).toBeUndefined()
    expect(decodeAcpStatus({ enabled: false, available: false })).toMatchObject({ enabled: false })
    expect(decodeAcpStatus({ enabled: true, available: false })).toMatchObject({ enabled: true, available: false })
  })

  it('constructs choices only from provider capabilities, including grouped options', () => {
    expect(decodeAcpSession({}).models).toEqual([])
    const session = decodeAcpSession({
      models: { currentModelId: 'one', availableModels: [{ modelId: 'one', name: 'Model One' }] },
      configOptions: [{ id: 'thought_level', currentValue: 'medium', options: [{
        options: [{ value: 'medium', name: 'Medium' }, { value: 'max', name: 'Max' }]
      }] }],
      promptCapabilities: { image: false }
    })
    expect(session.models).toEqual([{ id: 'one', name: 'Model One' }])
    expect(session.reasoning.map(({ id }) => id)).toEqual(['medium', 'max'])
    expect(session.currentReasoningId).toBe('medium')
    expect(session.supportsImages).toBe(false)
  })

  it('uses the advertised execution modes and prefers modern options over legacy modes', () => {
    const session = decodeAcpSession({
      modes: { currentModeId: 'plan', availableModes: [{ id: 'plan' }, { id: 'request-review' }] },
      configOptions: [{ id: 'execution_mode', category: 'mode', type: 'select', currentValue: 'default', options: [
        { value: 'default', name: 'Default' }, { value: 'accept-edits', name: 'Accept edits' },
        { options: [{ value: 'auto', name: 'Auto' }, { value: 'plan', name: 'Plan' }] },
        { value: 'turbo', name: 'Turbo' }
      ] }]
    })
    expect(acpModeChoices(session).map(({ id }) => id)).toEqual(['default', 'accept-edits', 'auto', 'plan'])
    expect(session.currentModeId).toBe('default')
    expect(resolveAcpMode(session)).toBe('plan')
    expect(resolveAcpMode({ ...session, currentModeId: 'auto' })).toBe('plan')
    expect(resolveAcpMode(session, 'accept-edits')).toBe('accept-edits')
    expect(resolveAcpMode(session, 'auto')).toBe('auto')
  })

  it('distinguishes a stale choice, an empty advertised list and missing legacy metadata', () => {
    const legacy = decodeAcpSession({ modes: { currentModeId: 'auto', availableModes: [{ id: 'default' }, { id: 'auto' }] } })
    expect(acpModeChoices(legacy).map(({ id }) => id)).toEqual(['default', 'auto'])
    expect(resolveAcpMode(legacy, 'accept-edits')).toBe('default')
    expect(resolveAcpMode(legacy, 'auto')).toBe('auto')
    const filtered = decodeAcpSession({
      modes: { availableModes: [{ id: 'plan' }] },
      configOptions: [{ id: 'mode', currentValue: 'turbo', options: [{ value: 'turbo' }, { value: 'request-review' }] }]
    })
    expect(acpModeChoices(filtered)).toEqual([])
    expect(resolveAcpMode(filtered)).toBeUndefined()
    expect(acpModeChoices(decodeAcpSession({ modes: { currentModeId: 'plan' } })).map(({ id }) => id)).toEqual(['plan', 'default'])
    expect(resolveAcpMode(decodeAcpSession({}))).toBe('plan')
  })

  it('keeps ACP RPC responses, capabilities, usage, turn content and approvals private', () => {
    expect(isLocalAcpEvent({ event: 'result', requestMethod: 'acp.status' })).toBe(true)
    expect(isLocalAcpEvent({ event: 'acp.session' })).toBe(true)
    expect(isLocalAcpEvent({ event: 'acp.usage' })).toBe(true)
    for (const event of ['delta', 'done', 'error', 'approval_request', 'session.title']) {
      expect(isLocalAcpEvent({ event, details: { backend: 'acp' } })).toBe(true)
      expect(isLocalAcpEvent({ event })).toBe(false)
    }
  })

  it('authenticates the surface independently of renderer claims', () => {
    const params = { clientSurface: 'desktop', message: 'test', acpMode: 'plan', acpHistoryMessageIds: [42], acpHistoryRevision: 'rev', acpModel: 'one', acpReasoning: 'high' }
    expect(stampClientSurface(params, 'lan')).toEqual({ clientSurface: 'lan', message: 'test' })
    expect(stampClientSurface({ ...params, clientSurface: 'lan' }, 'desktop')).toEqual(params)
  })

  it('decodes old and new history previews without changing the text or revision', () => {
    const history = { required: true, text: '用户：旧消息\n  Antigravity：答复', revision: 'exact-revision' }
    expect(decodeAcpHistoryPreview(history)).toEqual({ ...history, options: [] })
    expect(decodeAcpHistoryPreview({ required: false, text: null, revision: null, options: [] })).toEqual({ required: false })
    expect(decodeAcpHistoryPreview({ ...history, revision: null })).toBeUndefined()
    expect(decodeAcpHistoryPreview({ ...history, options: [
      { messageId: 42, preview: '旧轮次' }, { messageId: 42, preview: '重复轮次' },
      { messageId: 1.5, preview: '小数' }, { messageId: 0, preview: '零' },
      { messageId: -1, preview: '负数' }, { messageId: '43', preview: '非数字' },
      { messageId: Number.MAX_SAFE_INTEGER + 1, preview: '不精确整数' },
      { messageId: 44, preview: '  ' }, { messageId: 45, preview: '另一个旧轮次' }
    ] })).toEqual({ ...history, options: [{ messageId: 42, preview: '旧轮次' }, { messageId: 45, preview: '另一个旧轮次' }] })
  })

  it('only displays measured context usage', () => {
    expect(decodeAcpUsage({ used: 100, size: 200 })).toEqual({ used: 100, size: 200 })
    expect(decodeAcpUsage({ used: 205, size: 200 })).toEqual({ used: 205, size: 200 })
    expect(decodeAcpUsage({ used: '100', size: 200 })).toBeUndefined()
    expect(decodeAcpUsage({ used: 0, size: 0 })).toBeUndefined()
    expect(decodeAcpUsage({ size: 200 })).toBeUndefined()
  })
})
