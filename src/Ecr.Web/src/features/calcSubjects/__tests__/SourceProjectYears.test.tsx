import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourceProjectYears } from '@/features/calcSubjects/SourceProjectYears';
import type { CalcSubjectSourceYear, CalcSubjectSourceYears } from '@/features/calcSubjects/api';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (after stage 4f): the «year → document source project» block in the calculation settings — a table
 * «Year · Project», «Add year», removal with confirmation; loading / empty / error states differ; without the right
 * to change — view only; a year with approved months is not changed. Texts come from the real en catalog.
 *
 * ⛔ Mutations (local): in `SourceProjectYears` remove `data.canManage` from the actions column condition — red «without the right to change…»;
 * send `remove.mutate` without a confirmation dialog (straight from the row button) — red «removal — only after confirmation…»;
 * `isEmpty` always `false` — red «empty…»; in `SourceYearDialog` remove `reasonNeeded` from `disabledReason` — red
 * «Add year…» (button active without a reason); in the removal `ConfirmModal` remove `confirmDisabled` — red «removal…».
 */

configure({ asyncUtilTimeout: 30_000 });

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

const Row2026: CalcSubjectSourceYear = { year: 2026, projectId: 11, projectCode: 'TEST_2026', projectArchived: false, approvedMonths: 0 };
const Row2025: CalcSubjectSourceYear = { year: 2025, projectId: 10, projectCode: 'TEST_2025', projectArchived: true, approvedMonths: 2 };

function years(items: readonly CalcSubjectSourceYear[], canManage = true): CalcSubjectSourceYears {
  return { calcSubjectId: 7, items: [...items], canManage, minYear: 1900, maxYear: 9999 };
}

interface Server {
  readonly sent: Sent[];
  /** How many times the list was requested. */
  readonly lists: () => number;
}

function serve(options: {
  readonly items?: readonly CalcSubjectSourceYear[];
  readonly canManage?: boolean;
  /** The first this-many list requests answer 500. */
  readonly failLists?: number;
  readonly refuseRemove?: boolean;
}): Server {
  const sent: Sent[] = [];
  let items = [...(options.items ?? [])];
  let lists = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as unknown);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });

      if (path.endsWith('/calc-subjects/7/source-projects')) {
        lists += 1;
        return lists <= (options.failLists ?? 0)
          ? json({ status: 500, errorCode: 'ECR-SYS-0500', title: 'Server failed', correlationId: 'c-1' }, 500)
          : json(years(items, options.canManage ?? true));
      }
      if (path.endsWith('/source-projects/2027/candidates')) {
        return json([{ projectId: 12, projectCode: 'TEST_2027', periodStart: '2027-01-01', periodEnd: '2027-12-31' }]);
      }
      if (path.endsWith('/source-projects/2027') && method === 'PUT') {
        items = [...items, { year: 2027, projectId: 12, projectCode: 'TEST_2027', projectArchived: false, approvedMonths: 0 }];
        return json(years(items));
      }
      if (path.endsWith('/source-projects/2026') && method === 'DELETE') {
        if (options.refuseRemove === true) {
          return json(
            {
              status: 409, errorCode: 'ECR-CALC-0409', messageKey: 'err.ECR-CALC-0409.calcSubjectSourceYearApproved',
              title: 'refused', code: 'TEST_STREAM_A', year: '2026', count: '1', periods: '202603',
            },
            409,
          );
        }
        items = items.filter((row) => row.year !== 2026);
        return json(years(items));
      }
      return json(null, 404);
    }),
  );
  return { sent, lists: () => lists };
}

async function show(): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <SourceProjectYears subjectId={7} subjectName="Test stream A" />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('extcalc-src-years');
}

/** Block with a loaded table. */
async function showTable(): Promise<void> {
  await show();
  await screen.findByTestId('extcalc-src-years-table');
}

const rowOf = (year: number): HTMLElement => {
  const row = screen.getByTestId('extcalc-src-years-table').querySelector(`tr[data-year="${String(year)}"]`);
  if (row === null) throw new Error(`немає рядка ${String(year)}`);
  return row as HTMLElement;
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('блок «рік → проєкт-джерело» розрахунку', () => {
  it('показує таблицю «Year · Project» із позначками архіву й погоджених місяців', async () => {
    serve({ items: [Row2025, Row2026] });
    await show();

    const table = await screen.findByRole('table', { name: 'Source projects of documents by year' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Year', 'Project', 'Actions']);
    expect(within(rowOf(2026)).getByRole('rowheader').textContent).toBe('2026');
    expect(rowOf(2026).textContent).toContain('TEST_2026');
    expect(rowOf(2025).textContent).toContain('TEST_2025');
    expect(rowOf(2025).textContent).toContain('Archived');
    expect(rowOf(2025).textContent).toContain('Approved months: 2');

    // A year with approved months is neither changed nor removed; a free year is.
    expect((within(rowOf(2025)).getByRole('button', { name: 'Delete the record of 2025' }) as HTMLButtonElement).disabled).toBe(true);
    expect((within(rowOf(2025)).getByRole('button', { name: 'Change the project of 2025' }) as HTMLButtonElement).disabled).toBe(true);
    expect((within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }) as HTMLButtonElement).disabled).toBe(false);
    expect(screen.getByRole('button', { name: 'Add year' })).toBeTruthy();
  });

  it('без права зміни — лише перегляд: ні «Add year», ні дій у рядках', async () => {
    serve({ items: [Row2026], canManage: false });
    await show();

    const table = await screen.findByRole('table', { name: 'Source projects of documents by year' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Year', 'Project']);
    expect(screen.queryByRole('button', { name: 'Add year' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Delete the record of 2026' })).toBeNull();
    expect(screen.getByTestId('extcalc-src-years-readonly').textContent).toBe('Records can be changed by users with stream setup rights.');
  });

  it('порожньо — пояснення й «Add year», а не порожня таблиця', async () => {
    serve({ items: [] });
    await show();

    expect(await screen.findByText('No records by year')).toBeTruthy();
    expect(screen.getByText(/add a year and a project/)).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.getByRole('button', { name: 'Add year' })).toBeTruthy();
  });

  it('помилка читання — не «порожньо»: текст відмови й повтор', async () => {
    const server = serve({ items: [Row2026], failLists: 1 });
    await show();

    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('ECR-SYS-0500');
    expect(screen.queryByText('No records by year')).toBeNull();
    expect(screen.queryByRole('table')).toBeNull();

    fireEvent.click(within(alert).getByRole('button'));
    await screen.findByRole('table', { name: 'Source projects of documents by year' });
    expect(server.lists()).toBe(2);
  });

  it('«Add year»: наступний рік, проєкти цього року з сервера, збереження додає рядок', async () => {
    const server = serve({ items: [Row2026] });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Add year' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a year for Test stream A' });
    expect((within(dialog).getByRole('textbox', { name: 'Year' }) as HTMLInputElement).value).toBe('2027');

    const save = within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    fireEvent.click(save);
    expect(server.sent).toEqual([]);

    const project = within(dialog).getByRole('textbox', { name: 'Project' });
    await waitFor(() => expect((project as HTMLInputElement).disabled).toBe(false));
    fireEvent.click(project);
    fireEvent.click(await screen.findByRole('option', { name: 'TEST_2027' }));

    // Project chosen, no reason yet — cannot save, and the hint says why.
    const reason = within(dialog).getByRole('textbox', { name: 'Reason' }) as HTMLTextAreaElement;
    expect(reason.required).toBe(true);
    expect(reason.maxLength).toBe(400);
    expect(dialog.textContent).toContain('Saved in the audit log together with your name.');
    await waitFor(() => expect((project as HTMLInputElement).value).toBe('TEST_2027'));
    expect(save.disabled).toBe(true);
    fireEvent.click(save);
    expect(server.sent).toEqual([]);
    fireEvent.change(reason, { target: { value: '   ' } });
    expect(save.disabled).toBe(true);

    fireEvent.change(reason, { target: { value: '  Documents of 2027 are kept in this project  ' } });
    await waitFor(() => expect(save.disabled).toBe(false));
    fireEvent.click(save);

    await waitFor(() => expect(server.sent.length).toBe(1));
    expect(server.sent[0]).toEqual({
      method: 'PUT',
      path: '/api/v1/calc-subjects/7/source-projects/2027',
      body: { projectId: 12, reason: 'Documents of 2027 are kept in this project' },
    });
    await waitFor(() => expect(rowOf(2027).textContent).toContain('TEST_2027'));
    // The list is taken from the response — there is no second read.
    expect(server.lists()).toBe(1);
  });

  it('зайнятий рік у «Add year» не зберігається', async () => {
    const server = serve({ items: [Row2026] });
    await show();

    fireEvent.click(await screen.findByRole('button', { name: 'Add year' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a year for Test stream A' });
    // Mantine `NumberInput` listens to input, not `change`: the year is typed the way a person does it.
    const user = userEvent.setup();
    const yearInput = within(dialog).getByRole('textbox', { name: 'Year' });
    await user.clear(yearInput);
    await user.type(yearInput, '2026');

    // The same text — under the field and in the hint of the disabled button.
    expect((await within(dialog).findAllByText('A record for 2026 already exists — change it in the table')).length).toBeGreaterThan(0);
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    expect(server.sent).toEqual([]);
  });

  it('видалення — лише після підтвердження; рядок зникає', async () => {
    const server = serve({ items: [Row2025, Row2026] });
    await showTable();

    fireEvent.click(within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete the source project of 2026 (TEST_2026)?' });
    expect(server.sent).toEqual([]);
    expect(dialog.textContent).toContain('Periods of 2026 of Test stream A will stop running');
    // ✎ 15.12: the consequence of removal is named — a year run is refused with ECR-CALC-4091 until a new entry is added.
    expect(within(dialog).getByTestId('extcalc-src-year-remove-refused').textContent).toBe(
      'After the record is deleted, calculation for 2026 is refused with error ECR-CALC-4091 ("no source project for the year") until a new record is added.',
    );

    // Cannot confirm without a reason.
    const confirm = within(dialog).getByRole('button', { name: 'Delete record' }) as HTMLButtonElement;
    const reason = within(dialog).getByRole('textbox', { name: 'Reason' }) as HTMLTextAreaElement;
    expect(reason.required).toBe(true);
    expect(reason.maxLength).toBe(400);
    expect(confirm.disabled).toBe(true);
    fireEvent.click(confirm);
    fireEvent.change(reason, { target: { value: '  ' } });
    expect(confirm.disabled).toBe(true);
    expect(server.sent).toEqual([]);

    fireEvent.change(reason, { target: { value: ' The year was added by mistake ' } });
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    await waitFor(() => expect(server.sent.length).toBe(1));
    expect(server.sent[0]).toEqual({
      method: 'DELETE',
      path: '/api/v1/calc-subjects/7/source-projects/2026',
      body: { reason: 'The year was added by mistake' },
    });
    await waitFor(() => expect(screen.getByTestId('extcalc-src-years-table').querySelector('tr[data-year="2026"]')).toBeNull());
    expect(rowOf(2025)).toBeTruthy();
  });

  it('причина видалення чиста при кожному відкритті', async () => {
    const server = serve({ items: [Row2026] });
    await showTable();

    fireEvent.click(within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }));
    let dialog = await screen.findByRole('dialog', { name: 'Delete the source project of 2026 (TEST_2026)?' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'Typed and abandoned' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    fireEvent.click(within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }));
    dialog = await screen.findByRole('dialog', { name: 'Delete the source project of 2026 (TEST_2026)?' });
    expect((within(dialog).getByRole('textbox', { name: 'Reason' }) as HTMLTextAreaElement).value).toBe('');
    expect((within(dialog).getByRole('button', { name: 'Delete record' }) as HTMLButtonElement).disabled).toBe(true);
    expect(server.sent).toEqual([]);
  });

  it('скасування підтвердження нічого не шле', async () => {
    const server = serve({ items: [Row2026] });
    await showTable();

    fireEvent.click(within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete the source project of 2026 (TEST_2026)?' });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(server.sent).toEqual([]);
    expect(rowOf(2026)).toBeTruthy();
  });

  it('відмова сервера (рік погоджено) лишається в діалозі, рядок на місці', async () => {
    serve({ items: [Row2026], refuseRemove: true });
    await showTable();

    fireEvent.click(within(rowOf(2026)).getByRole('button', { name: 'Delete the record of 2026' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete the source project of 2026 (TEST_2026)?' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'No longer needed' } });
    const confirm = within(dialog).getByRole('button', { name: 'Delete record' }) as HTMLButtonElement;
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);

    expect(await within(dialog).findByText(/has approved months in 2026 \(1\): 202603/)).toBeTruthy();
    expect(rowOf(2026).textContent).toContain('TEST_2026');
  });
});
