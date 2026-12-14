import { expect, it, vi } from 'vitest'
import { autostartArgument, autostartMatches, autostartName, clearAutostart, syncAutostart } from '../../src/main/autostart'
import { defaultWindowBehavior, isWindowBehavior } from '../../src/shared/contracts'

const original = 'X:\\Original\\codex-switch-NXT.exe'
const moved = 'X:\\Moved\\codex-switch-NXT.exe'
function setup(entries: { path: string; args?: string[]; scope?: 'user' | 'machine'; enabled?: boolean; name?: string }[]) {
  return {
    readEntries: async () => entries.map(e => ({
      name: autostartName, args: [autostartArgument], scope: 'user' as const, enabled: true, ...e
    })),
    setLoginItemSettings: vi.fn()
  }
}

it('validates startup and close preferences together and preserves the previous default behavior', () => {
  expect(defaultWindowBehavior).toEqual({ startAtLogin: false, loginMode: 'window', closeAction: 'quit' })
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'tray', closeAction: 'tray' })).toBe(true)
  expect(isWindowBehavior({ startAtLogin: true, loginMode: 'invisible', closeAction: 'tray' })).toBe(false)
  expect(isWindowBehavior({ startAtLogin: 'false', loginMode: 'window', closeAction: 'quit' })).toBe(false)
})

it('repairs the owned command after moving a portable folder and preserves an OS disable', async () => {
  const app = setup([{ path: original, enabled: false }])
  await syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).toHaveBeenCalledWith({
    name: autostartName, path: moved, args: [autostartArgument], openAtLogin: true, enabled: false
  })
})

it('avoids touching correct entries on startup, including user-disabled entries', async () => {
  const app = setup([{ path: moved, enabled: false }])
  await syncAutostart(app, moved, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it.each(['Svichka', 'CodexAccountSwitcher'])('leaves %s startup entries untouched', async name => {
  const path = 'X:/Original/' + (name === 'Svichka' ? 'Svichka' : 'Codex Account Switcher') + '.exe'
  const app = setup([{ name, path, enabled: false }])
  await syncAutostart(app, moved, false)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).toHaveBeenCalledExactlyOnceWith({
    name: 'codex-switch-NXT', path: moved, args: [autostartArgument], openAtLogin: true, enabled: true
  })
  await clearAutostart(app, moved)
  expect(app.setLoginItemSettings).toHaveBeenCalledTimes(1)
  expect(await autostartMatches(app, moved, false)).toBe(true)
})

it('ignores a similarly named login item targeting another executable', async () => {
  const app = setup([{ name: 'CodexAccountSwitcher', path: 'X:\\Moved\\Other.exe', enabled: false }])

  await syncAutostart(app, moved, false)

  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('allows explicit enable and disable and protects another installed edition during uninstall', async () => {
  const app = setup([{ path: moved, enabled: false }])
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ enabled: true, openAtLogin: true }))
  await clearAutostart(app, original)
  expect(app.setLoginItemSettings).toHaveBeenCalledTimes(1)
  await clearAutostart(app, moved)
  expect(app.setLoginItemSettings).toHaveBeenLastCalledWith(expect.objectContaining({ openAtLogin: false, path: moved }))
})

it('does not remove a machine startup item, another value name, or arguments unrelated to Switcher', async () => {
  const app = setup([{ path: moved, scope: 'machine' }, { path: moved, name: 'Other' }, { path: moved, args: [] }])
  await clearAutostart(app, moved)
  await syncAutostart(app, moved, false)
  await syncAutostart(app, moved, true, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
})

it('leaves a foreign legacy command alone and does not count it as an enabled Switcher', async () => {
  const app = setup([{ name: 'CodexAccountSwitcher', path: 'X:\\Moved\\Other.exe' }])
  await syncAutostart(app, moved, false, true)
  expect(app.setLoginItemSettings).not.toHaveBeenCalled()
  expect(await autostartMatches(app, moved, false)).toBe(true)
})
