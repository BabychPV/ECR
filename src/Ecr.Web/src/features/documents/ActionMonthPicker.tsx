import type { JSX } from 'react';
import { Button, Menu } from '@mantine/core';
import { periodLabel } from '@/features/workflow/SheetActions';
import { t } from '@/shared/i18n';
import { stateWord, type MonthStatus } from './YearMonthsStatus';

/** «March 2026 — Submitted»: місяць і його стан СЛОВОМ (не лише кольором, WCAG 1.4.1). */
export function monthOptionText(month: MonthStatus): string {
  return t('document.actionMonth.option', { period: periodLabel(month.periodKey), status: stateWord(month.status) });
}

/**
 * ✎ P-1204-ACTION-BAR-A: перший елемент панелі дій річного документа — місяць, над яким діють кнопки поруч.
 * Кожен пункт показує стан місяця текстом; дії (Submit / Approve / Reject / Return for edits) малюються лише для
 * вибраного місяця й без його назви.
 *
 * ⛔ Не `lazy()`: той самий сенс, що в `DecisionPeriodPicker` — пізній зсув рядка дій губить клік по «More».
 */
export function ActionMonthPicker({
  months,
  selected,
  onSelect,
}: {
  readonly months: readonly MonthStatus[];
  readonly selected: number;
  readonly onSelect: (periodKey: number) => void;
}): JSX.Element | null {
  const current = months.find((month) => month.periodKey === selected);
  if (current === undefined) return null;

  return (
    <Menu shadow="md" position="bottom-start" withinPortal>
      <Menu.Target>
        <Button
          variant="default"
          rightSection={<span aria-hidden="true">▾</span>}
          data-testid="document-month-picker"
          data-period-key={selected}
          style={{ flexShrink: 0 }}
        >
          {`${t('document.actionMonth.label')}: ${monthOptionText(current)}`}
        </Button>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>{t('document.actionMonth.choose')}</Menu.Label>
        {months.map((month) => (
          <Menu.Item
            key={month.periodKey}
            data-action-month={month.periodKey}
            data-month-status={month.status}
            onClick={() => onSelect(month.periodKey)}
            aria-current={month.periodKey === selected ? 'true' : undefined}
            rightSection={month.periodKey === selected ? <span aria-hidden="true">✓</span> : null}
          >
            {monthOptionText(month)}
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  );
}
