import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Button, MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { LazyCreateMappingModal } from '@/features/mapping/lazyCreateMappingModal';

/**
 * WCAG 2.4.3: "Add mapping" (`lazyCreateMappingModal.tsx`, D-132) — clicked EARLIER than the form chunk arrived.
 *
 * ⛔ The dialog mounts ALREADY open, Mantine's `returnFocus` does not see the `opened` false → true transition, and without
 * the wrapper's `useRestoreFocus` focus would fall onto `BODY` after closing.
 *
 * ⚠ The gate is `use(promise)` in the substituted component, NOT an `await` in the `vi.mock` factory, and the click only after `loaded`
 * (the same technique as `VersionDiffButton.lateChunk.test.tsx`): the wrapper is always mounted and loads the chunk at once,
 * and a second `import()` of the same module while the async factory is still running would be answered by vitest with the real module.
 *
 * Mutation proof: remove `useRestoreFocus(props.opened)` from `LazyCreateMappingModal` — the test goes red.
 *
 * ⚠ The catalogue is not loaded: `t()` gives `⟦key⟧`.
 */
const chunk = vi.hoisted(() => {
  let release: () => void = () => undefined;
  const ready = new Promise<void>((resolve) => {
    release = resolve;
  });

  return { ready, open: () => release(), loaded: false as boolean };
});

vi.mock('@/features/mapping/CreateMappingModal', async (importOriginal) => {
  const { createElement, use } = await import('react');
  const actual = await importOriginal<typeof import('@/features/mapping/CreateMappingModal')>();
  function LateModal(props: Parameters<typeof actual.CreateMappingModal>[0]): ReturnType<typeof actual.CreateMappingModal> {
    use(chunk.ready);

    return createElement(actual.CreateMappingModal, props);
  }

  chunk.loaded = true;

  return { ...actual, CreateMappingModal: LateModal };
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('«Add mapping»: фокус після закриття, коли чанк запізнився', () => {
  it('клік → чанк приїхав → Esc → фокус знову на кнопці', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })),
    );

    function Harness(): JSX.Element {
      const [opened, setOpened] = useState(false);

      return (
        <>
          <Button onClick={() => setOpened(true)}>Add mapping</Button>
          <LazyCreateMappingModal
            sourceEntityId={5}
            opened={opened}
            onClose={() => setOpened(false)}
            onCreated={() => undefined}
          />
        </>
      );
    }

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Harness />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await waitFor(() => expect(chunk.loaded).toBe(true));
    // One more macrotask — so vitest has time to put the finished module into the registry.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    const opener = screen.getByRole('button', { name: 'Add mapping' });
    opener.focus();
    // ⛔ The click INSIDE the awaited `act`: the form is mounted and waits in `use` already. `fireEvent` alone renders it in a synchronous
    // `act`, and a component that suspends there is never tried again (React warns "suspended inside an `act` scope, but the `act` call
    // was not awaited"): no dialog, however long the test waits.
    await act(async () => {
      fireEvent.click(opener);
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    // The dialog is not there yet: the chunk is "in transit", and `opened` is already `true`.
    expect(screen.queryByRole('dialog')).toBeNull();

    chunk.open();
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));

    // There is no "Cancel" in the form — we close with Esc (Mantine `Modal`, `closeOnEscape`).
    fireEvent.keyDown(dialog, { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(opener));
  });
});
