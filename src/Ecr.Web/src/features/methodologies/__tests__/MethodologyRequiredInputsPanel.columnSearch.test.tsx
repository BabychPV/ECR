import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * Directive "column search by name instead of a bare ColumnDefId", panel
 * `MethodologyRequiredInputsPanel`: before this the field accepted `ColumnDefId`
 * as a bare number in a `NumberInput` — the administrator had to remember the internal
 * identifier by heart. Now it is a choice from a list filled by `GET
 * /api/v1/column-defs/search`, the same technique as the reference choice in
 * `ColumnEditor.tsx`.
 *
 * ✎ Here stood a stub of `Select` as a light `<select>` — supposedly because
 * the real one "hangs under jsdom". The cause of the hang was found and removed
 * (jsdom ↔ nwsapi recursion on stateful pseudo-classes — a comment in
 * `src/test/setup.ts`), so the test works with the real `Select searchable`.
 */

const Strings: Record<string, string> = {
  'methodologies.requiredInputs': 'Required input columns',
  'methodologies.addRequiredInput': 'Add required input',
  'methodologies.requiredInputSaved': 'The required input has been saved.',
  'methodologies.requiredInputColumnHint': 'The column whose emptiness blocks or warns on save.',
  'methodologies.severity': 'Severity',
  'methodologies.severityHint': 'Whether an unfilled column blocks saving or only warns.',
  'methodologies.severityBlock': 'Block',
  'methodologies.severityWarn': 'Warn',
  'methodologies.hint': 'Hint',
  'methodologies.hintHint': 'Text shown instead of the default template.',
  'methodologies.noRequiredInputs': 'This version has no required input columns',
  'methodologies.noRequiredInputsHint': 'Without a required input, nothing is checked.',
  'methodologies.columnDefId': 'Column',
  'methodologies.editFormula': 'Edit',
  'methodologies.save': 'Save',
  'state.errorTitle': 'The request failed',
  'state.errorUnknown': 'An unexpected error occurred.',
  'state.emptyTitle': 'Nothing here yet',
  'common.retry': 'Retry',
};

const searchResults = [
  {
    id: 42,
    code: 'VOL',
    headerL10n: { values: { en: 'Volume extracted' } },
    tableDefId: 1,
    tableCode: 'TBL',
    sheetDefId: 1,
    sheetCode: 'SHEET',
    templateVersionId: 1,
  },
];

function mockApi(): { puts: { columnDefId: number; body: unknown }[] } {
  const puts: { columnDefId: number; body: unknown }[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      if (url.endsWith('/api/v1/methodologies/1/versions/10/required-inputs') && method === 'GET') {
        return json([]);
      }

      if (url.includes('/api/v1/column-defs/search') && method === 'GET') {
        return json({ items: searchResults, part: null });
      }

      const put = /\/methodologies\/1\/versions\/10\/required-inputs\/(\d+)$/.exec(url);
      if (put && method === 'PUT') {
        const columnDefId = Number(put[1]);
        const body = JSON.parse(String(init?.body)) as unknown;
        puts.push({ columnDefId, body });

        return json({ id: 1, columnDefId, ...(body as object) });
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );

  return { puts };
}

async function show(): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const { MethodologyRequiredInputsPanel } = await import('../MethodologyContentPanels');

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MethodologyRequiredInputsPanel methodologyId={1} versionId={10} editable />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyRequiredInputsPanel: вибір колонки за назвою (директива "пошук колонки за назвою")', () => {
  it('вибір колонки зі списку записує правильний числовий ColumnDefId', async () => {
    const { puts } = mockApi();
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Add required input' }));

    // The column is chosen by name — that is the subject of the directive.
    fireEvent.click(await screen.findByLabelText('Column'));
    fireEvent.click(
      await screen.findByRole('option', { name: 'Volume extracted (VOL) · SHEET/TBL' }),
    );
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]?.columnDefId).toBe(42);
  }, 60000);
});
