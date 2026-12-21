import type { JSX } from 'react';
import { ActionIcon, Badge, Button, Group, Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import { FrozenColumnsSelect } from './FrozenColumnsSelect';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the content of the "View ▾" menu (column pinning, "manual
 * values only", reset widths — ✎ AC-5 item 3) is a LAZY module: the dropdown draws it only when open.
 */
export interface GridViewMenuProps {
  readonly columnNames: readonly string[];
  readonly frozenOverride: number | undefined;
  readonly onFrozenChange: (override: number | undefined) => void;
  /** ✎ D-461: the manual-values filter — only for tables with column/cell formulas (`formulaOverride`). */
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
      {/* ✎ D-461: the "Only rows with manual values" filter with a counter and navigation between manual cells. */}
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
