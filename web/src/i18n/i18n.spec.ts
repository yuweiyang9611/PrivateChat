import { describe, expect, it } from 'vitest'
import en from './en'
import zhCN from './zh-CN'

function leafMessages(locale: Record<string, unknown>, prefix = ''): [string, unknown][] {
  return Object.entries(locale).flatMap(([key, value]): [string, unknown][] => {
    const path = prefix ? `${prefix}.${key}` : key
    if (value && typeof value === 'object' && !Array.isArray(value) && Object.keys(value).length) {
      return leafMessages(value as Record<string, unknown>, path)
    }
    return [[path, value]]
  })
}

// Preserve repeated placeholders as well as their names. Translators may reorder them.
function placeholders(message: string) {
  return (message.match(/\{[^{}]+\}/g) ?? []).sort()
}

describe('locale messages', () => {
  const chinese = new Map(leafMessages(zhCN))
  const english = new Map(leafMessages(en))

  it('has the same leaf keys in both locales', () => {
    expect([...english.keys()].sort()).toEqual([...chinese.keys()].sort())
  })

  it('has a non-empty string at every leaf in both locales', () => {
    for (const [locale, messages] of [['zh-CN', chinese], ['en', english]] as const) {
      for (const [key, value] of messages) {
        expect(value, `${locale}.${key}`).toEqual(expect.stringMatching(/\S/))
      }
    }
  })

  it('preserves placeholders in each plural form, including repeated tokens', () => {
    for (const [key, source] of chinese) {
      const translation = english.get(key)
      expect.assert(typeof source === 'string' && typeof translation === 'string', key)
      expect(translation.split('|').map(placeholders), key).toEqual(source.split('|').map(placeholders))
    }
  })

  it('has no untranslated CJK characters in the English messages', () => {
    for (const [key, value] of english) {
      expect(value, key).not.toMatch(/[\u4e00-\u9fff]/u)
    }
  })
})
