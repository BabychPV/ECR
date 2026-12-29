import { lazy, Suspense, type JSX } from 'react';
import { Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { GridFormulaBarProps } from './GridFormulaBar';
import { loadTwice } from '@/shared/ui/partFailures';

const load = () => import('./GridFormulaBar');

/** The line as it is while no cell is chosen. */
function EmptyBar(): JSX.Element {
  return (
    <Group gap="xs" wrap="nowrap" role="group" aria-label={t('grid.formulaBarLabel')} data-formula-bar="empty">
      <Text size="xs" c="dimmed">
        {t('grid.formulaBarEmpty')}
      </Text>
    </Group>
  );
}

// ⛔ Grid chunk budget (PSS-20): the line says something only when a cell is chosen, and it is asked for with the grid, before the rows are here.
// It could not be loaded, twice - the line stays empty; the cells themselves show their values as ever.
const Bar = lazy(() =>
  loadTwice(load).then(
    (module) => ({ default: module.GridFormulaBar }),
    () => ({ default: EmptyBar }),
  ),
);

/** The line above the grid with the chosen cell (`GridFormulaBar`); until it is loaded, the same line without a cell. */
export function GridFormulaBar(props: GridFormulaBarProps): JSX.Element {
  return (
    <Suspense fallback={<EmptyBar />}>
      <Bar {...props} />
    </Suspense>
  );
}
