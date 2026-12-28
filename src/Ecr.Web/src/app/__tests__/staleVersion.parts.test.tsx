import { Suspense, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { isStaleVersion, NewVersionBanner, resetStaleVersion } from '@/app/staleVersion';
import { lazyPart } from '@/shared/ui/lazyPart';
import { loadTwice } from '@/shared/ui/partFailures';

/** The banner «A new version is installed» and the parts that answer for a failed load themselves. */
beforeEach(() => {
  resetStaleVersion();
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
});
afterEach(() => {
  resetStaleVersion();
  vi.restoreAllMocks();
});

/** As `__vitePreload` does: says the failure to the window, then rejects. */
async function failed(): Promise<never> {
  await Promise.resolve();
  const error = new TypeError('Failed to fetch dynamically imported module');
  window.dispatchEvent(Object.assign(new Event('vite:preloadError', { cancelable: true }), { payload: error }));
  throw error;
}
const Field = (): JSX.Element => <input aria-label="date" />;
const banner = (): HTMLElement | null => screen.queryByTestId('new-version-banner');

it('a part with «Try again» of its own: no banner, neither beside its message nor after it has come', async () => {
  const load = vi.fn<() => Promise<{ default: typeof Field }>>(failed);
  const Part = lazyPart(load);
  render(<MantineProvider><NewVersionBanner /><Suspense fallback="loading"><Part /></Suspense></MantineProvider>);
  const again = await screen.findByRole('button', { name: /common\.partTryAgain/ });
  expect(banner()).toBeNull();
  expect(isStaleVersion()).toBe(false);

  load.mockResolvedValue({ default: Field });
  fireEvent.click(again);
  expect(await screen.findByLabelText('date')).toBeDefined();
  expect(banner()).toBeNull();
});

it('a load nobody answers for keeps the banner, whatever the parts beside it say', async () => {
  render(<MantineProvider><NewVersionBanner /></MantineProvider>);
  await act(async () => {
    await failed().catch(() => undefined);
    await expect(loadTwice(failed)).rejects.toThrow();
  });
  expect(banner()).not.toBeNull();
});
