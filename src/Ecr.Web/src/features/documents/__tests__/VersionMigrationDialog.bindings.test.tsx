import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { VersionMigrationDialog } from '@/features/documents/VersionMigrationDialog';
import { formatPeriodKey } from '@/shared/format';
import { testTheme } from '@/test/render';

/** fx-binding-change-marks-months: other bindings on an approved sheet - what differs, on which sheet and month, and what to do. */
const Report = {
  documentId: 42, projectId: 7, documentCount: 1, fromVersionId: 1, fromVersion: '1.0', toVersionId: 2, toVersion: '2.0',
  mode: 'Safe', dryRun: true, applied: false, canApply: false, refusals: ['lockedMonthsChange'], transferredValues: 1, lostValues: 0,
  guardedValues: 0, lockedSheets: 1, lockedSheetsAffected: 1, lockedSheetItemsTruncated: false,
  lockedSheetItems: [{ documentId: 42, sheetCode: 'S1', periodKey: 202601, status: 'Approved', affected: true }],
  items: [
    { path: 'S1.T1.C2', kind: 'BindingsDiffer', changeClass: 'Presentation', values: 0, field: 'Bindings', oldValue: 'M1: X', newValue: 'M2: X' },
  ],
  itemsTruncated: false, otherProjectsOnSourceVersion: 0, otherDocumentsOnSourceVersion: 0,
};

function stubServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const json = (body: unknown): Promise<Response> =>
        Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
      const url = String(input);
      if (url.includes('/api/v1/me')) {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: [], simulatedForUserId: null, userId: 9, userName: 't' });
      }
      if (url.includes('/migrate-version') && init?.method === 'POST') return json(Report);
      return json({
        projectId: 7, currentVersionId: 1, currentVersion: '1.0',
        targets: [{ id: 2, version: '2.0', status: 'Published', presentationRevision: 0, clonedFromVersionId: 1, publishedAt: null }],
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('VersionMigrationDialog: bindings that differ on a locked sheet', () => {
  it('names the difference, links to the sheet and says what to do', async () => {
    stubServer();
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={createQueryClient()}>
          <VersionMigrationDialog documentId={42} onClose={() => undefined} jobId={null} onJobChange={() => undefined} />
        </QueryClientProvider>
      </MantineProvider>,
    );
    const select = await screen.findByRole('textbox', { name: '⟦documents.migrateTarget⟧' });
    await waitFor(() => expect((select as HTMLInputElement).disabled).toBe(false));
    fireEvent.click(select);
    fireEvent.click(await screen.findByRole('option', { name: '2.0' }));
    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    const hint = await screen.findByText('⟦documents.migrateBindingsDifferHint⟧');
    expect(hint).toBeTruthy();
    const link = screen.getByRole('link', { name: `⟦documents.migrateLockedItem (sheet=S1, period=${formatPeriodKey(202601)}, status=⟦status.sheet.Approved⟧)⟧` });
    expect(link.getAttribute('href')).toBe('/documents/42?periodKey=202601');
    const row = within(screen.getByRole('table', { name: '⟦documents.migrateVersionTitle⟧' })).getByRole('row', { name: /S1\.T1\.C2/ });
    expect(within(row).getByText('⟦documents.migrateKindBindingsDiffer⟧')).toBeTruthy();
    expect(row.textContent).toContain('M1: X → M2: X');
  });
});
