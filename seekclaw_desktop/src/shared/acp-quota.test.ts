import { describe, expect, it } from 'vitest'
import {
  acpQuotaGroupRemaining, findAcpQuotaGroup, formatAcpQuotaPercent, formatAcpQuotaReset,
  type AcpQuotaSnapshot
} from './acp-quota.js'

const snapshot = {
  groups: [
    { label: 'Group A', models: ['Nebula 7.2 Neon', 'Orchestrator (Neon)'], limits: [
      { kind: 'weekly', remainingPercent: 0 }, { kind: 'fiveHour', disabled: true }
    ] },
    { label: 'Group B', models: ['Other Model', 'Other Model High'], limits: [
      { kind: 'weekly', remainingPercent: 97.77 }, { kind: 'fiveHour', remainingPercent: 95.54 }
    ] }
  ]
} satisfies AcpQuotaSnapshot

describe('ACP quota presentation', () => {
  it('matches reported names and CLI IDs with namespacing and effort suffixes', () => {
    expect(findAcpQuotaGroup(snapshot, 'opaque-id', '  NEBULA  7.2   NEON ')).toBe(snapshot.groups[0])
    expect(findAcpQuotaGroup(snapshot, 'provider/nebula-7-2-neon:high')).toBe(snapshot.groups[0])
    expect(findAcpQuotaGroup(snapshot, 'orchestrator_neon_xhigh')).toBe(snapshot.groups[0])
  })

  it('keeps exact IDs ahead of the effort suffix fallback', () => {
    const twoGroups = {
      groups: [{ label: 'Other', models: ['Other Model'], limits: [] },
        { label: 'Other High', models: ['Other Model High'], limits: [] }]
    }
    expect(findAcpQuotaGroup(twoGroups, 'other-model-high')).toBe(twoGroups.groups[1])
  })

  it('leaves unconfirmed, unknown, and ambiguous models unmatched', () => {
    expect(findAcpQuotaGroup(snapshot)).toBeUndefined()
    expect(findAcpQuotaGroup(snapshot, 'nebula-7-2-carbon')).toBeUndefined()
    expect(findAcpQuotaGroup({ groups: [snapshot.groups[0]!, snapshot.groups[0]!] }, 'nebula-7-2-neon')).toBeUndefined()
  })

  it('uses the tightest applicable quota, retaining reported zero', () => {
    expect(acpQuotaGroupRemaining(snapshot.groups[0])).toBe(0)
    expect(acpQuotaGroupRemaining(snapshot.groups[1])).toBe(95.54)
    expect(acpQuotaGroupRemaining({ label: 'Unavailable', models: [], limits: [
      { kind: 'weekly', remainingPercent: 101 }, { kind: 'fiveHour', remainingPercent: 45, disabled: true }
    ] })).toBeUndefined()
  })

  it('preserves quota boundaries and avoids presenting expired reset times as fresh', () => {
    const now = 1_800_000_000_000
    expect(formatAcpQuotaPercent(0)).toBe('0%')
    expect(formatAcpQuotaPercent(0.004)).toBe('<0.01%')
    expect(formatAcpQuotaPercent(99.998)).toBe('>99.99%')
    expect(formatAcpQuotaReset(now + 1000, now)).toBe('约 1 分钟后重置')
    expect(formatAcpQuotaReset(now + 2 * 86_400_000 + 18 * 3_600_000 + 15 * 60_000, now)).toBe('约 2 天 18 小时 15 分钟后重置')
    expect(formatAcpQuotaReset(now, now)).toBe('等待额度更新')
    expect(formatAcpQuotaReset(undefined, now)).toBeUndefined()
  })
})
