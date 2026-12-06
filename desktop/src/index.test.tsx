import { act, cleanup, render, screen } from '@testing-library/react'
import type { ComponentType, ReactNode } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { activate } from './index'

type Surface = ComponentType<{ context: Record<string, unknown>; children?: ReactNode }>

function setup(usage: Record<string, unknown>) {
  const surfaces = new Map<string, Surface>()
  const notifications = new Map<string, () => void>()
  let current = usage
  const request = vi.fn(async () => current)
  const host = {
    environment: { locale: 'en' },
    effect: (fn: () => unknown) => fn(),
    appServer: {
      request,
      onNotification: (method: string, listener: () => void) => {
        notifications.set(method, listener)
        return () => notifications.delete(method)
      }
    },
    ui: {
      wrap: (name: string, component: Surface) => surfaces.set(name, component),
      add: (name: string, component: Surface) => surfaces.set(name, component)
    }
  }
  void activate(host as never)
  return {
    request,
    hasSurface: (name: string) => surfaces.has(name),
    surface: (name: string) => surfaces.get(name)!,
    notify: (method: string) => notifications.get(method)?.(),
    update: (next: Record<string, unknown>) => { current = next }
  }
}

const context = (backendId: string | null) => ({ minimalChrome: false, provider: { id: 'ag', backendId } })

describe('Antigravity desktop module', () => {
  afterEach(() => {
    cleanup()
    vi.useRealTimers()
  })

  it('leaves composer.status.subscription to DotCraft and only activates limit notices for antigravity', () => {
    const plugin = setup({ available: true })
    expect(plugin.hasSurface('composer.status.subscription')).toBe(false)

    const Notice = plugin.surface('composer.before')
    render(<Notice context={context('other')} />)
    expect(screen.queryByRole('status')).toBeNull()
    expect(plugin.request).not.toHaveBeenCalled()
  })

  it('refreshes after a failed turn during the mount request and offers account verification', async () => {
    const verificationUrl = 'https://accounts.google.com/verify?session=example'
    const plugin = setup({
      available: true,
      limitReachedKind: 'validation_required',
      labels: { validation_url: verificationUrl }
    })
    let finishMountRequest!: (result: Record<string, unknown>) => void
    plugin.request.mockReturnValueOnce(new Promise((resolve) => { finishMountRequest = resolve }))
    const Notice = plugin.surface('composer.before')
    render(<Notice context={context('antigravity')} />)
    expect(plugin.request).toHaveBeenCalledWith('provider/auth/usage', { providerId: 'ag' }, 30_000)
    expect(screen.queryByRole('status')).toBeNull()

    plugin.notify('turn/failed')
    await act(async () => finishMountRequest({ available: false }))

    expect(plugin.request).toHaveBeenCalledTimes(2)
    expect(screen.getByRole('link', { name: /\S/ }).getAttribute('href')).toBe(verificationUrl)
  })

  it('shows the reported limit on mount and clears it on turn completion without polling', async () => {
    vi.useFakeTimers()
    const plugin = setup({ available: true, limitReachedKind: 'credits_exhausted' })
    const Notice = plugin.surface('composer.before')
    await act(async () => { render(<Notice context={context('antigravity')} />) })
    expect(screen.getByRole('status')).toBeTruthy()

    plugin.update({ available: false })
    await act(async () => { await vi.advanceTimersByTimeAsync(20 * 60_000) })
    expect(plugin.request).toHaveBeenCalledTimes(1)

    await act(async () => plugin.notify('turn/completed'))
    expect(plugin.request).toHaveBeenCalledTimes(2)
    expect(screen.queryByRole('status')).toBeNull()
  })
})
