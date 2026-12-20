import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CalcResultsExport } from '@/features/calcResults/CalcResultsExport';
import type { ResultFilters } from '@/features/calcResults/api';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B145b: the year overview's "Export to Excel" dialog that has already closed does not queue a second export job.
 *
 * ⛔ The hole (probe on base d618ea1f6, a real dialog): the queuing responded — the dialog was closed (`onClose`),
 * but the own `Modal` is still ~200 ms in the DOM and the "Export" button is active. The second click of a double click queued
 * a SECOND workbook build job (a second `POST`), and the first job's `jobId` was overwritten — its "building" toast stayed
 * unresolved.
 *
 * The protection is in the dialog itself: the button acts only in an open dialog and not during a request.
 *
 * Mutation proof: remove `!opened ||` in `CalcResultsExport.tsx` → red (`expected 2 to be 1`).
 */

function Host(): JSX.Element {
  const [opened, setOpened] = useState(true);

  return (
    <CalcResultsExport
      opened={opened}
      onClose={() => setOpened(false)}
      documentId={96}
      documentKey="HSE301-2026"
      year={2026}
      filters={{} as ResultFilters}
      filtered={false}
    />
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: Export to Excel, що закрився (ще в DOM), не ставить другу задачу', () => {
  it('одна постановка; клік по «Export» закритого діалогу нічого не шле', async () => {
    const server = holdWrites({
      // The job is still running: status polling finishes nothing.
      read: (url) => (url.includes('/api/v1/jobs/') ? { jobId: 'export-1', state: 'Running' } : {}),
      write: () => ({ body: { jobId: 'export-1' } }),
    });
    renderKeepMounted(<Host />);

    const go = screen.getByTestId('cr-export-go');
    fireEvent.click(go);
    await waitFor(() => {
      expect(server.sent).toHaveLength(1);
    });
    expect(server.sent[0]).toMatch(/^POST /);

    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(go).toHaveProperty('disabled', false);
    });

    // A click on the button of a dialog that has closed: it is still in the DOM and not disabled.
    expect(go.isConnected).toBe(true);
    fireEvent.click(go);
    await settle();
    expect(server.sent.length).toBe(1);
  });
});
