import type { CellProps, CellTemplate, ColumnRegular } from '@revolist/revogrid';
import type { TableSliceDto } from '@/api/types';
import { formatDecimal } from '@/shared/format/number';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { cellKey, dayMonth, divideNumbers, dottedDate, monthOf, wholeTo, type PermitGridMarks, type SplitCellMark } from './splitModel';
import type { SplitTarget } from './splitRequest';
import './permitMarks.css';

/**
 * Feature (j) in the grid, on top of the columns `gridColumns` built (the grid code itself stays as it was):
 *  - j1b: the permit cell of a row with history shows it in two lines — «KZ…A until 14.02 / KZ…B from 15.02»;
 *  - j2cell: a month cell shared by two permits — amber «Split needed» while it holds one value, then its total with a
 *    split glyph;
 *  - a calculated cell of such a row — the tooltip «not split: counts toward the permit valid on the month's last day».
 *
 * ⚠ A column nothing applies to is returned as the SAME object — RevoGrid sees no change.
 */
export function withPermitMarks(
  columns: readonly ColumnRegular[],
  slice: TableSliceDto,
  marks: PermitGridMarks,
  rowKeyOf: (model: unknown) => string,
): ColumnRegular[] {
  if (marks.rows.size === 0) return [...columns];

  const splitColumns = new Set([...marks.cells.values()].map((mark) => mark.columnCode));
  const creditedColumns = new Set([...marks.credited.keys()].map((key) => key.slice(key.indexOf(':') + 1)));
  const permitColumns = new Set([...marks.rows.values()].map((row) => row.columnCode));
  const calculated = new Set(
    slice.columns
      .filter((column) => column.dataType === 'Calculated')
      .map((column) => column.code),
  );

  return columns.map((column) => {
    const code = typeof column.prop === 'string' ? column.prop : String(column.prop ?? '');
    const isPermit = permitColumns.has(code);
    const isSplit = splitColumns.has(code);
    const isCalculated = calculated.has(code) || creditedColumns.has(code);
    if (!isPermit && !isSplit && !isCalculated) return column;

    const original = column.cellTemplate;
    const originalProps = column.cellProperties;

    const cellTemplate: CellTemplate = (h, props, extra) => {
      const rowKey = rowKeyOf(props.model);
      const base = (): unknown =>
        original === undefined ? (props.value === null || props.value === undefined ? '' : String(props.value)) : original(h, props, extra);

      if (isPermit) {
        const row = marks.rows.get(rowKey);
        if (row !== undefined && row.columnCode === code) {
          return h(
            'span',
            { class: 'ecr-permit-history', 'data-permit-history-cell': '' },
            permitHistoryLines(row.permits).map(({ permit, date }) =>
              h('span', { class: 'ecr-permit-history-line' }, [
                h('span', { class: 'ecr-permit-history-name' }, date === null ? permit : `${permit} `),
                ...(date === null ? [] : [h('span', { class: 'ecr-permit-history-date' }, date)]),
              ]),
            ),
          );
        }
      }

      const mark = isSplit ? marks.cells.get(cellKey(rowKey, code)) : undefined;
      if (mark?.needsSplit === true) {
        // F13 p220 re-check P3: a narrow month column cut «Split n…» — the cell says «Split», the full «Split needed» is
        // its accessible name and tooltip.
        return h('span', { class: 'ecr-cell-split ecr-cell-split--needed', 'data-split-cell': 'needed', 'aria-label': t('permits.cell.splitNeeded') }, [
          h('span', { class: 'ecr-cell-split-glyph', 'aria-hidden': 'true' }),
          h('span', { class: 'ecr-cell-split-label', title: t('permits.cell.splitNeeded'), 'aria-hidden': 'true' }, t('permits.cell.splitShort')),
        ]);
      }
      if (mark?.isSplit === true || mark?.outOfDate === true) {
        return h('span', { class: 'ecr-cell-split', 'data-split-cell': mark.isSplit ? 'split' : 'out-of-date' }, [
          h('span', { class: 'ecr-cell-split-glyph', 'aria-hidden': 'true' }),
          base() as ReturnType<typeof h>,
        ]);
      }

      return base();
    };

    const cellProperties = (props: Parameters<NonNullable<ColumnRegular['cellProperties']>>[0]): CellProps => {
      const own = (originalProps?.(props) ?? {}) as CellProps;
      const rowKey = rowKeyOf(props.model);
      const mark = isSplit ? marks.cells.get(cellKey(rowKey, code)) : undefined;
      const credited = marks.credited.get(cellKey(rowKey, code));
      const whole = marks.whole.get(cellKey(rowKey, code));
      const history = isPermit ? marks.rows.get(rowKey) : undefined;
      const note =
        history !== undefined && history.columnCode === code
          ? permitHistoryLines(history.permits).map(({ permit, date }) => (date === null ? permit : `${permit} ${date}`)).join('\n')
          : mark !== undefined
          ? splitHint(mark)
          : credited !== undefined
            ? t('permits.cell.credited', {
                month: formatMonthName(monthOf(credited.month).month),
                permit: credited.permit,
                date: dottedDate(credited.lastDay),
              })
            : whole !== undefined
              ? t(whole)
              : null;
      if (note === null) return own;

      const title = typeof own['title'] === 'string' && own['title'].length > 0 ? `${own['title']}\n${note}` : note;
      const extraClass = mark?.needsSplit === true || mark?.outOfDate === true ? 'ecr-cell-split-needed' : mark?.isSplit === true ? 'ecr-cell-split-done' : null;

      return { ...own, title, ...(extraClass === null ? {} : { class: joinClass(own['class'], extraClass) }) } as CellProps;
    };

    return { ...column, cellTemplate, cellProperties };
  });
}

/**
 * j2: the cell an editor is about to open on (`beforeeditstart`) — a month shared by two permits gives the split to
 * open instead of the editor; any other cell gives `null` (the normal editor opens). A calculated number is not opened by
 * typing: where the template allows a manual value, the editor is the place for it; it is divided from the Inspector.
 */
export function splitTargetOfEditStart(
  marks: PermitGridMarks,
  detail: { readonly prop?: unknown; readonly model?: unknown },
  table: Omit<SplitTarget, 'rowKey' | 'columnCode'>,
  rowKeyOf: (model: unknown) => string,
): SplitTarget | null {
  const rowKey = rowKeyOf(detail.model);
  const columnCode = typeof detail.prop === 'string' ? detail.prop : String(detail.prop ?? '');

  return marks.cells.get(cellKey(rowKey, columnCode))?.isCalculated === false ? { ...table, rowKey, columnCode } : null;
}

/** «KZ…A until 14.02», «KZ…B from 15.02» — what the permit cell of a row with history shows. */
export function permitHistoryLines(permits: readonly { permit: string; from: string | null; until: string | null }[]): { permit: string; date: string | null }[] {
  return permits.map(({ permit, from, until }) => ({
    permit,
    date: from !== null ? t('permits.cell.from', { date: dayMonth(from) }) : until !== null ? t('permits.cell.until', { date: dayMonth(until) }) : null,
  }));
}

function splitHint(mark: SplitCellMark): string {
  const { month } = monthOf(mark.month.month);
  const name = formatMonthName(month);
  if (mark.isCalculated) {
    if (mark.isSplit) return t('permits.divide.divided', { month: name });
    // The server asks to divide only a number that a person put in place of the formula's one: not a calculated number any more (F04).
    if (!mark.outOfDate) return t('permits.divide.typedOver', { month: name });
    const { entered, number } = divideNumbers(mark);

    return t('permits.divide.outOfDate', { month: name, entered: formatDecimal(entered) ?? entered, number: formatDecimal(number) ?? number, ...wholeTo(mark) });
  }

  return mark.needsSplit
    ? `${t('permits.cell.splitHint', { month: name })}\n${t('permits.split.limitsOnTotal')}`
    : `${t('permits.cell.splitDone', { month: name })}\n${t('permits.split.limitsOnTotal')}`;
}

function joinClass(own: unknown, extra: string): string {
  if (typeof own === 'string') return own.length === 0 ? extra : `${own} ${extra}`;
  if (typeof own === 'object' && own !== null) {
    const names = Object.entries(own as Record<string, unknown>)
      .filter(([, on]) => on === true)
      .map(([name]) => name);

    return [...names, extra].join(' ');
  }

  return extra;
}
