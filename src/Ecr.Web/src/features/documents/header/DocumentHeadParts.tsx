import type { CSSProperties, JSX, ReactNode } from 'react';
import { UnstyledButton } from '@mantine/core';
import { periodLabel } from '@/features/workflow/SheetActions';
import { formatDate } from '@/shared/format/datetime';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { stripCellLabel } from '../DocumentYearStrip';
import { stripCell } from '../yearStripModel';
import { stateWord } from '../YearMonthsStatus';
import { stripGlyphOf, type HeadDue, type HeadPeriod, type RoleLine } from './headModel';
import { monthCellOf } from './monthStatus';
import './docHead.css';

/**
 * ✎ doc-head-a2 (макет A″ `.sync-local/design/doc-head-1216`, людина 16.12: «так, реалізуй A″»): частини шапки документа.
 *
 * Рядок 1 (назва документа й ключ) — `PageHeader` сторінки; справа в ньому — смуга місяців (`MonthStrip`, порталом у місце
 * `strip`). Рядок 2 — «<аркуш> · <Місяць YYYY>» + стан + хто/коли + термін + роль, справа Issues · Discussion · History і дії.
 * Нижче — лише рядки з причиною (попередження з дією, «Waiting for you», результат рішення).
 *
 * ⛔ «Нічого не смикається» (людина 09.12): місяць і чип мають СТАЛУ ширину (`docHead.css`), колір стану — одна палітра
 * (`monthStatus.ts` / `yearStripModel.ts`) зі словом поруч (чип, `aria-label`/`title` смуги), не лише колір (WCAG 1.4.1).
 */

/** Readable minimum of the sheet name (up to 6 characters, never more than the name itself) for `min-width` in `docHead.css` (width derived from data, not from names). */
function sheetMinStyle(sheetName: string | undefined): CSSProperties | undefined {
  if (sheetName === undefined || sheetName.length === 0) return undefined;
  return { '--ecr-sheet-min': `${String(Math.min(sheetName.length, 6))}ch` } as CSSProperties;
}

/** «March 2026» + чип стану місяця (колір = стан, слово стану — текстом). `status === null` — стан ще невідомий. */
export function MonthHead({
  periodKey,
  status,
  sheetName,
}: {
  readonly periodKey: number;
  readonly status: string | null;
  /**
   * ✎ fx-month-state-partly (людина 16.12): назва АКТИВНОГО аркуша (та сама, що на вкладці; копія — назва копії) перед місяцем:
   * чип стану — про цей аркуш за місяць, а не про весь документ. Довга назва — з трикрапкою, повна — у `title`.
   */
  readonly sheetName?: string;
}): JSX.Element {
  const cell = monthCellOf(status);
  const named = sheetName !== undefined && sheetName.length > 0;

  return (
    <>
      <span className="ecr-head-title" data-testid="document-head-title">
        {named && (
          <span className="ecr-head-sheet-wrap" title={sheetName} style={sheetMinStyle(sheetName)}>
            <span className="ecr-head-sheet" data-testid="document-head-sheet" title={sheetName}>
              {sheetName}
            </span>
            <span className="ecr-head-sheet-sep"> · </span>
          </span>
        )}
        <span className="ecr-head-month" data-testid="document-head-month" data-period-key={periodKey} title={periodLabel(periodKey)}>
          {periodLabel(periodKey)}
        </span>
      </span>
      <span className="ecr-head-chip" data-testid="document-head-status" data-cell={cell} data-status={status ?? undefined}>
        <span className="ecr-month-swatch" data-cell={cell} aria-hidden="true" />
        <span className="ecr-head-chip-word">{status === null ? '' : stateWord(status)}</span>
      </span>
    </>
  );
}

export type WaitingKind = 'decide' | 'submit';

/** Стан місяця для смуги: стан аркуша (сервер, `monthColumns`). */
export interface StripMonth {
  readonly periodKey: number;
  readonly status: string;
}

/**
 * Смуга місяців року (вада 1 A′): кожна клітинка — назва «Jan…Dec» + знак стану (✓ ● ↩ ! ↺ 🔒) + колір; вибраний — рамка,
 * жирна підкреслена назва й `aria-pressed`; `aria-label`/`title` — «May 2026 — Submitted». Клік вибирає місяць, над яким
 * діють кнопки (той самий вибір, що доти ▾ біля головної дії).
 */
export function MonthStrip({
  months,
  selected,
  onSelect,
  periods = [],
  reopened = [],
  waiting,
  next = null,
}: {
  readonly months: readonly StripMonth[];
  readonly selected: number | null;
  readonly onSelect: (periodKey: number) => void;
  /** Календар проєкту (стан періоду: Grace → «Late», Closed → замок); порожньо — лише стан аркуша. */
  readonly periods?: readonly HeadPeriod[];
  /** Місяці, відкриті для ЦЬОГО документа (`reopenedPeriods`). */
  readonly reopened?: readonly number[];
  /** Місяці, що чекають ЦЮ людину: `decide` — рішення (погоджувач), `submit` — подати (виконавець). */
  readonly waiting?: ReadonlyMap<number, WaitingKind>;
  /** «Next waiting ›» — наступний такий місяць (одна кнопка поруч зі смугою). */
  readonly next?: number | null;
}): JSX.Element | null {
  if (months.length === 0) return null;
  const year = Math.trunc(months[0]!.periodKey / 100);
  const periodState = new Map(periods.map((period) => [period.periodKey, period.state]));

  return (
    <div className="ecr-month-strip" role="group" aria-label={t('document.strip.label', { year })} data-testid="document-month-strip">
      {months.map((month) => {
        const cell = stripCell(month.status, periodState.get(month.periodKey) ?? null, reopened.includes(month.periodKey));
        // Календаря ще немає (чи місяць поза ним) — стан аркуша словом, а не «Unknown».
        const word = cell === 'unknown' ? stateWord(month.status) : stripCellLabel(cell);
        const wait = waiting?.get(month.periodKey);
        const base = t('document.actionMonth.option', { period: periodLabel(month.periodKey), status: word });
        const label = wait === undefined ? base : `${base} · ${t(wait === 'decide' ? 'document.head.strip.waitDecide' : 'document.head.strip.waitSubmit')}`;
        const glyph = stripGlyphOf(cell);
        return (
          <UnstyledButton
            key={month.periodKey}
            className="ecr-month-strip-btn"
            data-cell={monthCellOf(month.status)}
            data-strip-cell={cell}
            data-action-month={month.periodKey}
            data-month-status={month.status}
            data-waiting={wait}
            aria-pressed={month.periodKey === selected}
            aria-label={label}
            title={label}
            onClick={() => onSelect(month.periodKey)}
          >
            <span className="ecr-month-strip-name">{formatMonthName(month.periodKey % 100).slice(0, 3)}</span>
            {glyph !== '' && (
              <span className="ecr-month-strip-glyph" aria-hidden="true">
                {glyph}
              </span>
            )}
            {wait !== undefined && <span className="ecr-month-strip-wait" aria-hidden="true" />}
          </UnstyledButton>
        );
      })}
      {next !== null && (
        <UnstyledButton
          className="ecr-month-strip-next"
          data-testid="document-head-next-waiting"
          data-next-month={next}
          onClick={() => onSelect(next)}
        >
          {`${t('document.head.nextWaiting')} ›`}
        </UnstyledButton>
      )}
    </div>
  );
}

/** «Due 20 Dec» (≤ 2 дні або прострочено — червоний, жирний, ⏰: не лише колір). */
export function DueText({ due }: { readonly due: HeadDue }): JSX.Element {
  const [y, m, d] = due.day.split('-').map(Number);
  const date = formatDate(new Date(Date.UTC(y ?? 1970, (m ?? 1) - 1, d ?? 1)), { day: 'numeric', month: 'short', timeZone: 'UTC' });
  const text =
    due.daysLeft < 0
      ? t('document.head.overdue', { date })
      : due.urgent
        ? t('document.head.dueSoon', { date, days: due.daysLeft })
        : t('document.head.due', { date });

  return (
    <span className="ecr-head-due" data-testid="document-head-due" data-urgent={due.urgent || undefined} data-due-day={due.day}>
      {due.urgent && <span aria-hidden="true">⏰ </span>}
      {text}
    </span>
  );
}

/** Рядок ролі (вада 7): «You can return this month» / «View only — approved» / «View only — waiting for approver». */
export function RoleText({ role }: { readonly role: RoleLine }): JSX.Element {
  const text =
    role === 'canReturn'
      ? t('document.head.role.canReturn')
      : role === 'viewApproved'
        ? t('document.head.role.viewApproved')
        : t('document.head.role.viewSubmitted');

  return (
    <span className="ecr-head-sig" data-testid="document-head-role" data-role-line={role}>
      {text}
    </span>
  );
}

/** Попередження з дією (вада 3): слово-ступінь (PROBLEM / CHECK) + текст + дія. Рядок є лише тоді, коли є причина. */
export function WarnRow({
  tone,
  text,
  action,
  onAction,
  kind,
  textTestId,
}: {
  readonly tone: 'problem' | 'check';
  /** Тест-ідентифікатор тексту (сталі ідентифікатори наявних підказок, напр. `submit-earlier-period`). */
  readonly textTestId?: string;
  readonly text: string;
  /** Без дії (напр. раніший місяць не можна подати цій людині) — лише текст із тегом. */
  readonly action?: string | undefined;
  readonly onAction?: (() => void) | undefined;
  readonly kind: string;
}): JSX.Element {
  return (
    <div className="ecr-head-warn" data-testid="document-head-warn" data-warn={kind} data-tone={tone}>
      <span className="ecr-head-warn-tag" data-tone={tone}>
        {tone === 'problem' ? t('document.head.tag.problem') : t('document.head.tag.check')}
      </span>
      <span data-testid={textTestId}>{text}</span>
      {action !== undefined && onAction !== undefined && (
        <>
          <span aria-hidden="true">·</span>
          <UnstyledButton className="ecr-head-link" onClick={onAction} data-testid={`document-head-warn-${kind}`}>
            {action}
          </UnstyledButton>
        </>
      )}
    </div>
  );
}

/** Короткий підсумок рішення (вада 4): «Mar 2026 approved. Opened next waiting month: May 2026.» */
export function ResultRow({ children }: { readonly children: ReactNode }): JSX.Element {
  return (
    <div className="ecr-head-result" role="status" data-testid="document-head-result">
      <span aria-hidden="true">✓</span>
      {children}
    </div>
  );
}
