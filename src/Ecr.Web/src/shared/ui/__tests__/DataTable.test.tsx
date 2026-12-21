import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen } from '@testing-library/react';
import { EcrApiError } from '@/api/client';
import { DataTable, MaxColumns, type DataTableColumn } from '@/shared/ui/DataTable';
import { renderWithMantine } from '@/test/render';

/**
 * `DataTable` (directive #15 §2, Layer 3; `KIT.md` §6.5).
 *
 * ⛔ BEHAVIOUR is checked, not markup: each assertion here is written so that
 * breaking exactly one property of the component yields red. The verbatim
 * mutations are named next to the corresponding checks.
 */

interface Doc {
  readonly id: string;
  readonly code: string;
  readonly sheets: number;
  readonly owner: string | null;
}

/**
 * ⚠ The order deliberately does NOT match any of the expected ones: the array arrives
 * «as the server returned it», and any sorting must change it.
 *
 * ⚠ The case is deliberate too: `alpha` in lowercase, `BETA` in uppercase. Comparing by
 * UTF-16 codes would give `BETA, Gamma, alpha` — i.e. the lowercase row
 * would end up at the end of the alphabet. `Intl.Collator` gives `alpha, BETA, Gamma`.
 */
const docs: readonly Doc[] = [
  { id: '2', code: 'BETA', sheets: 7, owner: 'Петров' },
  { id: '1', code: 'alpha', sheets: 12, owner: null },
  { id: '3', code: 'Gamma', sheets: 3, owner: 'Іванов' },
];

const columns: readonly DataTableColumn<Doc>[] = [
  { key: 'code', label: 'Код' },
  { key: 'sheets', label: 'Аркушів', num: true },
  { key: 'owner', label: 'Власник' },
];

/** As many columns as `L5` allows. */
function columnsOf(count: number): readonly DataTableColumn<Doc>[] {
  return Array.from({ length: count }, (_, index) => ({
    key: `c${String(index)}`,
    label: `Колонка ${String(index)}`,
  }));
}

/** Row keys in the order in which they are drawn. */
function renderedOrder(): string[] {
  return Array.from(document.querySelectorAll('tbody tr')).map(
    (row) => row.getAttribute('data-row-key') ?? '',
  );
}

function refusal(): EcrApiError {
  return new EcrApiError({
    title: 'Сервер не відповів',
    detail: 'Не вдалося отримати перелік.',
    status: 500,
    errorCode: 'HTTP-500',
    correlationId: 'cid-table-1',
  });
}

afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
});

describe('L5: понад сім колонок — виняток у розробці, мовчання у збірці', () => {
  it('межа — саме СІМ, а не «скільки написано в константі»', () => {
    /*
     * ⛔ This line appeared after a mutation that did NOT fail. `MaxColumns = 7` →
     * `MaxColumns = 99` — and the whole suite stayed green: the other assertions here
     * take the number from the same module (`columnsOf(MaxColumns + 1)`), i.e.
     * they move together with it. They check the RELATION («over the limit — an exception»)
     * and do so honestly, but nothing holds the limit itself.
     *
     * ⚠ The consequence would be silent: editing one digit removes `L5` from the whole
     * application, none of the seven gates goes red, and it is discovered by whoever
     * opens a list with twelve columns. The number is set by directive
     * #15 (`L5`, «≤ 7 columns; the rest go into the details drawer»), not by the component's
     * taste, so it may be changed only together with the directive — and this
     * line forces one to remember it.
     */
    expect(MaxColumns).toBe(7);
  });

  it('сім колонок проходять', () => {
    renderWithMantine(
      <DataTable<Doc> columns={columnsOf(MaxColumns)} rows={docs} rowKey={(row) => row.id} />,
    );

    expect(screen.getAllByRole('columnheader')).toHaveLength(MaxColumns);
  });

  it('восьма колонка КИДАЄ виняток у режимі розробки', () => {
    /*
     * ⛔ Exactly an exception, not `console.error`: `src/test/setup.ts` does not guard
     * the console (verified by reading the file), so neither this suite nor any of the seven
     * gates would see a warning.
     *
     * ⛔ Mutation proof: remove `import.meta.env.DEV && …` together with
     * the `throw` in `DataTable.tsx` — the render passes, and this `expect(...).toThrow`
     * fails with «received function did not throw».
     */
    expect(() =>
      renderWithMantine(
        <DataTable<Doc>
          columns={columnsOf(MaxColumns + 1)}
          rows={docs}
          rowKey={(row) => row.id}
        />,
      ),
    ).toThrow(/L5/);
  });

  it('у збірці для розгортання восьма колонка НЕ кидає — перелік лишається робочим', () => {
    // ⚠ An eighth column makes a page inconvenient, not unusable. A white
    // screen instead of a document list would cost the user more than
    // the very defect the rule catches.
    vi.stubEnv('DEV', false);

    renderWithMantine(
      <DataTable<Doc> columns={columnsOf(MaxColumns + 1)} rows={docs} rowKey={(row) => row.id} />,
    );

    expect(screen.getAllByRole('columnheader')).toHaveLength(MaxColumns + 1);
    expect(renderedOrder()).toHaveLength(docs.length);
  });
});

describe('Сортування переставляє РЯДКИ, а не лише шапку', () => {
  function sortBy(label: string): void {
    fireEvent.click(screen.getByRole('button', { name: label }));
  }

  it('клац по шапці змінює порядок рядків; другий клац — розвертає', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    // Server order.
    expect(renderedOrder()).toEqual(['2', '1', '3']);

    sortBy('Код');

    /*
     * ⛔ The file's main assertion is exactly the KEY ORDER, not the class or
     * the `aria-sort` in the header.
     *
     * ⛔ Mutation proof: in `DataTable.tsx` in the `useMemo` for `sorted`
     * return `rows` instead of the sorted copy — the header still gets
     * `aria-sort="ascending"` and an arrow, i.e. «by eye» sorting works, and
     * this line fails.
     *
     * ⚠ `alpha` FIRST: comparing by UTF-16 codes would put the lowercase row
     * at the end (`BETA, Gamma, alpha`).
     */
    expect(renderedOrder()).toEqual(['1', '2', '3']);

    sortBy('Код');
    expect(renderedOrder()).toEqual(['3', '2', '1']);
  });

  it('третій клац повертає порядок сервера', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    sortBy('Код');
    sortBy('Код');
    sortBy('Код');

    expect(renderedOrder()).toEqual(['2', '1', '3']);
  });

  it('числова колонка сортується числом, а не текстом', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    sortBy('Аркушів');

    // ⛔ Mutation proof: in `compareKeys` remove the `typeof a ===
    // 'number'` branch — the comparison goes through `Intl.Collator`, and `12` becomes less
    // than `3`, i.e. `['3','2','1']` is expected instead of this line.
    expect(renderedOrder()).toEqual(['3', '2', '1']);
  });

  it('порожні значення лишаються в кінці й при спаданні', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    fireEvent.click(screen.getByRole('button', { name: 'Власник' }));
    expect(renderedOrder()).toEqual(['3', '2', '1']);

    fireEvent.click(screen.getByRole('button', { name: 'Власник' }));

    // ⛔ Mutation proof: apply the direction sign OUTSIDE `compareKeys`
    // (`cmp * sign`) — the row without an owner (`id=1`) rises to first place,
    // and this line fails.
    expect(renderedOrder()).toEqual(['2', '3', '1']);
  });

  it('стан сортування оголошується через aria-sort, а не самою стрілкою', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    const head = screen.getByRole('columnheader', { name: /Код/ });
    expect(head.getAttribute('aria-sort')).toBe('none');

    fireEvent.click(screen.getByRole('button', { name: 'Код' }));
    expect(head.getAttribute('aria-sort')).toBe('ascending');

    // The button name does NOT change with the arrow: otherwise a screen reader would reread
    // the column anew on every direction change.
    expect(screen.getByRole('button', { name: 'Код' })).toBeDefined();
  });

  it('колонка `sortable: false` кнопки не отримує', () => {
    renderWithMantine(
      <DataTable<Doc>
        columns={[{ key: 'code', label: 'Код', sortable: false }]}
        rows={docs}
        rowKey={(row) => row.id}
      />,
    );

    expect(screen.queryByRole('button', { name: 'Код' })).toBeNull();
    expect(screen.getByRole('columnheader').getAttribute('aria-sort')).toBeNull();
  });
});

describe('«Showing N of M · Show more» поверх курсорної пагінації', () => {
  it('показує N і M і кличе переданий обробник', () => {
    const more = vi.fn();

    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={docs}
        rowKey={(row) => row.id}
        total={112}
        onShowMore={more}
        showMoreLabel="Показати ще"
      />,
    );

    /*
     * ⛔ Mutation proof on the NUMBERS: replace `formatNumber(total)` with
     * `formatNumber(shown)` — the total becomes «3 / 3», and this line fails. Exactly
     * these two numbers distinguish an honest total from a stub.
     */
    expect(screen.getByText('3 / 112')).toBeDefined();

    // ⛔ Mutation proof on the ACTION: remove `onClick={onShowMore}` — the button
    // stays in place and gets pressed, but the call counter stays zero.
    fireEvent.click(screen.getByRole('button', { name: 'Показати ще' }));
    expect(more).toHaveBeenCalledOnce();
  });

  it('коли показано все — кнопки немає, підсумок лишається', () => {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={docs}
        rowKey={(row) => row.id}
        total={docs.length}
        onShowMore={vi.fn()}
        showMoreLabel="Показати ще"
      />,
    );

    // A button that adds nothing is the same dead-end screen as
    // «retry» on a permission refusal.
    expect(screen.queryByRole('button', { name: 'Показати ще' })).toBeNull();
    expect(screen.getByText('3 / 3')).toBeDefined();
  });

  it('без `total` підсумок не малюється зовсім (D15-06)', () => {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={docs}
        rowKey={(row) => row.id}
        onShowMore={vi.fn()}
        showMoreLabel="Показати ще"
      />,
    );

    // «3 / 3» on the first page of a cursor-based fetch would be a FALSEHOOD, not
    // a stub: the server has not yet said how many there are in total.
    expect(document.querySelector('[data-table-count]')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Показати ще' })).toBeNull();
  });
});

describe('L10: порожньо ≠ фільтр нічого не знайшов ≠ помилка', () => {
  /** Visible text of the entire view. */
  function shownText(): string {
    return document.body.textContent ?? '';
  }

  function showEmpty(): string {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={[]}
        rowKey={(row) => row.id}
        emptyTitle="Документів ще немає"
        emptyHint="Створіть перший документ періоду."
      />,
    );

    const text = shownText();
    cleanup();

    return text;
  }

  function showFiltered(): string {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={[]}
        rowKey={(row) => row.id}
        filtered
        emptyTitle="Документів ще немає"
        emptyHint="Створіть перший документ періоду."
        noMatchTitle="Фільтр нічого не знайшов"
        noMatchHint="Спробуйте зняти фільтр за періодом."
        onClearFilters={vi.fn()}
        clearFiltersLabel="Зняти фільтри"
      />,
    );

    const text = shownText();
    cleanup();

    return text;
  }

  function showError(): string {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={undefined}
        rowKey={(row) => row.id}
        error={refusal()}
        emptyTitle="Документів ще немає"
      />,
    );

    const text = shownText();
    cleanup();

    return text;
  }

  it('три стани дають три РІЗНІ екрани', () => {
    const empty = showEmpty();
    const filtered = showFiltered();
    const failed = showError();

    /*
     * ⛔ Mutation proof: in `DataTable.tsx` replace
     * `kind === 'filtered' ? noMatchTitle : emptyTitle` with just `emptyTitle`
     * (the same for `hint` and `action`) — `empty` and `filtered` become
     * literally identical, and the very first `not.toBe` fails.
     */
    expect(empty).not.toBe(filtered);
    expect(filtered).not.toBe(failed);
    expect(empty).not.toBe(failed);
  });

  it('порожньо: пояснення без кнопки скидання фільтрів', () => {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={[]}
        rowKey={(row) => row.id}
        emptyTitle="Документів ще немає"
        emptyHint="Створіть перший документ періоду."
        onClearFilters={vi.fn()}
        clearFiltersLabel="Зняти фільтри"
      />,
    );

    expect(screen.getByText('Документів ще немає')).toBeDefined();

    // ⛔ A reset button here would be a lie: no filter is applied, there is nothing
    // to clear. Mutation proof: make `stateAction` unconditionally `clearButton`
    // — this line fails.
    expect(screen.queryByRole('button', { name: 'Зняти фільтри' })).toBeNull();

    // And this is NOT an error: `role="alert"` is exactly what distinguishes them for
    // a screen reader (`AsyncBoundary.states.test.tsx`).
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('фільтр нічого не знайшов: власний текст і робоча кнопка скидання', () => {
    const clear = vi.fn();

    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={[]}
        rowKey={(row) => row.id}
        filtered
        emptyTitle="Документів ще немає"
        noMatchTitle="Фільтр нічого не знайшов"
        onClearFilters={clear}
        clearFiltersLabel="Зняти фільтри"
      />,
    );

    expect(screen.getByText('Фільтр нічого не знайшов')).toBeDefined();
    expect(screen.queryByText('Документів ще немає')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Зняти фільтри' }));
    expect(clear).toHaveBeenCalledOnce();
  });

  it('помилка: код і кореляція, кнопка «повторити», і НЕ «даних немає»', () => {
    const retry = vi.fn();

    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={undefined}
        rowKey={(row) => row.id}
        error={refusal()}
        onRetry={retry}
        emptyTitle="Документів ще немає"
      />,
    );

    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('HTTP-500');
    expect(alert.textContent).toContain('cid-table-1');

    /*
     * ⛔ This is exactly what `FR-14.22` catches: a failed request also leaves the list
     * empty, and checking emptiness before the error would show «no data»
     * where the server refused.
     */
    expect(screen.queryByText('Документів ще немає')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: '⟦common.retry⟧' }));
    expect(retry).toHaveBeenCalledOnce();
  });

  it('403 лишається окремим четвертим станом — без кнопки «повторити»', () => {
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={undefined}
        rowKey={(row) => row.id}
        error={
          new EcrApiError({
            title: 'Немає права на цей ресурс',
            detail: 'You do not have permission for this action.',
            status: 403,
            errorCode: 'ECR-AUTH-0403',
            correlationId: 'cid-table-403',
          })
        }
        onRetry={vi.fn()}
      />,
    );

    expect(screen.getByRole('alert').textContent).toContain('cid-table-403');
    expect(screen.queryByRole('button')).toBeNull();
  });
});

describe('Розмітка таблиці', () => {
  it('шапка закріплена класом набору, а не власним стилем', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    // ⚠ The same class that already stands on twenty tables of the application
    // (`shared/theme/motion.css`). A second pinning, written here,
    // would diverge from it on the very first change of the background token.
    expect(screen.getByRole('table').classList.contains('ecr-sticky-head')).toBe(true);
  });

  it('D15-06: порожнє значення лишає клітинку порожньою — без прочерку', () => {
    renderWithMantine(<DataTable<Doc> columns={columns} rows={docs} rowKey={(row) => row.id} />);

    const row = document.querySelector('[data-row-key="1"]');
    const owner = row?.querySelectorAll('td')[2];

    // ⛔ `KIT.md` §6.5 prescribes «—» here; directive #15 removes that: a dash
    // is the claim «it is empty here», which in half the cases is untrue.
    expect(owner?.textContent).toBe('');
  });

  it('клац по рядку кличе обробник із самим рядком', () => {
    const open = vi.fn();

    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={docs}
        rowKey={(row) => row.id}
        onRowClick={open}
        rowLabel={(row) => `Документ ${row.code}`}
      />,
    );

    fireEvent.click(screen.getByRole('row', { name: 'Документ Gamma' }));
    expect(open).toHaveBeenCalledWith(docs[2]);
  });

  it('rowLabel повернув null — рядок лишається БЕЗ aria-label, а не з порожнім', () => {
    /*
     * ⛔ This case appeared after the FIRST real consumer
     * (`SourcesPage`). With the signature `=> string` the only way «not to put
     * a label on this row» was an empty string — and `aria-label=""` is also an
     * attribute, and on `<tr>` it REPLACES the reading of cells: the row would have been left
     * without an accessible name altogether. That is, an attempt NOT to spoil accessibility
     * would spoil it worse than a label on every row.
     *
     * ⚠ What is checked is exactly the ABSENCE of the attribute, not its value:
     * `getAttribute` would return `''` for `aria-label=""` too, and no
     * string comparison would tell these two cases apart.
     */
    renderWithMantine(
      <DataTable<Doc>
        columns={columns}
        rows={docs}
        rowKey={(row) => row.id}
        rowLabel={(row) => (row.code === 'Gamma' ? `Документ ${row.code}` : null)}
      />,
    );

    const named = document.querySelector('[data-row-key="3"]');
    const plain = document.querySelector('[data-row-key="1"]');

    expect(named?.getAttribute('aria-label')).toBe('Документ Gamma');
    expect(plain?.hasAttribute('aria-label')).toBe(false);

    // ⚠ And the mirror: a row without its own name is read by its cells.
    expect(plain?.textContent ?? '').toContain('alpha');
  });
});
