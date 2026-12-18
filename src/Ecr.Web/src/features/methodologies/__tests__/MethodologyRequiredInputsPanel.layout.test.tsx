import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * ✎ fx-live-b88-meds AC-1 / AC-U (тестер b88: методологія 2/156, «Required columns» при 1366 — сторінка 1533 px, чипи UNATTACHED
 * обрізані). Правило для БУДЬ-ЯКОЇ методології: обидві таблиці панелі (вимоги й виведені входи) лежать у власному контейнері
 * прокрутки (широка таблиця не розтягує сторінку), а підпис колонки з чипом переноситься, а не обрізається.
 * Геометрію (scrollWidth ≤ ширини вікна при 1366 і 1600) міряє e2e `methodologyScript.spec.ts`.
 *
 * ⛔ Мутаційний доказ: прибрати `Table.ScrollContainer` навколо будь-якої таблиці або повернути `wrap="nowrap"` у комірці
 * колонки — червоний відповідний випадок.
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

// AC-U: дві різні методології (інші id і коди), одне правило.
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

  it('підпис колонки з чипом UNATTACHED переноситься, а не обрізається', async () => {
    await show();
    const badge = screen.getByText('unattached');
    const group = badge.closest('.mantine-Group-root');
    expect(group?.getAttribute('style') ?? '').toContain('--group-wrap: wrap');
  });
});
