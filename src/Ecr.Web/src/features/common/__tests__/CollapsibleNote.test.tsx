import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CollapsibleNote, noteStorageKey, readNoteCollapsed } from '@/features/common/CollapsibleNote';
import { testTheme } from '@/test/render';

/**
 * ✎ fg6 (human 08.11: "this part must not take up the whole window and must be collapsible"): the note
 * collapses, collapsed it shows one summary line, the choice is remembered per person, and without storage the page works.
 */

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient()}>
        <CollapsibleNote noteId="t" summary="Summary line">
          Details text
        </CollapsibleNote>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  window.localStorage.clear();
  vi.restoreAllMocks();
});

describe('CollapsibleNote (fg6)', () => {
  it('згортання ховає подробиці, лишає підсумок і пам’ятається', async () => {
    const user = userEvent.setup();
    show();

    const toggle = screen.getByRole('button', { name: /Summary line/ });
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(screen.getByText('Details text').hidden).toBe(false);

    await user.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(screen.getByText('Details text').hidden).toBe(true);
    // ⛔ The mutation "do not write to storage" gives null here.
    expect(readNoteCollapsed(noteStorageKey('t', undefined))).toBe(true);
  });

  it('збережений вибір відновлюється при наступному відкритті', () => {
    window.localStorage.setItem(noteStorageKey('t', undefined), '1');
    show();

    expect(screen.getByRole('button', { name: /Summary line/ }).getAttribute('aria-expanded')).toBe('false');
  });

  it('сховище недоступне — не падає, показує розгорнутим', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    show();

    expect(screen.getByRole('button', { name: /Summary line/ }).getAttribute('aria-expanded')).toBe('true');
  });
});
