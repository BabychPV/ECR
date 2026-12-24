import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * ✎ fx-live-b88-meds AC-1 / AC-U (tester b88: methodology 2/156, "Required columns" at 1366: the page is 1533 px, UNATTACHED chips
 * clipped). The rule for ANY methodology: both panel tables (requirements and derived inputs) lie in their own scroll
 * container (a wide table does not stretch the page), and the column label with the chip wraps instead of being clipped.
 * The geometry (scrollWidth ≤ window width at 1366 and 1600) is measured by the e2e `methodologyScript.spec.ts`.
 *
 * ⛔ Mutation proof: remove `Table.ScrollContainer` around any table or restore `wrap="nowrap"` in the column
 * cell and the corresponding case goes red.
 */
const Strings: Record<string, string> = {
  'methodologies.requiredInputs': 'Required input columns',
  'methodologies.columnDefId': 'Column',
  'methodologies.severity': 'Severity',
  'methodologies.severityBlock': 'Block',
  'methodologies.hint': 'Hint',
  'methodologies.requiredInputUnattached': 'unattached',
  'methodologies.requiredInputUnattachedHint': 'No active binding.',
  'methodologies.derivedInputs': 'Read by the script',
  'methodologies.derivedInputsHint': 'Every field the script reads is required.',
  'methodologies.derivedField': 'Field',
  'methodologies.derivedRequirement': 'Requirement',
  'methodologies.derivedRequired': 'Required to submit',
  'piflow2.whereFrom': 'Where the data comes from',
  'piflow2.fromDocument': 'From the document',
  'state.errorTitle': 'The request failed',
  'state.emptyTitle': 'Nothing here yet',
  'common.retry': 'Retry',
};

function mockApi(methodologyId: number, versionId: number, columnCode: string): void {
  const base = `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}`;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (url.endsWith(`${base}/required-inputs`)) {
        return json([
          { id: 1, columnDefId: 5, columnCode, severity: 'Block', hasActiveBinding: false, hintL10n: { en: 'a long hint' } },
        ]);
      }
      if (url.endsWith(`${base}/derived-inputs`)) {
        return json({
          methodologyVersionId: versionId,
          status: 'available',
          fields: [{ fieldCode: columnCode, otherMonths: false, inScope: true, exceptionSeverity: null }],
        });
      }
      if (url.endsWith(`${base}/input-sources`)) return json({ fields: [], streams: [] });
      throw new Error(`Немає мока для ${url}`);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

// AC-U: two different methodologies (other ids and codes), one rule.
describe.each([
  { methodologyId: 2, versionId: 156, column: 'Land_Measure_Fuel' },
  { methodologyId: 7, versionId: 31, column: 'OtherMethod_Input' },
])('панель «Required columns», методологія $methodologyId/$versionId', ({ methodologyId, versionId, column }) => {
  async function show(): Promise<void> {
    mockApi(methodologyId, versionId, column);
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const { MethodologyRequiredInputsPanel } = await import('../MethodologyContentPanels');
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MethodologyRequiredInputsPanel methodologyId={methodologyId} versionId={versionId} editable={false} />
        </QueryClientProvider>
      </MantineProvider>,
    );
    await screen.findByText('unattached');
    await screen.findByTestId('methodology-derived-inputs');
  }

  it('обидві таблиці — у контейнері прокрутки, а не у спільному потоці сторінки', async () => {
    await show();
    const tables = document.querySelectorAll('table');
    expect(tables.length).toBe(2);
    for (const table of Array.from(tables)) {
      expect(table.closest('.mantine-TableScrollContainer-scrollContainer'), 'таблиця без власного контейнера прокрутки').not.toBeNull();
    }
  });

  // The right pane of the script page is about 500 px at 1366 (seen on pictures): a wider lower bound of a table puts its last
  // column ("Where the data comes from", the row's buttons) past the edge of the panel.
  it('no table asks for more width than the pane of the script page has at 1366', async () => {
    await show();
    const containers = document.querySelectorAll('.mantine-TableScrollContainer-scrollContainer');
    expect(containers.length).toBe(2);
    for (const container of Array.from(containers)) {
      const style = container.getAttribute('style') ?? '';
      const rem = /--table-min-width:\s*calc\(([\d.]+)rem/.exec(style)?.[1];
      expect(rem, style).toBeDefined();
      expect(Number(rem) * 16).toBeLessThanOrEqual(460);
    }
  });

  it('підпис колонки з чипом UNATTACHED переноситься, а не обрізається', async () => {
    await show();
    const badge = screen.getByText('unattached');
    const group = badge.closest('.mantine-Group-root');
    expect(group?.getAttribute('style') ?? '').toContain('--group-wrap: wrap');
  });
});
