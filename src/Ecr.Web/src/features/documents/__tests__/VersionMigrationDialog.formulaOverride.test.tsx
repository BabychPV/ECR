import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { VersionMigrationDialog, itemKindText, refusalText } from '@/features/documents/VersionMigrationDialog';
import { formatPeriodKey } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * ✎ D-461: звіт сухого прогону переносу версії каже, скільки ручних значень замість формул НЕ переїде ручними
 * (`lostFormulaOverrides`; формула цільової версії ручного значення не дозволяє або колонки немає), і перелічує
 * їх пунктами `kind = 'OverrideLost'` із власним підписом — як решту видів. Перенос це не блокує.
 *
 * ⚠ Сервер підмінено на рівні `fetch` (як `VersionMigrationDialog.backup.test.tsx`).
 */
let lostFormulaOverrides: number | null = null;

/** ✎ V-7: позначки на поданих/затверджених аркушах — відмова `lockedOverridesLost` (рішення PO 11.11). */
let lockedOverridesLost: number | null = null;

/** The report says that some of the sheets are in months this person does not see. */
let moreSheets = false;

/** Submitted or approved sheets the move would change, as the server lists them. */
let affected: { readonly count: number; readonly listed: number } | null = null;

/** F183: the preview names a column whose typed numbers the next load may replace. */
let typedInDoubt = false;

/** J10, B08, NEW2: what one test puts over the report. */
let over: Record<string, unknown> = {};

function report(): Record<string, unknown> {
  return {
    documentId: 42,
    projectId: 7,
    documentCount: 1,
    fromVersionId: 1,
    fromVersion: '1.0',
    toVersionId: 2,
    toVersion: '2.0',
    mode: 'Safe',
    dryRun: true,
    applied: false,
    canApply: lockedOverridesLost === null,
    refusals: lockedOverridesLost === null ? [] : ['lockedOverridesLost'],
    lockedOverridesLost,
    lockedOverrideItems:
      lockedOverridesLost === null
        ? null
        : moreSheets
          ? []
          : [{ documentId: 42, sheetCode: 'S1', periodKey: 202601, status: 'Approved', affected: true }],
    ...(affected === null
      ? {}
      : {
          canApply: false,
          refusals: ['lockedMonthsChange'],
          lockedSheetsAffected: affected.count,
          lockedSheetItems: Array.from({ length: affected.listed }, (_, i) => ({
            documentId: i, sheetCode: 'S1', periodKey: 202601, status: 'Approved', affected: true,
          })),
        }),
    transferredValues: 10,
    lostValues: 0,
    guardedValues: 0,
    lockedSheets: 0,
    lockedSheetItemsTruncated: false,
    lostFormulaOverrides,
    warnings: moreSheets ? [{ code: 'moreLockedSheets', messageKey: 'documents.migrateWarnMoreLockedSheets' }] : typedInDoubt ? [{ code: 'typedNumbersNotRecognised', messageKey: 'documents.migrateWarnTypedNotRecognised' }] : null,
    items: typedInDoubt
      ? [{ path: 'S1.T1.C8', kind: 'TypedNotRecognised', changeClass: 'Presentation', values: 5, newValue: '→ S1.T1.C9' }]
      : lostFormulaOverrides === null
        ? []
        : [{ path: 'S1.T1.C7', kind: 'OverrideLost', changeClass: 'Presentation', values: lostFormulaOverrides }],
    itemsTruncated: false,
    otherProjectsOnSourceVersion: 0,
    otherDocumentsOnSourceVersion: 0,
    ...over,
  };
}

function stubServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown, status = 200): Promise<Response> =>
        Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }));

      if (url.includes('/api/v1/me')) {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: [], simulatedForUserId: null, userId: 9, userName: 't' });
      }

      if (url.includes('/migrate-version') && init?.method === 'POST') return json(report());

      return json({
        projectId: 7,
        currentVersionId: 1,
        currentVersion: '1.0',
        targets: [{ id: 2, version: '2.0', status: 'Published', presentationRevision: 0, clonedFromVersionId: 1, publishedAt: null }],
      });
    }),
  );
}

async function openAndDryRun(): Promise<void> {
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
  if (lockedOverridesLost === null && affected === null) {
    await screen.findByText('⟦documents.migrateCanApply⟧');
  } else {
    await waitFor(() => expect(document.querySelector('[data-migrate-refused]')).not.toBeNull());
  }
}

afterEach(() => {
  vi.unstubAllGlobals();
  lostFormulaOverrides = null;
  lockedOverridesLost = null;
  typedInDoubt = false;
  over = {};
  moreSheets = false;
  affected = null;
});

describe('VersionMigrationDialog: ручні значення замість формул, що не переїдуть (D-461)', () => {
  it('itemKindText: OverrideLost — підписом каталогу', () => {
    expect(itemKindText('OverrideLost')).toBe('⟦documents.migrateKindOverrideLost⟧');
  });

  it('lostFormulaOverrides > 0 — рядок-попередження з числом і пункт OverrideLost у переліку; застосувати можна', async () => {
    lostFormulaOverrides = 3;
    await openAndDryRun();

    const warning = document.querySelector('[data-migrate-lost-formula-overrides]');
    expect(warning?.textContent).toBe('⟦documents.migrateLostFormulaOverrides (count=3)⟧');

    const table = screen.getByRole('table', { name: '⟦documents.migrateVersionTitle⟧' });
    const row = within(table).getByRole('row', { name: /S1\.T1\.C7/ });
    expect(within(row).getByText('⟦documents.migrateKindOverrideLost⟧')).toBeTruthy();
    expect(within(row).getByText('3')).toBeTruthy();

    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false);
  });

  it('null (таких немає) — рядка-попередження немає', async () => {
    lostFormulaOverrides = null;
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-lost-formula-overrides]')).toBeNull();
    expect(document.querySelector('[data-migrate-locked-overrides]')).toBeNull();
  });

  it('F183: names the column whose typed numbers the next load may replace, and lets the person move on', async () => {
    typedInDoubt = true;
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-warn-typed]')?.textContent).toBe('⟦documents.migrateWarnTypedNotRecognised⟧');
    const row = screen.getByRole('row', { name: /S1\.T1\.C8/ });
    expect(within(row).getByText('⟦documents.migrateKindTypedNotRecognised⟧')).toBeTruthy();
    expect(within(row).getByText('5')).toBeTruthy();
    expect(row.textContent).toContain('S1.T1.C9');
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false);
  });

  it('F183: without such a column there is no warning', async () => {
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-warn-typed]')).toBeNull();
  });

  it('B08: 51 other differences come first - the column with typed numbers is still named', async () => {
    typedInDoubt = true;
    const first = Array.from({ length: 51 }, (_, i) => ({ path: `S1.T1.L${String(i)}`, kind: 'LockedMonthValue', changeClass: 'Presentation', values: 1 }));
    over = { items: [...first, { path: 'S1.T1.C8', kind: 'TypedNotRecognised', changeClass: 'Presentation', values: 5, newValue: null }] };
    await openAndDryRun();

    expect(within(screen.getByRole('row', { name: /S1\.T1\.C8/ })).getByText('⟦documents.migrateKindTypedNotRecognised⟧')).toBeTruthy();
    expect(screen.getByText('⟦documents.migrateMoreItems (count=1)⟧')).toBeTruthy();
  });

  it('F342: names the cell that loses its PI source, also when 51 other differences come first', async () => {
    const first = Array.from({ length: 51 }, (_, i) => ({ path: `S1.T1.L${String(i)}`, kind: 'LockedMonthValue', changeClass: 'Presentation', values: 1 }));
    over = {
      warnings: [{ code: 'piSourcesLost', messageKey: 'documents.migrateWarnPiSourcesLost' }],
      items: [
        ...first,
        { path: 'S1.T1.C8 [R1] ← ENTITY / tag', kind: 'PiSourceTaken', changeClass: 'Presentation', values: 1, newValue: null },
        { path: 'S1.T1.C9 ← ENTITY / tag', kind: 'PiSourceRemoved', changeClass: 'Presentation', values: 7, newValue: null },
        { path: 'S1.T1.C10 [R1]', kind: 'PiSourceNotFitting', changeClass: 'Presentation', values: 1, newValue: null },
        { path: 'S1.T1.C11 [R1]', kind: 'PiSourceSharedVersion', changeClass: 'Presentation', values: 1, newValue: null },
      ],
    };
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-warn-pi-sources]')?.textContent).toBe('⟦documents.migrateWarnPiSourcesLost⟧');
    expect(within(screen.getByRole('row', { name: /S1\.T1\.C8 \[R1\] ← ENTITY \/ tag/ })).getByText('⟦documents.migrateKindPiSourceTaken⟧')).toBeTruthy();
    const removed = screen.getByRole('row', { name: /S1\.T1\.C9 / });
    expect(within(removed).getByText('⟦documents.migrateKindPiSourceRemoved⟧')).toBeTruthy();
    expect(within(removed).getByText('7')).toBeTruthy();
    expect(screen.getByText('⟦documents.migrateKindPiSourceNotFitting⟧')).toBeTruthy();
    expect(screen.getByText('⟦documents.migrateKindPiSourceSharedVersion⟧')).toBeTruthy();
  });

  it('J10: a list of differences the server has cut does not say that it knows how many are left', async () => {
    lostFormulaOverrides = 3;
    over = { itemsTruncated: true };
    await openAndDryRun();

    expect(screen.getByText('⟦documents.migrateMoreItemsUnknown⟧')).toBeTruthy();
    expect(screen.queryByText(/migrateMoreItems \(/)).toBeNull();
  });

  it.each([
    { what: 'sheets the move would change', field: 'lockedSheetItems', count: 'lockedSheetsAffected', block: '[data-migrate-locked-affected]' },
    { what: 'sheets with manual values', field: 'lockedOverrideItems', count: 'lockedOverrideSheets', block: '[data-migrate-locked-overrides]' },
  ])('J10, NEW2: the list of $what names 50 and says how many more there are', async ({ field, count, block }) => {
    lockedOverridesLost = 300;
    over = {
      [field]: Array.from({ length: 200 }, (_, i) => ({ documentId: i + 1, sheetCode: 'S1', periodKey: 202601, status: 'Submitted', affected: true })),
      [count]: 230,
    };
    await openAndDryRun();

    const list = document.querySelector(block) as HTMLElement;
    expect(within(list).getAllByText(/migrateLockedItem/)).toHaveLength(50);
    expect(within(list).getByText('⟦documents.migrateMoreSheets (count=180)⟧')).toBeTruthy();
  });

  it('names the kinds of an approved month that would change', () => {
    expect(itemKindText('LockedMonthValue')).toBe('⟦documents.migrateKindLockedMonthValue⟧');
    expect(itemKindText('DefaultValue')).toBe('⟦documents.migrateKindDefaultValue⟧');
    expect(itemKindText('LockedMonthRowsAppear')).toBe('⟦documents.migrateKindLockedMonthRowsAppear⟧');
    expect(itemKindText('LockedMonthRowsDisappear')).toBe('⟦documents.migrateKindLockedMonthRowsDisappear⟧');
    expect(itemKindText('NumberWithoutFormula')).toBe('⟦documents.migrateKindNumberWithoutFormula⟧');
    expect(itemKindText('NumberKeptWithoutFormula')).toBe('⟦documents.migrateKindNumberKeptWithoutFormula⟧');
    expect(itemKindText('TypedNotOnYearSheet')).toBe('⟦documents.migrateKindTypedNotOnYearSheet⟧');
    expect(itemKindText('ColumnAfterApproval')).toBe('⟦documents.migrateKindColumnAfterApproval⟧');
    expect(itemKindText('YearTotalFormula')).toBe('⟦documents.migrateKindYearTotalFormula⟧');
  });

  it('F82: a version that starts to stop wrong numbers is named', () => {
    expect(itemKindText('UnitLimitsEnforced')).toBe('⟦documents.migrateKindUnitLimitsEnforced⟧');
  });

  it('months-by-data: the note and the conflict have their own texts', () => {
    expect(itemKindText('TakenByCode')).toBe('⟦documents.migrateKindTakenByCode⟧');
    expect(itemKindText('MonthLinkConflict')).toBe('⟦documents.migrateKindMonthLinkConflict⟧');
    expect(refusalText('monthLinkConflict')).toBe('⟦documents.migrateRefusalMonthLinkConflict⟧');
  });

  it.each([true, false])('the report says when its list of sheets is not complete: %s', async (told) => {
    lockedOverridesLost = 5;
    moreSheets = told;
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-warn-more-locked]')?.textContent).toBe(
      told ? '⟦documents.migrateWarnMoreLockedSheets⟧' : undefined,
    );
  });

  it.each([
    [200, 200, false, '⟦documents.migrateMoreSheets (count=150)⟧'],
    [230, 200, false, '⟦documents.migrateMoreSheets (count=180)⟧'],
    [2, 2, false, undefined],
    [2, 1, true, '⟦documents.migrateMoreLockedSheets (count=1)⟧'],
  ])('a shortened list says how many sheets are left out: %s, %s listed', async (count, listed, hidden, text) => {
    affected = { count, listed };
    moreSheets = hidden;
    await openAndDryRun();

    expect(document.querySelector('[data-migrate-more="locked"]')?.textContent).toBe(text);
  });

  it('V-7: refusalText знає причину lockedOverridesLost', () => {
    // ⛔ Мутація: приберіть `case 'lockedOverridesLost'` — у діалозі буде сирий код причини замість тексту.
    expect(refusalText('lockedOverridesLost')).toBe('⟦documents.migrateRefusalLockedOverrides⟧');
  });

  it('V-7: позначки на затвердженому аркуші — причина відмови й перелік аркушів; застосувати не можна', async () => {
    lostFormulaOverrides = 1;
    lockedOverridesLost = 1;
    await openAndDryRun();

    const refused = document.querySelector('[data-migrate-refused]') as HTMLElement;
    expect(within(refused).getByText('⟦documents.migrateRefusalLockedOverrides⟧')).toBeTruthy();

    const block = refused.querySelector('[data-migrate-locked-overrides]') as HTMLElement;
    expect(block).not.toBeNull();
    expect(within(block).getByText('⟦documents.migrateLockedOverrides (count=1)⟧')).toBeTruthy();
    expect(
      within(block).getByText(`⟦documents.migrateLockedItem (sheet=S1, period=${formatPeriodKey(202601)}, status=⟦status.sheet.Approved⟧)⟧`),
    ).toBeTruthy();

    // Це інша причина, ніж «план зачіпає аркуш» (`sheetsLocked`): того блоку немає.
    expect(refused.querySelector('[data-migrate-locked-affected]')).toBeNull();
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
  });
});
