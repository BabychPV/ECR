import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { BindingRowDto, BindingSummaryDto } from '@/api/types';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { MethodologyBindingsPanel } from '../MethodologyContentPanels';
import { issue, pageOf, row, summary, SummaryUrl, templateVersion } from './bindingFixtures';

/**
 * ms-bindings-summary: what the program connected by itself is one line; a list are only exceptions and problems, each with the
 * next step. The full list is read when somebody opens it, in pages, and searched by the server.
 */
const Strings: Record<string, string> = {
  'methodologies.bindings': 'Bindings',
  'methodologies.addBinding': 'Add binding',
  'methodologies.noBindings': 'No bindings',
  'methodologies.editFormula': 'Edit',
  'methodologies.outputCode': 'Output',
  'methodologies.matchJson': 'Condition',
  'methodologies.bindNoCondition': 'No condition',
  'methodologies.bindAutomatic': 'Connected automatically: {size}',
  'methodologies.bindNothingAutomatic': 'Nothing automatic',
  'methodologies.bindCompared': 'Compared with {version}',
  'methodologies.bindAllFine': 'All fine',
  'methodologies.bindNoCurrent': 'No current version',
  'methodologies.bindMore': 'and {count} more',
  'methodologies.bindShow': 'Show',
  'methodologies.bindShowOf': 'Show: {what}, {version}',
  'methodologies.bindShowAll': 'Show all: {count}',
  'methodologies.bindHideAll': 'Hide',
  'methodologies.bindOnly': 'Only: {what}, {version}',
  'methodologies.bindWiden': 'The rest too',
  'methodologies.bindOtherVersions': 'Other versions: {count}',
  'methodologies.bindOtherAttention': '{columns} not automatic',
  'methodologies.bindKind.columnDeleted': 'Column deleted',
  'methodologies.bindKind.outputWithoutColumn': 'No column',
  'methodologies.bindNext.outputWithoutColumn': 'Add a column',
  'methodologies.bindKind.monthNotLinked': 'Some months have no column',
  'methodologies.bindNext.monthNotLinked': 'Without a column: {months}',
  'methodologies.bindKind.switchedOff': 'Switched off',
  'methodologies.bindNext.switchedOff': 'Switch it on',
  'methodologies.bindCount.tables.one': '{count} table',
  'methodologies.bindCount.tables.other': '{count} tables',
  'methodologies.bindCount.outputs.one': '{count} output',
  'methodologies.bindCount.outputs.other': '{count} outputs',
  'methodologies.bindCount.columns.one': '{count} column',
  'methodologies.bindCount.columns.other': '{count} columns',
  'common.shownOf': 'Showing {shown} of {total}',
  'list.allShown': 'All {shown} shown',
  'documents.more': 'Load more',
  'methodologies.bindingSearch': 'Find',
  'methodologies.bindingSearchNone': 'None of {count} contains {text}',
  'methodologies.bindingSearchFound': '{found} of {count} match',
  'methodologies.bindingSearchClear': 'Clear the search',
};

const Automatic = { tables: 9, outputs: 6, pairs: 54, columns: 648 };

async function show(answer: BindingSummaryDto, rows: readonly BindingRowDto[] = [], editable = false): Promise<string[]> {
  const lists: string[] = [];
  vi.stubGlobal('IntersectionObserver', undefined);
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      let body: unknown;
      if (url.includes('/ui-strings/')) body = { languageCode: 'en', revision: 1, strings: Strings };
      else if (url.endsWith(SummaryUrl)) body = answer;
      else {
        lists.push(url);
        body = pageOf(rows, url);
      }

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MethodologyBindingsPanel methodologyId={1} editable={editable} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return lists;
}

const outputs = (): string[] =>
  [...screen.getByTestId('binding-list').querySelectorAll('tbody tr')].map((line) => line.children[3]?.textContent ?? '');

const many = (count: number): BindingRowDto[] => Array.from({ length: count }, (_, i) => row(i + 1));

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyBindingsPanel: the summary', () => {
  it('says in one line what is automatic and does not ask for the list', async () => {
    const lists = await show(summary(648, [templateVersion(4, { automatic: Automatic })]));

    expect(await screen.findByText('Connected automatically: 9 tables × 6 outputs')).toBeTruthy();
    expect(screen.getByText('Plant 1.4, 648 columns. Compared with V7')).toBeTruthy();
    expect(screen.getByText('All fine')).toBeTruthy();
    expect(screen.queryByTestId('binding-list')).toBeNull();
    expect(lists).toEqual([]);
  }, 30_000);

  // «9 × 6» would be untrue when one table lacks an output.
  // The e2e test measures the lines in a browser; here: each code is a piece of its own that does not wrap.
  it('a code never breaks inside, a line may end between codes', async () => {
    const codes = ['T9_02_EMISSIONS_LONG', 'T9_04_EMISSIONS_LONG'];
    await show(summary(2, [templateVersion(4, { issues: [issue('Condition', codes, ['OUT_A'], 2)] })]));

    const cell = (await screen.findByTestId('binding-issues')).querySelector('tbody td:nth-child(2)');
    expect(cell?.textContent).toBe(codes.join(', '));
    const pieces = [...(cell?.querySelectorAll<HTMLElement>('[data-code]') ?? [])];
    expect(pieces.map((piece) => piece.textContent)).toEqual([`${codes[0] ?? ''},`, codes[1]]);
    expect(pieces.every((piece) => piece.style.whiteSpace === 'nowrap')).toBe(true);
  }, 30_000);

  it('does not multiply when not every table has every output', async () => {
    await show(summary(53, [templateVersion(4, { automatic: { ...Automatic, pairs: 53 } })]));

    expect(await screen.findByText('Connected automatically: 9 tables, 6 outputs')).toBeTruthy();
  }, 30_000);

  // The template links eleven months: which one is left out is the whole point of the line.
  it('names the months the template does not link', async () => {
    await show(
      summary(11, [
        templateVersion(4, {
          issues: [issue('MonthNotLinked', ['T1'], ['OUT_A'], 0, [3, 12]), issue('MonthNotLinked', ['T2'], ['OUT_A'], 0, [1])],
        }),
      ]),
    );

    const line = (await screen.findByText('Without a column: March, December')).closest('tr') as HTMLElement;
    expect(within(line).getByText('Some months have no column')).toBeTruthy();
    expect(within(line).queryByRole('button')).toBeNull();
    expect(screen.getByText('Without a column: January')).toBeTruthy();
  }, 30_000);

  it('names each exception with its next step and opens exactly its rows', async () => {
    const rows = [...many(3), row(4, 'SwitchedOff')];
    const lists = await show(
      summary(4, [
        templateVersion(4, {
          issues: [
            issue('OutputWithoutColumn', ['T1', 'T2', 'T3', 'T4', 'T5', 'T6'], ['OUT_SUM'], 0),
            issue('SwitchedOff', ['T_MAIN'], ['OUT_4'], 1),
          ],
        }),
      ]),
      rows,
      true,
    );

    const missing = (await screen.findByText('No column')).closest('tr') as HTMLElement;
    expect(within(missing).getByText('Add a column')).toBeTruthy();
    expect(missing.children[1]?.textContent).toBe('T1, T2, T3, T4 and 2 more');
    // There is no binding, so there is nothing to show.
    expect(within(missing).queryByRole('button')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Show: Switched off, Plant 1.4' }));
    await waitFor(() => expect(outputs()).toEqual(['OUT_4']));
    expect(screen.getByText('Only: Switched off, Plant 1.4')).toBeTruthy();
    expect(lists[0]).toContain('state=SwitchedOff');
    expect(lists[0]).toContain('templateVersionId=4');
    expect(screen.getByRole('button', { name: 'Edit' })).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'The rest too' }));
    await waitFor(() => expect(outputs()).toHaveLength(4));
  }, 30_000);

  it('keeps earlier template versions closed and says how much of them is not automatic', async () => {
    await show(
      summary(702, [
        templateVersion(4, { automatic: Automatic }),
        templateVersion(3, { isCurrent: false, status: 'Deprecated', issues: [issue('ColumnDeleted', ['T1'], ['OUT_A'], 54)] }),
      ]),
    );

    const toggle = await screen.findByRole('button', { name: 'Other versions: 1' });
    expect(screen.getByText('54 columns not automatic')).toBeTruthy();
    expect(screen.queryByText('Plant 1.3')).toBeNull();

    fireEvent.click(toggle);
    expect(screen.getByText('Plant 1.3')).toBeTruthy();
    expect(screen.getByText('Column deleted: 1 table × 1 output')).toBeTruthy();
  }, 30_000);

  it('a methodology without bindings says so', async () => {
    await show(summary(0, []));

    expect(await screen.findByText('No bindings')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /^Show all/ })).toBeNull();
  }, 30_000);
});

describe('MethodologyBindingsPanel: the full list', () => {
  const all = (count: number): BindingSummaryDto => summary(count, [templateVersion(4, { automatic: Automatic })]);

  it('comes in pages in the order of the server', async () => {
    const lists = await show(all(250), many(250));
    fireEvent.click(await screen.findByRole('button', { name: 'Show all: 250' }));

    await waitFor(() => expect(outputs()).toHaveLength(100));
    expect(screen.getByText('Showing 100 of 250')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await waitFor(() => expect(outputs()).toHaveLength(200));
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await waitFor(() => expect(outputs()).toEqual(many(250).map((item) => item.binding.outputCode)));

    expect(screen.getByText('All 250 shown')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
    expect(lists).toHaveLength(3);
    // Without the right to edit there is no button.
    expect(screen.queryByRole('button', { name: 'Edit' })).toBeNull();
  }, 30_000);

  // One request per pause, not per letter; a forgotten search must not look like the full list.
  it('is searched by the server, says how many match and clears the search', async () => {
    const lists = await show(all(250), many(250));
    fireEvent.click(await screen.findByRole('button', { name: 'Show all: 250' }));
    await waitFor(() => expect(outputs()).toHaveLength(100));
    const search = screen.getByRole('searchbox', { name: 'Find' });
    expect(document.activeElement).toBe(search);

    for (const text of ['o', 'ou', 'out', 'out_', 'out_2', 'out_25', 'out_250']) {
      fireEvent.change(search, { target: { value: text } });
    }
    await waitFor(() => expect(outputs()).toEqual(['OUT_250']));
    expect(lists).toHaveLength(2);
    expect(document.querySelector('[data-infinite-status]')?.textContent).toBe('1 of 250 match');

    fireEvent.change(search, { target: { value: 'nothing like it' } });
    expect(await screen.findByText('None of 250 contains nothing like it')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Clear the search' }));
    await waitFor(() => expect(outputs()).toHaveLength(100));
    expect(document.activeElement).toBe(search);
  }, 30_000);

  it('an empty condition is said in words, a real one is shown as it is', async () => {
    await show(all(3), [row(1), row(2, 'Automatic', { matchJson: '{ }' }), row(3, 'Condition', { matchJson: '{"KIND":"x"}' })]);
    fireEvent.click(await screen.findByRole('button', { name: 'Show all: 3' }));

    await waitFor(() => expect(outputs()).toHaveLength(3));
    expect(
      [...screen.getByTestId('binding-list').querySelectorAll('tbody tr')].map((line) => line.children[4]?.textContent),
    ).toEqual(['No condition', 'No condition', '{"KIND":"x"}']);
    expect(screen.getByRole('columnheader', { name: 'Condition' })).toBeTruthy();
  }, 30_000);

  it('a binding to a deleted column cannot be edited', async () => {
    await show(all(2), [row(1), row(2, 'ColumnDeleted')], true);
    fireEvent.click(await screen.findByRole('button', { name: 'Show all: 2' }));

    await waitFor(() => expect(outputs()).toEqual(['OUT_1', 'OUT_2']));
    expect(screen.getAllByRole('button', { name: 'Edit' })).toHaveLength(1);
  }, 30_000);
});
