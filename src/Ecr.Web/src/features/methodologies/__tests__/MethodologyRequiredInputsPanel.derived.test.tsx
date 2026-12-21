import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * ✎ D-578 (human decision 26.11): the methodology editor shows DERIVED required inputs — the fields the version's script
 * reads — read-only, with a methodologist exception (Optional/Warn/Block), and a warning when there is no automatic list.
 *
 * ⛔ Mutation proof: remove `<DerivedInputsTable …/>` from `MethodologyRequiredInputsPanel` — both tests are red;
 * in `DerivedInputsTable` remove the `status !== 'available'` branch — the second is red.
 */
const Strings: Record<string, string> = {
  'methodologies.requiredInputs': 'Required input columns',
  'methodologies.noRequiredInputs': 'This version has no required input columns',
  'methodologies.noRequiredInputsHint': 'Without a required input, nothing is checked.',
  'methodologies.severityBlock': 'Block',
  'methodologies.severityWarn': 'Warn',
  'methodologies.severityOptional': 'Optional (may be empty)',
  'methodologies.derivedInputs': 'Read by the script (required automatically)',
  'methodologies.derivedInputsHint': 'Every field the script reads is required to submit.',
  'methodologies.derivedUnavailable': 'The automatic list is not available for this version.',
  'methodologies.derivedField': 'Field',
  'methodologies.derivedRequirement': 'Requirement',
  'methodologies.derivedRequired': 'Required to submit',
  'piflow2.whereFrom': 'Where the data comes from',
  'methodologies.derivedOtherMonths': 'Reads another month — not required yet',
  'state.errorTitle': 'The request failed',
  'state.errorUnknown': 'An unexpected error occurred.',
  'state.emptyTitle': 'Nothing here yet',
  'common.retry': 'Retry',
};

function mockApi(derived: unknown, required: unknown = [], inputSources: unknown = null): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (url.endsWith('/api/v1/methodologies/1/versions/10/required-inputs')) return json(required);
      if (url.endsWith('/api/v1/methodologies/1/versions/10/derived-inputs')) return json(derived);
      if (url.endsWith('/api/v1/methodologies/1/versions/10/input-sources')) return json(inputSources);
      throw new Error(`Немає мока для ${url}`);
    }),
  );
}

async function show(): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const { MethodologyRequiredInputsPanel } = await import('../MethodologyContentPanels');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MethodologyRequiredInputsPanel methodologyId={1} versionId={10} editable={false} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyRequiredInputsPanel: виведені входи (D-578)', () => {
  it('поля скрипта — обов\'язкові для подання, виняток методолога й інший місяць підписані', async () => {
    mockApi({
      methodologyVersionId: 10,
      status: 'available',
      fields: [
        { fieldCode: 'Fuel', otherMonths: false, inScope: true, exceptionSeverity: null },
        { fieldCode: 'Gas', otherMonths: false, inScope: true, exceptionSeverity: 'Optional' },
        { fieldCode: 'Prev', otherMonths: true, inScope: false, exceptionSeverity: null },
      ],
    });
    await show();

    expect(await screen.findByText('Fuel')).toBeDefined();
    expect(screen.getByText('Required to submit')).toBeDefined();
    expect(screen.getByText('Optional (may be empty)')).toBeDefined();
    expect(screen.getByText('Reads another month — not required yet')).toBeDefined();
    expect(screen.queryByTestId('methodology-derived-unavailable')).toBeNull();
  });

  // ✎ fx-live-leftovers-2 (AC-2). Mutation: in `DerivedFieldLabel` return only `code` — red.
  it('поле — назвою колонки, код дрібно поруч; без назви — лише код', async () => {
    mockApi({
      methodologyVersionId: 10,
      status: 'available',
      fields: [
        { fieldCode: 'Land_Measure_Fuel', otherMonths: false, inScope: true, exceptionSeverity: null, nameL10n: { values: { en: 'Fuel consumed' } } },
        { fieldCode: 'Land_Measure_Gas', otherMonths: false, inScope: true, exceptionSeverity: null, nameL10n: null },
      ],
    });
    await show();

    const named = await waitFor(() => {
      const cell = document.querySelector('[data-derived-field="Land_Measure_Fuel"]');
      expect(cell).not.toBeNull();

      return cell as HTMLElement;
    });
    expect(named.textContent).toBe('Fuel consumed (Land_Measure_Fuel)');
    expect(document.querySelector('[data-derived-field="Land_Measure_Gas"]')?.textContent).toBe('Land_Measure_Gas');
  });

  // ✎ ms-script-inputs-names: a requirement the script does NOT read (absent from derived-inputs) carries its name in the requirements list itself.
  // Mutation: remove `requiredInput.nameL10n` in the requirement row — no name, the test is red.
  it('вимога без читання скриптом — назва колонки з переліку вимог, код дрібно поруч', async () => {
    mockApi(
      { methodologyVersionId: 10, status: 'available', fields: [] },
      [
        {
          id: 1, columnDefId: 5, severity: 'Block', hintL10n: null, hasActiveBinding: true,
          columnCode: 'Land_Measure_Water', nameL10n: { values: { en: 'Water withdrawn' } },
        },
      ],
    );
    await show();

    expect(await screen.findByText('Water withdrawn')).toBeDefined();
    expect(screen.getByText('(Land_Measure_Water)')).toBeDefined();
  });

  it('скрипт не скомпільовано — попередження замість переліку', async () => {
    mockApi({ methodologyVersionId: 10, status: 'notCompiled', fields: [] });
    await show();

    expect(await screen.findByTestId('methodology-derived-unavailable')).toBeDefined();
    expect(screen.getByText('The automatic list is not available for this version.')).toBeDefined();
  });

  // ✎ fx-live-b87-meds AC-5 (tester b87): the column «Where the data comes from» was narrower than its text and wrapped onto 5 lines.
  // There is no layout in jsdom, so the column header's minimum width is checked (the table's auto-layout takes it as the lower bound).
  it.each([
    { name: 'поля без збирача', fields: ['Fuel'], collected: false },
    { name: 'поля зі збирачем PI і довгим підписом', fields: ['Land_Measure_Fuel', 'Land_Measure_Gas', 'Water'], collected: true },
  ])('стовпець «звідки дані»: мінімальна ширина ≥ 15rem ($name)', async ({ fields, collected }) => {
    mockApi(
      {
        methodologyVersionId: 10,
        status: 'available',
        fields: fields.map((fieldCode) => ({ fieldCode, otherMonths: false, inScope: true, exceptionSeverity: null })),
      },
      [],
      {
        methodologyVersionId: 10,
        fields: fields.map((fieldCode) => ({
          fieldCode,
          collectedBy: collected
            ? [{ sourceId: 2, sourceCode: 'Flert_real', entityId: 7, entityKind: 'ElementTemplate', ownerCode: null, entityCode: 'FlareValve_EDV', sourceField: 'CalculatedFlow' }]
            : [],
        })),
        streams: [],
      },
    );
    await show();

    const header = await waitFor(() => {
      const th = screen.getByText('Where the data comes from').closest('th');
      expect(th).not.toBeNull();

      return th as HTMLElement;
    });
    const minWidth = header.style.minWidth;
    const rem = /([\d.]+)rem/.exec(minWidth);
    expect(rem, `min-width заголовка: «${minWidth}»`).not.toBeNull();
    expect(Number(rem?.[1])).toBeGreaterThanOrEqual(15);
  });
});
