import { Suspense, type JSX } from 'react';
import { ActionIcon, Button, Group, Popover } from '@mantine/core';
import { t } from '@/shared/i18n';
import { showDone } from '@/shared/ui/notify';
import type { NeedsInputCell } from './needsInput';
import { stepNeedsInput, useNeedsInputSummary } from './needsInputStore';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the popup list is a LAZY module (drawn only when open).
const NeedsInputList = lazyPart(() => import('./NeedsInputList'), InlineNotLoaded);

interface NeedsInputCounterProps {
  readonly cells: readonly NeedsInputCell[];
  readonly tableDefId: number | undefined;
  readonly tableInstanceId: number;
  readonly periodKey: number;
  /** Column name by code (slice header in the interface language). */
  readonly columnHeader: (code: string) => string;
  /** Row label (the template row name or its number). */
  readonly rowLabel: (rowKey: string) => string;
}

/**
 * ✎ DOCUX L2 (§4.4 of the plan): table toolbar: "N required cells empty < >". Counts CELLS (not columns, like the former button
 * "N required column(s) not filled yet"); red when at least one blocks submission, otherwise yellow; < > and F8 / Shift+F8 move
 * to the previous / next across the whole sheet; the list in the popup holds links leading to the cell.
 *
 * ⚠ Color goes together with the word and the count (never alone): the Mantine tone `statusError`/`statusWarning` passed the theme
 * contrast check (`theme.ts`).
 */
export function NeedsInputCounter({
  cells,
  tableDefId,
  tableInstanceId,
  periodKey,
  columnHeader,
  rowLabel,
}: NeedsInputCounterProps): JSX.Element | null {
  const { unmountedTables } = useNeedsInputSummary();
  if (cells.length === 0) return null;

  const blocking = cells.some((cell) => cell.level === 'block');
  const here = { tableInstanceId, periodKey };
  const step = (direction: 1 | -1): void => {
    if (!stepNeedsInput(direction, here)) showDone(t('grid.needsInput.none'));
  };

  return (
    <Group gap="xs" wrap="nowrap" data-needs-input-counter={blocking ? 'block' : 'warn'}>
      <Popover position="bottom-start" withArrow shadow="md" width={480} trapFocus={false}>
        <Popover.Target>
          <Button
            variant="light"
            color={blocking ? 'statusError' : 'statusWarning'}
            data-needs-input-count={cells.length}
            title={t('grid.needsInput.counter', { count: cells.length })}
            // ✎ AC-A12b: Mantine closes the Popover on Escape only when focus is inside the window, and after a click focus is on the button:
            // Escape did nothing. We close with the same button (toggle).
            onKeyDown={(event) => {
              if (event.key === 'Escape' && event.currentTarget.getAttribute('aria-expanded') === 'true') event.currentTarget.click();
            }}
          >
            {t('grid.needsInput.counter', { count: cells.length })}
          </Button>
        </Popover.Target>
        <Popover.Dropdown aria-label={t('grid.needsInput.listLabel')}>
          <Suspense fallback={null}>
            <NeedsInputList
              cells={cells}
              tableDefId={tableDefId}
              tableInstanceId={tableInstanceId}
              columnHeader={columnHeader}
              rowLabel={rowLabel}
              unmountedTables={unmountedTables}
            />
          </Suspense>
        </Popover.Dropdown>
      </Popover>
      <ActionIcon
        variant="default"
        aria-label={t('grid.needsInput.prev')}
        title={t('grid.needsInput.prev')}
        aria-keyshortcuts="Shift+F8"
        onClick={() => step(-1)}
        data-needs-input-prev=""
      >
        ‹
      </ActionIcon>
      <ActionIcon
        variant="default"
        aria-label={t('grid.needsInput.next')}
        title={t('grid.needsInput.next')}
        aria-keyshortcuts="F8"
        onClick={() => step(1)}
        data-needs-input-next=""
      >
        ›
      </ActionIcon>
    </Group>
  );
}
