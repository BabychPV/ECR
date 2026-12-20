import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { ImportPanel } from '@/features/import/ImportPanel';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149, group «null-guard in the handler»: «Apply» of the review of a workbook import that has closed (still in the DOM) or is still waiting for
 * the document re-read does not apply the import a second time.
 *
 * Probe (real panel, `keepMountedModalsTheme`, the write is held by the test, the re-read is a gate):
 * - window 1: `settled.run` — one action in flight (`inFlight`), a repeat does nothing;
 * - window 2: after the response the panel waits for `invalidateQueries(['document', …])`, the dialog is open — `run`
 *   has not released `inFlight` yet (waits for `mutateAsync` to finish together with `onSuccess`);
 * - window 3: the dialog body lives only while `preview !== null` (`previewToken` is taken from it) — the button is
 *   detached. CLOSED, one `POST /api/v1/documents/1/import/apply`.
 */

function DocumentCard(): null {
  useQuery({ queryKey: ['document', 1, 202609], queryFn: () => apiFetch<unknown>('/api/v1/documents/1') });
  return null;
}

const preview = {
  previewToken: 'tok-1',
  changes: [{ rowKey: 'R1', columnCode: 'C1', oldValue: '5', newValue: '6', tableCode: 'T2' }],
  rejected: [],
  conflicts: [],
  overwritable: [],
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: ImportPanel «Apply» — один запис на перегляд', () => {
  it('подвійний клік, очікування документа і закритий діалог — рівно один POST …/import/apply', async () => {
    const server = holdWrites({
      write: (_method, url) =>
        url.endsWith('/import/preview')
          ? { body: preview }
          : { body: { appliedCells: 1, rowVersions: { R1: 'v2' }, validation: [] } },
    });
    const gate = gateReads();
    const view = renderKeepMounted(
      <>
        <DocumentCard />
        <ImportPanel documentId={1} periodKey={202609} />
      </>,
    );

    const input = view.container.querySelector('input[type="file"]');
    if (input === null) throw new Error('немає поля вибору файлу');
    fireEvent.change(input, { target: { files: [new File(['x'], 'book.xlsx')] } });
    await waitFor(() => {
      expect(server.sent).toEqual(['POST /api/v1/documents/1/import/preview']);
    });
    server.release();

    const dialog = await screen.findByRole('dialog');
    const apply = within(dialog).getByRole('button', { name: '⟦import.apply⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => apply,
      isOpen: () => screen.queryByRole('dialog') !== null,
      expected: ['POST /api/v1/documents/1/import/preview', 'POST /api/v1/documents/1/import/apply'],
      awaitedRead: '/api/v1/documents/1',
      afterClose: 'detached',
    });
    expect(server.bodies[1]).toEqual({ previewToken: 'tok-1' });
  });
});
