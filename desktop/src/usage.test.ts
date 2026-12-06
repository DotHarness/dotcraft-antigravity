import type { DesktopPluginHost } from '@dotcraft/plugin'
import { expect, it } from 'vitest'
import { startUsageFeed } from './usage'

it('uses the observed reset epoch from the passive status response', async () => {
  const resetAtMs = Date.UTC(2026, 11, 6, 12)
  const feed = startUsageFeed({
    appServer: {
      request: async () => ({
        available: true,
        limitReachedKind: 'quota_reached',
        values: { reset_epoch_ms: resetAtMs }
      }),
      onNotification: () => () => {}
    }
  } as unknown as DesktopPluginHost)

  await new Promise<void>((resolve) => feed.watch('ag', resolve))

  expect(feed.get('ag')?.soonestResetAtMs).toBe(resetAtMs)
  feed.dispose()
})
