import type { JSX } from 'react';
import { t } from '@/shared/i18n';

/*
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`, ✎ D-603 крок 7): рядки легенди — ЛІНИВИЙ модуль, вантажиться
 * лише при відкритті довідки (`CellLegend.tsx`).
 */

/** Рядок легенди: класи справжньої комірки (`cell-states.css`), зразок значення і пояснення словами. */
export interface LegendEntry {
  readonly classes: string;
  readonly sample: string;
  readonly what: string;
}

/*
 * ⚠ Кожен підпис — окремим викликом із ЛІТЕРАЛОМ (сторож каталогу розбирає лише так).
 * ⛔ Класи — ТІ САМІ, що ставить сітка (`DocumentGrid.gridColumns`, `cellStateClass`): зразок малює той самий CSS, тож
 * легенда не розійдеться з комірками. Тест `CellLegend.test.tsx` звіряє: кожен клас стану з `cell-states.css` є тут.
 */
export function legendEntries(): LegendEntry[] {
  return [
    { classes: 'ecr-cell ecr-cell--dirty', sample: '12.5', what: t('grid.legend.dirty') },
    { classes: 'ecr-cell ecr-cell--calculated', sample: '40.2', what: t('grid.legend.calculated') },
    { classes: 'ecr-cell ecr-cell-formula-manual', sample: '38', what: t('grid.legend.manual') },
    // ✎ D-603: значення з PI (замість `ƒ`) і ручне значення замість PI.
    { classes: 'ecr-cell ecr-cell--calculated ecr-cell-pi', sample: '512', what: t('grid.legend.pi') },
    { classes: 'ecr-cell ecr-cell-formula-manual ecr-cell-pi', sample: '500', what: t('grid.legend.piManual') },
    { classes: 'ecr-cell ecr-cell--calculated ecr-cell-calc-error', sample: '#DIV/0', what: t('grid.legend.calcError') },
    { classes: 'ecr-cell ecr-cell--calculated ecr-cell-calc-stale', sample: '40.2', what: t('grid.legend.calcStale') },
    { classes: 'ecr-cell ecr-cell-needs-input ecr-cell-needs-input--block', sample: '', what: t('grid.legend.requiredBlock') },
    { classes: 'ecr-cell ecr-cell-needs-input ecr-cell-needs-input--warn', sample: '', what: t('grid.legend.requiredWarn') },
    { classes: 'ecr-cell ecr-cell-needs-input ecr-cell-needs-input--info', sample: '', what: t('grid.legend.requiredInfo') },
    { classes: 'ecr-cell ecr-cell-save-error', sample: 'abc', what: t('grid.legend.saveError') },
    { classes: 'ecr-cell ecr-cell--rounded', sample: '12.35', what: t('grid.legend.rounded') },
    { classes: 'ecr-cell ecr-cell--orphaned', sample: 'KZ-1', what: t('grid.legend.orphaned') },
    { classes: 'ecr-cell ecr-cell--read-only', sample: '7', what: t('grid.legend.readOnly') },
    { classes: 'ecr-cell ecr-cell-out-of-window', sample: '9', what: t('grid.legend.outOfWindow') },
  ];
}

/** Список легенди (вміст спливної довідки). */
export default function CellLegendList(): JSX.Element {
  const entries = legendEntries();

  return (
    <dl
      className="ecr-legend-list"
      style={{ ['--ecr-required-label' as string]: JSON.stringify(t('grid.needsInput.label')) }}
      data-grid-legend-list=""
    >
      {entries.map((entry) => (
        <div key={entry.classes} className="ecr-legend-row">
          <dt>
            <span className={`ecr-legend-cell ${entry.classes}`} data-legend-sample={entry.classes} aria-hidden="true">
              {entry.sample}
            </span>
          </dt>
          <dd>{entry.what}</dd>
        </div>
      ))}
    </dl>
  );
}
