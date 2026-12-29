import { useMemo, type JSX } from 'react';
import { Anchor, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssues } from '@/features/calculationIssues/api';
import { requestIssuesTab } from '@/features/documents/notices/useOpenStatus';
import { groupUnmatchedRows, type UnmatchedTableGroup } from '@/features/documents/unmatchedRowsModel';
import { groupHint, groupTitle, rowLabel } from '@/features/documents/unmatchedRowsText';
import { t } from '@/shared/i18n';

/** Tables and rows named here; the full list with a jump to every cell is in Issues, and what is left out is said. */
const TablesShown = 3;
const RowsShown = 5;
/** Values the rules of a table accept: the hint of a row without a rule sends the reader to them. */
const ValuesShown = 8;

/**
 * Why there are no numbers, by table; without a sheet copy: the panel is about the sheets of the template.
 *
 * ⚠ With numbers in place only the rows the calculation missed are named: inactive rows and kept results of the year are not a
 * problem then.
 */
export function useNotCalculated(
  issues: CalculationIssues | undefined,
  tables: readonly DocumentTableDto[],
  withoutNumbers: boolean,
): { readonly count: number; readonly groups: readonly UnmatchedTableGroup[] } {
  const all = useMemo(
    () =>
      groupUnmatchedRows(
        (issues?.items ?? []).filter((issue) => (issue.sheetCopyId ?? null) === null),
        tables,
        issues?.tables ?? [],
      ),
    [issues, tables],
  );
  const missed = all.filter((group) => group.rows.length > 0);

  return {
    // A row is counted once, no matter in how many groups of its table it stands.
    count: new Set(missed.flatMap((group) => group.rows.map((row) => `${group.key.split('!')[0] ?? ''}\u001f${row.rowKey}`))).size,
    groups: withoutNumbers ? all : missed,
  };
}

/** «Calculated only for «Fuel»: 0903, 0905, +2 more»; `null` — the server gave no list for the table. */
function allowedText({ hint }: UnmatchedTableGroup): string | null {
  if (hint === null || hint.options.length === 0) return null;

  const values = hint.options.slice(0, ValuesShown);
  const rest = hint.options.length - values.length;
  if (rest > 0) values.push(t('document.unmatchedRows.allowedMore', { count: String(rest) }));

  return t('document.unmatchedRows.allowed', { column: hint.columns.join(', '), values: values.join(', ') });
}

/** The rows without a number: which table, which rows, why, and what to do. */
export function NotCalculatedReasons({
  count,
  groups,
}: {
  readonly count: number;
  readonly groups: readonly UnmatchedTableGroup[];
}): JSX.Element {
  const more = groups.length - TablesShown;

  return (
    <Stack gap="xs" data-testid="calc-results-not-calculated">
      {count > 0 && <Text size="sm">{t('documents.calculationResultsNotCalculatedHint', { count: String(count) })}</Text>}
      {groups.slice(0, TablesShown).map((group) => {
        const rows = group.rows.slice(0, RowsShown).map((row) => rowLabel(row, group.rejected && !group.inputsByMonth));
        const rest = group.rows.length - rows.length;
        if (rest > 0) rows.push(t('document.unmatchedRows.more', { count: String(rest) }));
        const allowed = allowedText(group);
        const hint = groupHint(group);

        return (
          <div key={group.key} data-testid="calc-results-reason">
            <Text size="sm" fw={500}>
              {groupTitle(group)}
            </Text>
            {rows.length > 0 && <Text size="sm">{rows.join('; ')}</Text>}
            {allowed !== null && <Text size="sm">{allowed}</Text>}
            {hint !== null && (
              <Text size="sm" c="dimmed">
                {hint}
              </Text>
            )}
          </div>
        );
      })}
      {more > 0 && (
        <Text size="sm" data-testid="calc-results-more-reasons">
          {t('documents.calculationReasonsMore', { count: String(more) })}
        </Text>
      )}
      {/* Inactive rows alone are left out on purpose: there is nothing to open. */}
      {groups.some((group) => !group.inactive) && (
        <Text size="sm">
          <Anchor
            component="button"
            type="button"
            size="sm"
            data-testid="calc-results-not-calculated-link"
            onClick={requestIssuesTab}
          >
            {count > 0 ? t('documents.calculationResultsNotCalculatedShow') : t('document.notices.showIssues')}
          </Anchor>
        </Text>
      )}
    </Stack>
  );
}
