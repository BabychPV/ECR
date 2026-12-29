import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { VersionMigrationDialog } from '@/features/documents/VersionMigrationDialog';
import { testTheme } from '@/test/render';

/** F268: the check names the approved months the move will mark; they do not hinder it. */
const Report = {
  documentId: 42, projectId: 7, documentCount: 1, fromVersionId: 1, fromVersion: '1.0', toVersionId: 2, toVersion: '2.0',
  mode: 'Safe', dryRun: true, applied: false, canApply: true, refusals: [], transferredValues: 1, lostValues: 0,
  guardedValues: 0, lockedSheets: 1, lockedSheetsAffected: 0, lockedSheetItemsTruncated: false,
  approvedMarks: [{ documentId: 43, sheetCode: 'S1 (2)', periodKeys: [202601, 202602, 202603, 202605] }], approvedMarkMonths: 6, items: [],
  warnings: [{ code: 'calculationOwed', messageKey: 'documents.migrateWarnCalculationOwed' }], itemsTruncated: false, otherProjectsOnSourceVersion: 0, otherDocumentsOnSourceVersion: 0,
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

describe('VersionMigrationDialog: approved months that will be marked', () => {
  it('names the sheet with its months, and how many it does not show', async () => {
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

    expect(await screen.findByText('⟦documents.migrateApprovedMarks⟧')).toBeTruthy();
    const link = screen.getByRole('link', { name: /migrateApprovedMarkItem \(document=43, sheet=S1 \(2\), periods=.*migratePeriodRange/ });
    expect(link.getAttribute('href')).toBe('/documents/43?periodKey=202601');
    expect(screen.getByText('⟦documents.migrateMoreApprovedMarks (count=2)⟧')).toBeTruthy();
    expect(screen.getByText('⟦documents.migrateWarnCalculationOwed⟧')).toBeTruthy();
    expect(screen.getByText('⟦documents.migrateCanApply⟧')).toBeTruthy();
  });
});
