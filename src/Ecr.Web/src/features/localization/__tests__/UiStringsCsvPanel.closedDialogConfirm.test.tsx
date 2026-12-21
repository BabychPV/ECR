import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { UiStringsCsvPanel } from '@/features/localization/UiStringsCsvPanel';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149: «Apply» of the interface strings (CSV) import report applies the file EXACTLY once.
 *
 * ⛔ The hole (probe on base 826f654e4, real panel): the «Apply» spinner turns on only after 100 ms
 * (`usePendingLoading`), and the handler checked only `file !== null`. The second click of a double click, while the
 * write is in flight, sent a second `POST /api/v1/ui-strings/import?lang=ru&dryRun=false` with the same file
 * (window 1); the same — while the panel waits for the `['ui-strings']` catalogue re-read (window 2, dialog open).
 * After closing, the dialog body is unmounted together with the report — the button is detached (window 3 is closed on the base too).
 *
 * Protection: `if (file === null || apply.isPending) return;` — one write per opening; a server refusal clears
 * `isPending`, so a retry after an error works.
 *
 * Mutation proof: remove `|| apply.isPending` → red
 * (`expected [ …(3) ] to deeply equal [ …(2) ]` — check + TWO applies).
 */

function Catalog(): null {
  useQuery({ queryKey: ['ui-strings', 'editor'], queryFn: () => apiFetch<unknown>('/api/v1/ui-strings/editor') });
  return null;
}

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return {
      userId: 1,
      userName: 'admin',
      language: 'en',
      permissions: ['System.ManageLocalization'],
      isSimulation: false,
      denies: [],
      grants: {},
      mustChangePassword: false,
      simulatedForUserId: null,
    };
  }
  if (url.endsWith('/api/v1/languages')) {
    return [
      { code: 'en', nameNative: 'English', isDefault: true, isActive: true },
      { code: 'ru', nameNative: 'Русский', isDefault: false, isActive: true },
    ];
  }

  return {};
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: UiStringsCsvPanel «Apply» — один запис на перевірений файл', () => {
  it('подвійний клік, очікування каталогу і закритий діалог — рівно один POST dryRun=false', async () => {
    const report = { added: 1, updated: 0, unchanged: 0, errors: [], revision: 5 };
    const server = holdWrites({ read, write: () => ({ body: report }) });
    const gate = gateReads();
    renderKeepMounted(
      <>
        <Catalog />
        <UiStringsCsvPanel language="ru" />
      </>,
    );

    const picker = await screen.findByTestId('ui-strings-csv-file');
    fireEvent.change(picker, { target: { files: [new File(['key,value\na,b'], 'ru.csv', { type: 'text/csv' })] } });
    await waitFor(() => {
      expect(server.sent).toHaveLength(1);
    });
    server.release();
    const apply = await screen.findByRole('button', { name: '⟦import.apply⟧' });

    // Check (dryRun=true) + exactly one apply.
    const importUrl = 'POST /api/v1/ui-strings/import';
    await probeThreeWindows({
      server,
      gate,
      button: () => apply,
      isOpen: () => screen.queryByRole('dialog') !== null,
      expected: [importUrl, importUrl],
      awaitedRead: '/api/v1/ui-strings/editor',
      afterClose: 'detached',
    });
  });
});
