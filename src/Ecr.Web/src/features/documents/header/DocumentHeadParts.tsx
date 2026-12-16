import { useEffect, useRef, useState, type JSX } from 'react';
import { Anchor, Text, Tooltip, UnstyledButton } from '@mantine/core';
import { periodLabel } from '@/features/workflow/SheetActions';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { requestIssuesTab } from '../notices/useOpenStatus';
import { stateWord, type MonthStatus } from '../YearMonthsStatus';
import { LegendStates, monthCellOf, type IdleNote, type NextStep, type NextText } from './monthStatus';
import './docHead.css';

/**
 * ✎ doc-header-redesign (макет v5): частини шапки документа — місяць зі станом, смужка 12 місяців, легенда, рядок «Next step».
 *
 * ⛔ «Нічого не смикається» (людина 09.12): місяць і чип мають СТАЛУ ширину (`docHead.css`), рядки — сталу висоту, а колір
 * стану — одна палітра (`monthStatus.ts`) з текстом поруч (чип, `aria-label` смужки, легенда), не лише колір (WCAG 1.4.1).
 */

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
          <>
            <span className="ecr-head-sheet" data-testid="document-head-sheet" title={sheetName}>
              {sheetName}
            </span>
            <span className="ecr-head-sheet-sep"> · </span>
          </>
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

/**
 * Смужка місяців року (Jan…Dec): колір = стан місяця, вибраний — риска знизу і `aria-pressed`. Клік вибирає місяць, над яким
 * діють кнопки поруч (те саме, що доти меню «Month: …»).
 */
export function MonthStrip({
  months,
  selected,
  onSelect,
}: {
  readonly months: readonly MonthStatus[];
  readonly selected: number | null;
  readonly onSelect: (periodKey: number) => void;
}): JSX.Element | null {
  // ✎ fx-dochead-legend-popup: легенда відкривається наведенням, клавіатурним фокусом (:focus-visible) і дотиком; клік мишею, відведення,
  // blur і Esc її закривають (фокус після кліку мишею її не тримає - інакше вона виглядає постійною легендою).
  const [open, setOpen] = useState<number | null>(null);
  const pointerType = useRef<string>('mouse');
  useEffect(() => {
    if (open === null) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.key === 'Escape') setOpen(null);
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [open]);
  if (months.length === 0) return null;
  const year = Math.trunc(months[0]!.periodKey / 100);

  return (
    <div className="ecr-month-strip" role="group" aria-label={t('document.strip.label', { year })} data-testid="document-month-strip">
      {months.map((month) => (
        <Tooltip
          key={month.periodKey}
          label={<StatusLegend active={monthCellOf(month.status)} testId="document-month-legend-popup" />}
          opened={open === month.periodKey}
          position="bottom-start"
          offset={6}
          withinPortal
          classNames={{ tooltip: 'ecr-month-legend-popup' }}
        >
        <UnstyledButton
          className="ecr-month-strip-btn"
          data-cell={monthCellOf(month.status)}
          data-action-month={month.periodKey}
          data-month-status={month.status}
          aria-pressed={month.periodKey === selected}
          aria-label={t('document.actionMonth.option', { period: periodLabel(month.periodKey), status: stateWord(month.status) })}
          onPointerEnter={(event) => {
            pointerType.current = event.pointerType;
            setOpen(month.periodKey);
          }}
          onPointerLeave={(event) => {
            if (event.pointerType !== 'touch') setOpen(null);
          }}
          onFocus={(event) => {
            let keyboard = true;
            try {
              keyboard = event.currentTarget.matches(':focus-visible');
            } catch {
              keyboard = true;
            }
            if (keyboard) setOpen(month.periodKey);
          }}
          onBlur={() => setOpen(null)}
          onKeyDown={(event) => {
            if (event.key === 'Escape') setOpen(null);
          }}
          onClick={() => {
            if (pointerType.current !== 'touch') setOpen(null);
            onSelect(month.periodKey);
          }}
        >
          {formatMonthName(month.periodKey % 100).slice(0, 3)}
        </UnstyledButton>
        </Tooltip>
      ))}
    </div>
  );
}

/** Легенда кольорів: Draft / Submitted / Returned / Approved — та сама палітра, що в чипі й смужці. */
export function StatusLegend({ active, testId = 'document-month-legend' }: { readonly active?: string; readonly testId?: string } = {}): JSX.Element {
  return (
    <div className="ecr-month-legend" role="group" aria-label={t('document.legend.label')} data-testid={testId}>
      {LegendStates.map((state) => (
        <span key={state} className="ecr-month-legend-item" data-legend-state={state} data-active={active === monthCellOf(state) ? 'true' : undefined}>
          <span className="ecr-month-swatch" data-cell={monthCellOf(state)} aria-hidden="true" />
          {stateWord(state)}
        </span>
      ))}
    </div>
  );
}

function nextTitle(kind: NextStep['kind']): string {
  switch (kind) {
    case 'decision':
      return t('document.next.title.decision');
    case 'next':
      return t('document.next.title.next');
    case 'none':
      return t('document.next.title.none');
  }
}

function nextText(text: NextText): string {
  switch (text) {
    case 'noApproval':
      return t('document.next.noApproval');
    case 'decide':
      return t('document.next.decide');
    case 'submit':
      return t('document.next.submit');
    case 'resubmit':
      return t('document.next.resubmit');
    case 'waitApprover':
      return t('document.next.waitApprover');
    case 'approved':
      return t('document.next.approved');
    case 'approvedReopen':
      return t('document.next.approvedReopen');
    case 'waitOwnerReturned':
      return t('document.next.waitOwnerReturned');
    case 'waitOwnerDraft':
      return t('document.next.waitOwnerDraft');
    case 'unknown':
      return t('document.next.unknown');
  }
}

/**
 * Третій рядок шапки СТАЛОЇ висоти: «Your decision» / «Next step» / «Nothing to do» + одне речення + «Open issues» (коли
 * проблеми розрахунку є). Без сірої заливки: сірий — лише стан Draft. `step === null` — дії ще вантажаться (рядок на місці).
 */
export function NextStepLine({ step, issues }: { readonly step: NextStep | null; readonly issues: boolean }): JSX.Element {
  return (
    <div className="ecr-next-step" data-testid="document-next-step" data-next-kind={step?.kind} data-next-text={step?.text}>
      {step === null ? (
        <Text span size="sm" c="dimmed">
          {t('common.loading')}
        </Text>
      ) : (
        <>
          <Text span size="sm" fw={600} className="ecr-next-step-title">
            {nextTitle(step.kind)}
          </Text>
          <Text span size="sm" className="ecr-next-step-text" title={nextText(step.text)}>
            {nextText(step.text)}
          </Text>
          {issues && (
            <Anchor component="button" type="button" size="sm" className="ecr-next-step-issues" onClick={requestIssuesTab} data-testid="document-next-step-issues">
              {t('document.next.openIssues')}
            </Anchor>
          )}
        </>
      )}
    </div>
  );
}

/** Напис у блоці дій, коли дії процесу над місяцем немає («Not submitted yet», «Waiting for the owner» …). */
export function IdleNoteText({ note }: { readonly note: IdleNote }): JSX.Element {
  const text =
    note === 'notSubmitted'
      ? t('document.idle.notSubmitted')
      : note === 'waitingOwner'
        ? t('document.idle.waitingOwner')
        : t('document.idle.waitingApprover');

  return (
    <Text size="sm" className="ecr-idle-note" data-testid="document-idle-note" data-idle-note={note} title={text}>
      {text}
    </Text>
  );
}

/** Підпис факту в другому рядку («Last calculation:», «Changes:»). */
export function FactLabel({ children }: { readonly children: string }): JSX.Element {
  return (
    <Text span size="xs" c="dimmed" className="ecr-fact-label">
      {children}
    </Text>
  );
}
