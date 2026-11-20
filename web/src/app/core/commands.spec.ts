import { comboOf } from './commands'

const key = (
  key: string,
  code: string,
  mods: Partial<Record<'ctrlKey' | 'altKey' | 'shiftKey', boolean>> = {},
) => ({
  key,
  code,
  ctrlKey: false,
  metaKey: false,
  altKey: false,
  shiftKey: false,
  ...mods,
})

describe('comboOf', () => {
  it('reads digits from the physical key, so the Czech digit row rates photos', () => {
    expect(comboOf(key('š', 'Digit3'))).toBe('3')
    expect(comboOf(key('3', 'Digit3'))).toBe('3')
    expect(comboOf(key('3', 'Numpad3'))).toBe('3')
  })

  it('reads - and = from their position too (Czech types = and ´ there)', () => {
    expect(comboOf(key('=', 'Minus'))).toBe('-')
    expect(comboOf(key('´', 'Equal'))).toBe('=')
    expect(comboOf(key('+', 'NumpadAdd'))).toBe('=')
  })

  it('reads letters from the typed character, so QWERTZ Z is Z', () => {
    expect(comboOf(key('z', 'KeyY'))).toBe('Z')
    expect(comboOf(key('p', 'KeyP'))).toBe('P')
  })

  it('orders modifiers Ctrl, Alt, Shift', () => {
    expect(comboOf(key('E', 'KeyE', { ctrlKey: true, shiftKey: true }))).toBe('Ctrl+Shift+E')
    expect(comboOf(key(' ', 'Space'))).toBe('Space')
    expect(comboOf(key('Escape', 'Escape'))).toBe('Escape')
  })
})
