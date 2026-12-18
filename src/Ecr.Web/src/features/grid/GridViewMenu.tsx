import type { JSX } from 'react';
import { ActionIcon, Badge, Button, Group, Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import { FrozenColumnsSelect } from './FrozenColumnsSelect';

/*
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): вміст меню «View ▾» (закріплення колонок, «лише ручні
 * значення», скинути ширини — ✎ AC-5 п.3) — ЛІНИВИЙ модуль: випадне меню малює його лише відкритим.
 */
export interface GridViewMenuProps {
  readonly columnNames: readonly string[];
  readonly frozenOverride: number | undefined;
  readonly onFrozenChange: (override: number | undefined) => void;
  /** ✎ D-461: фільтр ручних значень — лише для таблиць із формулами колонки/комірки (`formulaOverride`). */
  readonly manualFilter: boolean;
  readonly filteringManual: boolean;
  readonly manualOnly: boolean;
  readonly manualCount: number;
  readonly onToggleManual: () => void;
  readonly onStepManual: (step: 1 | -1) => void;
  readonly canResetWidths: boolean;
  readonly onResetWidths: () => void;
}

export default function GridViewMenu({
  columnNames,
  frozenOverride,
  onFrozenChange,
  manualFilter,
  filteringManual,
  manualOnly,
  manualCount,
  onToggleManual,
  onStepManual,
  canResetWidths,
  onResetWidths,
}: GridViewMenuProps): JSX.Element {
  return (
    <Stack gap="xs" align="flex-start">
      <FrozenColumnsSelect columnNames={columnNames} override={frozenOverride} onChange={onFrozenChange} />
      {/* ✎ D-461: фільтр «Лише рядки з ручними значеннями» з лічильником і перехід між ручними комірками. */}
      {manualFilter && (
        <Group gap="xs" wrap="nowrap" data-manual-filter="">
          <Button
            variant={filteringManual ? 'filled' : 'default'}
            aria-pressed={filteringManual}
            disabled={manualCount === 0 && !manualOnly}
            onClick={onToggleManual}
            rightSection={
              <Badge size="sm" variant={filteringManual ? 'white' : 'light'} data-manual-count={manualCount}>
                {t('grid.formulaOverride.manualCount', { count: manualCount })}
              </Badge>
            }
            data-manual-only-toggle=""
          >
            {t('grid.formulaOverride.filterManual')}
          </Button>
          {manualCount > 0 && (
            <>
              <ActionIcon variant="default" aria-label={t('grid.formulaOverride.previousManual')} title={t('grid.formulaOverride.previousManual')} onClick={() => onStepManual(-1)} data-manual-prev="">
                ‹
              </ActionIcon>
              <ActionIcon variant="default" aria-label={t('grid.formulaOverride.nextManual')} title={t('grid.formulaOverride.nextManual')} onClick={() => onStepManual(1)} data-manual-next="">
                ›
              </ActionIcon>
            </>
          )}
        </Group>
      )}
      {canResetWidths && (
        <Button variant="default" onClick={onResetWidths}>
          {t('grid.columnWidths.reset')}
        </Button>
      )}
    </Stack>
  );
}
