import type { DesktopPluginComposerSurfaceContext, DesktopPluginHost } from '@dotcraft/plugin'

const BACKEND_ID = 'antigravity'

export interface AntigravityUsage {
  readonly soonestResetAtMs: number | null
  readonly limitReachedKind: string
  readonly validationUrl: string | null
}

export function antigravityProviderId({ provider }: DesktopPluginComposerSurfaceContext): string | null {
  return provider?.backendId === BACKEND_ID ? provider.id : null
}

export interface UsageFeed {
  get(providerId: string): AntigravityUsage | null
  watch(providerId: string, listener: () => void): () => void
}

export function startUsageFeed(host: DesktopPluginHost): UsageFeed & { dispose(): void } {
  const usage = new Map<string, AntigravityUsage | null>()
  const listeners = new Map<string, Set<() => void>>()
  const pending = new Map<string, boolean>()

  async function refresh(providerId: string): Promise<void> {
    if (pending.has(providerId)) {
      pending.set(providerId, true)
      return
    }
    pending.set(providerId, false)
    try {
      const result = await host.appServer.request('provider/auth/usage', { providerId }, 30_000)
      const resetAtMs = result.values?.reset_epoch_ms
      const validationUrl = result.labels?.validation_url
      usage.set(providerId, result.available && result.limitReachedKind ? {
        soonestResetAtMs: typeof resetAtMs === 'number' && Number.isFinite(resetAtMs) ? resetAtMs : null,
        limitReachedKind: result.limitReachedKind,
        validationUrl: typeof validationUrl === 'string' && validationUrl.startsWith('https://accounts.google.com/')
          ? validationUrl
          : null
      } : null)
      for (const listener of listeners.get(providerId) ?? []) listener()
    } catch {
      return
    } finally {
      const refreshAgain = pending.get(providerId)
      pending.delete(providerId)
      if (refreshAgain && listeners.has(providerId)) void refresh(providerId)
    }
  }

  const refreshWatched = (): void => {
    for (const providerId of listeners.keys()) void refresh(providerId)
  }
  const stops = [
    host.appServer.onNotification('turn/completed', refreshWatched),
    host.appServer.onNotification('turn/failed', refreshWatched)
  ]

  return {
    get: (providerId) => usage.get(providerId) ?? null,
    watch(providerId, listener) {
      const set = listeners.get(providerId) ?? new Set()
      listeners.set(providerId, set)
      set.add(listener)
      if (set.size === 1) void refresh(providerId)
      return () => {
        set.delete(listener)
        if (set.size === 0) listeners.delete(providerId)
      }
    },
    dispose() {
      for (const stop of stops) stop()
      listeners.clear()
    }
  }
}
