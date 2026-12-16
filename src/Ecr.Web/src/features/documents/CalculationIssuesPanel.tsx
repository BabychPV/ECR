import { useMemo, useState, type JSX } from 'react';
import { Alert, Badge, Button, Collapse, Group, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { calcErrorCause } from '@/features/grid/calcError';
import { formatDateTime } from '@/shared/format/datetime';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { language, t } from '@/shared/i18n';
import { Timestamp } from '@/shared/ui/Timestamp';
import { FormulaErrorsBanner } from './FormulaErrorsBanner';
import { UnmatchedRowsBanner, plural } from './UnmatchedRowsBanner';
import {
  buildIssueCauses,
  formulaErrorsTruncated,
  namesOf,
  type IssueCause,
  type IssueTarget,
} from './calculationIssuesPanelModel';
import type { UnmatchedRows } from './useUnmatchedRows';

interface CalculationIssuesPanelProps {
  /** Користувач сесії (пам'ять згортання вкладених переліків). */
  readonly userId?: number | undefined;
  /** ✎ D-565: документ — щоб рядок StepError відкривав записаний крок, що впав. */
  readonly documentId?: number | undefined;
  readonly periodKey: number;
  readonly rows: UnmatchedRows;
  /** Усі таблиці документа за період: назви, екземпляр для переходу. */
  readonly tables: readonly DocumentTableDto[];
  /** Відкрити комірку/рядок у сітці (той самий шлях, що «Перейти до комірки»). */
  readonly onOpenCell: (tableInstanceId: number, rowKey: string, columnCode: string | null) => void;
  /**
   * «Відкрити HSE400»: перехід до документа HSE400 року; `false` — документа не знайдено (панель каже про це).
   * Без обробника кнопки немає.
   */
  readonly onOpenSourceDocument?: ((templateCode: string | null) => Promise<boolean>) | undefined;
  /**
   * ✎ B80 N4: «Відкрити HSE400» причини джерела — перехід до місяця документа-джерела (`/documents/{id}?periodKey=…`).
   * Лише коли читач може відкрити джерело (`sourceDocumentId` ≠ `null`); без обробника кнопки немає.
   */
  readonly onOpenSource?: ((documentId: number, periodKey: number) => void) | undefined;
  readonly narrow?: boolean;
}

/** «N місяців» (B80: бейдж причини джерела); ключі літералами — сторож каталогу. */
function monthsText(count: number): string {
  let category: string;
  try {
    category = new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: String(count) };
  if (category === 'one') return t('document.calcIssues.months.one', params);
  if (category === 'few') return t('document.calcIssues.months.few', params);

  return t('document.calcIssues.months.other', params);
}

/**
 * «N клітинок» мовою інтерфейсу (`Intl.PluralRules`; ключі літералами — сторож каталогу). ✎ F13 P3-3: `atLeast` —
 * перелік обрізано сервером, кількість — нижня межа: «N+ cells» (форма множини).
 */
function cellsText(count: number, atLeast = false): string {
  let category: string;
  try {
    category = atLeast ? 'other' : new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: atLeast ? `${String(count)}+` : String(count) };
  if (category === 'one') return t('document.calcIssues.cells.one', params);
  if (category === 'few') return t('document.calcIssues.cells.few', params);

  return t('document.calcIssues.cells.other', params);
}

/** Заголовок причини — людськими словами, без формул і кодів. */
function causeTitle(cause: IssueCause): string {
  switch (cause.kind) {
    case 'sourceProjectMissing':
      // ✎ hse400-direct-ref AC-4 (P-1130-HSE400-NOSRC): DOCVALUE, а в проєкті немає HSE400 — даних немає, подання заблоковано.
      return t('document.calcIssues.source.projectMissing.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceNotApproved':
      return t('document.calcIssues.source.notApproved.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceChanged':
      // ✎ F5-R (D-570): зв'язка Any — змінено ДАНІ джерела (не його затвердження).
      return (cause.source?.sourceChangedAt ?? null) !== null
        ? t('document.calcIssues.source.changedData.title', { months: namesOf(cause.subjects, 4) })
        : t('document.calcIssues.source.changed.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceEmptyMonth':
      return t('document.calcIssues.source.emptyMonth.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceAmbiguous':
      // ✎ fx-source-stream-ambiguous-text: причина — умова вибору таблиці у формулі, не документ-джерело.
      return t('document.calcIssues.source.ambiguous.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceOther':
      return t('document.calcIssues.source.other.title', { months: namesOf(cause.subjects, 4) });
    case 'sourceDocument':
      return cause.subjects.length > 0
        ? t('document.calcIssues.hse400.title', { count: String(cause.subjects.length) })
        : t('document.calcIssues.hse400.titleAny');
    case 'formula':
      return t('document.calcIssues.formula.title', { cause: calcErrorCause(cause.errorCode ?? '') });
    case 'blocked':
      return t('document.calcIssues.blocked.title');
    case 'missingInputs':
      return t('document.calcIssues.missingInputs.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'rejected':
      return t('document.calcIssues.rejected.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'unmatched':
      return t('document.calcIssues.unmatched.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'stepError':
      return t('document.calcIssues.stepError.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
    case 'inactive':
      return t('document.calcIssues.inactive.title', { rows: plural('document.unmatchedRows.rows', cause.count) });
  }
}

/** Підрядок причини: що саме (паливо), які показники, де (таблиці). */
function causeDetail(cause: IssueCause): string {
  // ✎ B80 N4: місяці — уже в заголовку; у підрядку лише документ-джерело (недоступне — окрема примітка в рядку).
  if (cause.source !== undefined) return cause.source.label ?? '';
  const parts: string[] = [];
  if (cause.subjects.length > 0) parts.push(namesOf(cause.subjects));
  if (cause.unit === 'cells' && cause.indicators.length > 0) {
    parts.push(
      t('document.calcIssues.indicators', {
        count: String(cause.indicators.length),
        names: namesOf(cause.indicators),
      }),
    );
  }
  if (cause.tables.length > 0) {
    parts.push(
      cause.tables.length === 1
        ? cause.tables[0]!
        : t('document.calcIssues.inTables', { tables: plural('document.unmatchedRows.tables', cause.tables.length) }),
    );
  }
  // ✎ F13 P3-4 (макет: «заповніть позначені клітинки»): що зробити — лише там, де дія в самій сітці (бракує входів,
  // категорію не визначено). Для HSE400 дія — «Open HSE400», для рядків без правила — змінити код (у деталях).
  if (cause.kind === 'missingInputs' || cause.kind === 'rejected') parts.push(t('document.calcIssues.fillMarked'));

  return parts.join(' · ');
}

/**
 * ✎ B78 (людина 13.11, погоджений макет `.sync-local\reports\B78-calc-issues-mockup.md`): ОДНА панель «Проблеми
 * розрахунку» замість двох банерів («Formula errors» і «Some rows are not included»).
 *
 * - Заголовок: «Розрахунок за <місяць> не завершено · подання заблоковано» (є помилки формул) і час прогону.
 * - Один рядок на ПРИЧИНУ (не на комірку) з бейджем кількості й людськими назвами (паливо назвою, не Id).
 * - Дії: «Відкрити HSE400» — лише коли причина в складі HSE400; «Показати клітинки/рядки» — перехід до першої
 *   комірки причини (решта позначена в сітці) і розгорнуті деталі з переліком.
 * - Формули, коди, переліки комірок і номери рядків — лише в згорнутих «Технічних деталях» (колишні банери, вбудовано).
 *
 * ⛔ Тон: є помилка формули — `statusError` (блокує подання); лише рядки поза розрахунком — `brand` (інформація).
 */
export function CalculationIssuesPanel({
  userId,
  documentId,
  periodKey,
  rows,
  tables,
  onOpenCell,
  onOpenSourceDocument,
  onOpenSource,
  narrow = false,
}: CalculationIssuesPanelProps): JSX.Element | null {
  const causes = useMemo(() => buildIssueCauses(rows, tables), [rows, tables]);
  const [details, setDetails] = useState(false);
  // ✎ F13 P3-2: підсумок «Відкрити HSE400» — документа немає або відкрити не вдалося (відмова API).
  const [hse400State, setHse400State] = useState<'idle' | 'pending' | 'notFound' | 'failed'>('idle');

  if (causes.length === 0) return null;

  // ✎ B80 N4: не затверджений місяць джерела теж блокує подання й затвердження (`sourceMonthNotApproved`).
  const blocking =
    rows.formulaErrors.length > 0 ||
    causes.some((cause) => cause.kind === 'sourceNotApproved' || cause.kind === 'sourceProjectMissing');
  const truncated = formulaErrorsTruncated(rows);
  const period = formatPeriodKey(periodKey);
  // ✎ W15z M4: документ «рік» малює панель на КОЖЕН місяць із проблемами — id деталей власний на період (без дублікатів).
  const detailsId = `document-calc-issues-details-${String(periodKey)}`;

  const show = (target: IssueTarget | null): void => {
    setDetails(true);
    if (target !== null) onOpenCell(target.tableInstanceId, target.rowKey, target.columnCode);
  };

  // ✎ no-hardcode PR11 (огляд L #1286): документ шаблону-джерела, який назвав сервер для цієї причини.
  const openHse400 = async (templateCode: string | null): Promise<void> => {
    if (onOpenSourceDocument === undefined) return;
    setHse400State('pending');
    try {
      setHse400State((await onOpenSourceDocument(templateCode)) ? 'idle' : 'notFound');
    } catch {
      setHse400State('failed');
    }
  };

  return (
    <Alert
      color={blocking ? 'statusError' : 'brand'}
      variant="light"
      py="xs"
      data-testid="document-calc-issues"
      data-blocking={blocking ? 'true' : 'false'}
      data-period={periodKey}
    >
      <Group justify="space-between" wrap="wrap" gap="xs" align="baseline">
        {/* ⚠ `role="status"` — на тексті заголовка: Mantine `Alert` власну `role` не приймає (завжди `alert`). */}
        <Text size="sm" fw={600} role="status" data-testid="document-calc-issues-title" flex={1} miw={0}>
          {blocking
            ? t('document.calcIssues.titleBlocked', { period })
            : t('document.calcIssues.title', { period })}
        </Text>
        {rows.finishedAt !== null && (
          <Text size="xs" c="dimmed" data-testid="document-calc-issues-updated">
            {t('document.unmatchedRows.lastRun', { time: formatDateTime(rows.finishedAt) })}
          </Text>
        )}
      </Group>

      <Stack role="list" gap="xs" mt="xs" aria-label={t('document.calcIssues.listLabel')}>
        {causes.map((cause) => {
          const title = causeTitle(cause);
          const detail = causeDetail(cause);
          const atLeast = cause.unit === 'cells' && truncated;
          const badge =
            cause.unit === 'cells'
              ? cellsText(cause.count, atLeast)
              : cause.unit === 'months'
                ? monthsText(cause.count)
                : plural('document.unmatchedRows.rows', cause.count);
          const source = cause.source;
          const sourceId = source?.documentId ?? null;

          return (
            <Group
              role="listitem"
              key={cause.key}
              gap="sm"
              wrap="wrap"
              align="flex-start"
              data-testid="document-calc-issue"
              data-kind={cause.kind}
              data-count={cause.count}
            >
              <Badge
                variant="light"
                color={cause.unit === 'rows' ? 'brand' : 'statusError'}
                miw={88}
                style={{ flexShrink: 0 }}
                data-testid="document-calc-issue-count"
                data-at-least={atLeast ? 'true' : undefined}
              >
                {badge}
              </Badge>
              {/* ✎ docvalue-missing-message: у вузькій колонці інспектора текст колапсував до 1 символа — мінімальна ширина 12rem, далі кнопки переносяться. */}
              <div style={{ flex: '1 1 12rem', minWidth: 'min(12rem, 100%)' }}>
                <Text size="sm" fw={500} data-testid="document-calc-issue-title">
                  {title}
                </Text>
                {detail.length > 0 && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-detail">
                    {detail}
                  </Text>
                )}
                {source !== undefined && source.documentId === null && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-source-unavailable">
                    {t('document.calcIssues.source.unavailable')}
                  </Text>
                )}
                {cause.kind === 'sourceChanged' && source !== undefined && (
                  <Text size="xs" c="dimmed" data-testid="document-calc-issue-source-dates">
                    {source.sourceApprovedAt !== null && (
                      <>
                        {t('document.calcIssues.source.sourceApprovedAt')} <Timestamp value={source.sourceApprovedAt} />
                        {' · '}
                      </>
                    )}
                    {source.sourceChangedAt !== null && (
                      <>
                        {t('document.calcIssues.source.sourceChangedAt')} <Timestamp value={source.sourceChangedAt} />
                        {' · '}
                      </>
                    )}
                    {t('document.calcIssues.source.approvedAt')} <Timestamp value={source.approvedAt} />
                  </Text>
                )}
                {/* ✎ F5-R (D-570, P-1122-4): що робити — переглянути, повернути в роботу чи перерахувати «з затвердженими» (B80 N5). */}
                {cause.kind === 'sourceChanged' && (
                  <Text size="xs" data-testid="document-calc-issue-source-hint">
                    {t('document.calcIssues.source.changed.hint')}
                  </Text>
                )}
                {cause.kind === 'sourceDocument' && hse400State === 'notFound' && (
                  <Text size="xs" data-testid="document-calc-issue-hse400-missing">
                    {t('document.calcIssues.hse400NotFound', { year: String(Math.trunc(periodKey / 100)) })}
                  </Text>
                )}
                {cause.kind === 'sourceDocument' && hse400State === 'failed' && (
                  <Text size="xs" fw={600} role="alert" data-testid="document-calc-issue-hse400-failed">
                    {t('document.calcIssues.hse400OpenFailed')}
                  </Text>
                )}
              </div>
              <Group gap="xs" wrap="nowrap" style={{ flexShrink: 0 }}>
                {cause.kind === 'sourceDocument' && onOpenSourceDocument !== undefined && (
                  <Button
                    size="xs"
                    variant="light"
                    data-testid="document-calc-issue-open-hse400"
                    loading={hse400State === 'pending'}
                    aria-label={`${title} · ${t('document.calcIssues.openHse400')}`}
                    onClick={() => void openHse400(cause.sourceTemplateCode ?? null)}
                  >
                    {t('document.calcIssues.openHse400')}
                  </Button>
                )}
                {source !== undefined && sourceId !== null && onOpenSource !== undefined && (
                  <Button
                    size="xs"
                    variant="light"
                    data-testid="document-calc-issue-open-source"
                    aria-label={`${title} · ${t('document.calcIssues.openHse400')}`}
                    onClick={() => onOpenSource(sourceId, source.periodKey)}
                  >
                    {t('document.calcIssues.openHse400')}
                  </Button>
                )}
                {cause.target !== null && (
                  <Button
                    size="xs"
                    variant="subtle"
                    data-testid="document-calc-issue-show"
                    aria-label={`${title} · ${cause.unit === 'cells' ? t('document.calcIssues.showCells') : t('document.calcIssues.showRows')}`}
                    onClick={() => show(cause.target)}
                  >
                    {cause.unit === 'cells' ? t('document.calcIssues.showCells') : t('document.calcIssues.showRows')}
                  </Button>
                )}
              </Group>
            </Group>
          );
        })}
      </Stack>

      <Button
        variant="subtle"
        size="xs"
        mt="xs"
        aria-expanded={details}
        aria-controls={detailsId}
        onClick={() => setDetails((open) => !open)}
        data-testid="document-calc-issues-details-toggle"
      >
        {details ? `▴ ${t('document.calcIssues.details')}` : `▾ ${t('document.calcIssues.details')}`}
      </Button>
      <Collapse in={details} id={detailsId}>
        <Stack gap="sm" mt="xs">
          {rows.formulaErrors.length > 0 && (
            <FormulaErrorsBanner
              embedded
              userId={userId}
              errors={rows.formulaErrors}
              total={rows.formulaErrorTotal}
              tables={tables}
              onOpenCell={onOpenCell}
            />
          )}
          {rows.issues.length > 0 && (
            <UnmatchedRowsBanner
              embedded
              userId={userId}
              rows={rows}
              tables={tables}
              onOpenRow={onOpenCell}
              narrow={narrow}
              documentId={documentId}
              periodKey={periodKey}
            />
          )}
        </Stack>
      </Collapse>
    </Alert>
  );
}
