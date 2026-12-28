import { Fragment, Suspense, useContext, useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { useQueries } from '@tanstack/react-query';
import type { ValidationFindingDto } from '@/api/types';
import type { LockedRowItem } from '@/features/grid/rowAttentionStore';
import { getDocumentPeriodReopen, periodReopenKey } from '@/features/documents/periodReopen/api';
import { isOpaqueRowKey, rowKeyText } from '@/features/grid/rowKeyText';
import { formatMonthName } from '@/shared/format/period';
import { DocumentPeriodContext } from '@/features/documents/documentPeriod';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { language, t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** Dialog for opening a month for the document — a separate chunk, as in the closed-period banner (`D-132`). */
const DocumentPeriodReopenDialog = lazyPart(async () => ({
  default: (await import('@/features/documents/periodReopen/DocumentPeriodReopenDialog')).DocumentPeriodReopenDialog,
}), DialogNotLoaded);

/**
 * ✎ B51 (1): languages in which the month name in text is lowercase («закрытые месяцы (январь, …)», «Открыть январь
 * 2026 …»). The catalog (`periods.month.N`) keeps it capitalized, because it is also the period label («Январь 2026»), so the catalog
 * is not changed, and the case is lowered where the name is inserted into a sentence. Not `Intl`: the browser has no ICU `kk` (see
 * `formatMonthYear`).
 */
const LowercaseMonthLanguages: ReadonlySet<string> = new Set(['ru', 'kz', 'kk', 'uk']);

/** Month name (or «Январь 2026») inside a sentence: a lowercase first letter where that is the way it is written. */
function inSentence(name: string): string {
  const lang = language();
  if (!LowercaseMonthLanguages.has(lang) || name === '') return name;

  return name.charAt(0).toLocaleLowerCase(lang === 'kz' ? 'kk' : lang) + name.slice(1);
}

/** «January», «January and April», «January, April and July» — names from the month catalog, the conjunction — from the catalog. */
export function monthsText(months: readonly number[]): string {
  const names = months.map(formatMonthName).filter((name) => name !== '').map(inSentence);
  const last = names[names.length - 1];
  if (last === undefined) return '';
  if (names.length === 1) return last;

  return t('inspector.attention.monthList', { list: names.slice(0, -1).join(', '), last });
}

/**
 * «LTD-A01 (Gasoline blow torch)»; without a name — the code. The service GUID key (a row added by a person) does not go into the text:
 * «3 (B12 diesel generator DG-1)» after the template word «Row», without a name — «3».
 */
export function rowTitle(item: Pick<LockedRowItem, 'rowKey' | 'rowName' | 'rowOrdinal'>): string {
  if (!isOpaqueRowKey(item.rowKey)) return item.rowName === null ? item.rowKey : `${item.rowKey} (${item.rowName})`;

  const number = item.rowOrdinal === undefined ? '' : String(item.rowOrdinal);
  if (item.rowName === null) return number === '' ? rowKeyText(item.rowKey) : number;

  return number === '' ? item.rowName : `${number} (${item.rowName})`;
}

/**
 * ✎ 12.11 (human, doc 96 T3_00): one short sentence per row — the row (code and name) and months by names, without raw
 * column headers («Row LTD-A01 (Gasoline blow torch): the January, April and July columns are in closed months
 * and can't be edited here.»). Columns — only in the expansion.
 */
export function lockedRowSentence(item: LockedRowItem): string {
  const months = monthsText(item.months);
  const params = { row: rowTitle(item), months: months === '' ? item.columns : months };

  return item.months.length === 1
    ? t('inspector.attention.lockedRowOne', params)
    : t('inspector.attention.lockedRowMany', params);
}

/**
 * «Reopen January 2026 for this document…» / «Открыть январь 2026 для этого документа…». A month that STARTS the sentence
 * (kz «{period} осы құжат үшін ашу…») keeps the capital letter. `kind` - of a period that is not a month: its name ("Q2 2026") stays as it is.
 */
export function reopenLabel(periodKey: number, kind?: string): string {
  const Probe = '\u0000';
  const period = formatPeriodKey(periodKey, kind);
  const leading = kind !== undefined || t('document.reopen.action', { period: Probe }).startsWith(Probe);

  return t('document.reopen.action', { period: leading ? period : inSentence(period) });
}

export interface LockedRowsProps {
  readonly documentId: number;
  readonly tableDefId: number | undefined;
  readonly rows: readonly LockedRowItem[];
  /** Jump to the row — the same path as the check item (`onSelectFinding` of the page). */
  readonly onSelect: (finding: ValidationFindingDto) => void;
}

/**
 * «closed month» items by the rows of one table and, under them, the action «Reopen <month> for this document…» —
 * ONLY for the one the server allows it (`GET …/period-reopen` → `canOpen`, the same request and cache as in the closed-period
 * banner). Without the right — a sentence about who can (`document.reopen.noPermission`).
 */
export function LockedRows({ documentId, tableDefId, rows, onSelect }: LockedRowsProps): JSX.Element | null {
  const kind = useContext(DocumentPeriodContext)?.kind;
  const [reopening, setReopening] = useState<{ periodKey: number; defaultOpenUntil: string } | null>(null);
  const periodKeys = [...new Set(rows.flatMap((row) => row.periodKeys))].sort((a, b) => a - b);
  const states = useQueries({
    queries: periodKeys.map((periodKey) => ({
      queryKey: periodReopenKey(documentId, periodKey),
      queryFn: () => getDocumentPeriodReopen(documentId, periodKey),
    })),
  });

  if (rows.length === 0) return null;

  const openable = periodKeys.flatMap((periodKey, index) => {
    const state = states[index]?.data;
    return state !== undefined && state.active === null && state.canOpen ? [{ periodKey, defaultOpenUntil: state.defaultOpenUntil }] : [];
  });
  const denied = states.some((query) => query.data?.active === null && query.data.denial === 'NoPermission');

  return (
    <>
      {rows.map((row) => (
        <Fragment key={row.key}>
          <button
            type="button"
            className="ecr-insp-issue"
            data-severity="Warning"
            data-inspector-attention={row.key}
            data-inspector-locked-row={row.key}
            title={t('document.validationGoTo')}
            onClick={() => {
              if (tableDefId === undefined) return;
              onSelect({
                tableDefId,
                tableInstanceId: row.tableInstanceId,
                rowKey: row.rowKey,
                columnCode: row.columnCode === '' ? null : row.columnCode,
                ruleCode: 'PERIOD-LOCKED',
                severity: 'Warning',
                message: '',
                blocksSave: false,
              } as ValidationFindingDto);
            }}
          >
            <span className="ecr-insp-sev">
              <svg width={16} height={16} viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth={2}>
                <path d="M7 11V8a5 5 0 0 1 10 0v3M5 11h14v10H5z" />
              </svg>
            </span>
            <span>{lockedRowSentence(row)}</span>
          </button>
          {row.columns !== '' && (
            <details className="ecr-insp-details" data-inspector-locked-columns={row.key}>
              <summary>{t('inspector.attention.lockedColumns')}</summary>
              <Text size="xs" c="dimmed">
                {row.columns}
              </Text>
            </details>
          )}
        </Fragment>
      ))}
      {openable.length > 0 && (
        <Group gap="xs" wrap="wrap" data-inspector-locked-reopen="">
          {openable.map((month) => (
            <Button
              key={month.periodKey}
              size="xs"
              variant="light"
              data-inspector-reopen={month.periodKey}
              onClick={() => setReopening(month)}
            >
              {reopenLabel(month.periodKey, kind)}
            </Button>
          ))}
        </Group>
      )}
      {openable.length === 0 && denied && (
        <Text size="sm" data-inspector-reopen-denied="">
          {t('document.reopen.noPermission')}
        </Text>
      )}
      {reopening !== null && (
        <Suspense fallback={null}>
          <DocumentPeriodReopenDialog
            documentId={documentId}
            periodKey={reopening.periodKey}
            defaultOpenUntil={reopening.defaultOpenUntil}
            onClose={() => setReopening(null)}
          />
        </Suspense>
      )}
    </>
  );
}
