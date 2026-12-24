import type { JSX } from 'react';
import { t } from '@/shared/i18n';
import './gridKeyHintList.css';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`, ✎ D-603 step 7): the legend rows are a LAZY module, loaded
 * only when the help is opened (`CellLegend.tsx`).
 */

/** A legend row: the classes of a real cell (`cell-states.css`), a value sample and an explanation in words. */
export interface LegendEntry {
  readonly classes: string;
  readonly sample: string;
  readonly what: string;
}

/*
 * ⚠ Each label is a separate call with a LITERAL (the catalog guard parses only that way).
 * ⛔ The classes are THE SAME ones the grid sets (`DocumentGrid.gridColumns`, `cellStateClass`): the sample draws the same CSS, so
 * the legend will not diverge from the cells. The `CellLegend.test.tsx` test checks: every state class from `cell-states.css` is here.
 */
export function legendEntries(): LegendEntry[] {
  return [
    { classes: 'ecr-cell ecr-cell--dirty', sample: '12.5', what: t('grid.legend.dirty') },
    { classes: 'ecr-cell ecr-cell--calculated', sample: '40.2', what: t('grid.legend.calculated') },
    { classes: 'ecr-cell ecr-cell-formula-manual', sample: '38', what: t('grid.legend.manual') },
    // ✎ D-603: a value from PI (instead of `ƒ`) and a manual value instead of PI.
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
    { classes: 'ecr-cell ecr-cell--read-only ecr-cell-since-submission', sample: '14.2', what: t('grid.legend.sinceSubmission') },
    { classes: 'ecr-cell ecr-cell-out-of-window', sample: '9', what: t('grid.legend.outOfWindow') },
    { classes: 'ecr-cell ecr-cell--read-only ecr-cell-source-waits', sample: '7', what: t('grid.legend.sourceWaits') },
  ];
}

/** The legend list (the content of the popover help). */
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
