import { useMemo, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { Progress } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import {
  countText,
  filterTableTree,
  sheetProgress,
  tableNumber,
  type TableFillState,
  type TableTreeItem,
} from './tableTreeModel';
import './tableNavigator.css';

export interface TableNavigatorProps {
  /** `id` of the panel — the toggle refers to it (`aria-controls`). */
  readonly id: string;
  /** All sheet tables with states, in template order. */
  readonly items: readonly TableTreeItem[];
  readonly selectedTableInstanceId: number | undefined;
  /** The person picked a table (click, Enter, space). */
  readonly onSelect: (tableInstanceId: number) => void;
  readonly hidden?: boolean;
  /** The "‹ Hide" button in the panel header (✎ ui-sheet-focus): without it the toggle was only an icon in the table row. */
  readonly onCollapse?: () => void;
  /** AN-69: how many rows of the table (by code) the calculation did not cover with any rule; no entry - no mark. */
  readonly issueCounts?: ReadonlyMap<string, number>;
}

/** Table name in the interface language; without a translation — the code. */
export function tableName(table: DocumentTableDto): string {
  return localized(table.tableNameL10n) || table.tableCode;
}

/**
 * Sheet table tree (`UI-22`, mockup `docs/design/hybrid/screen-document.js`, `renderTree`).
 *
 * ⚠ The tree is FLAT: groups like "1 Stationary combustion → 1.1 …" are absent from `DocumentTableDto` (D15-06),
 * so a row is a table: state dot, number, name, error counter.
 *
 * ⛔ The keyboard follows the WAI-ARIA "tree view" pattern: in Tab order the tree is ONE stop (a roving
 * `tabIndex`), arrows/Home/End move between rows, Enter/space select. Otherwise 91 rows would become
 * 91 stops between the document header and the grid — and the keyboard walk (`e2e/keyboardPath.spec.ts`)
 * would turn into 91 Tab presses.
 *
 * ⚠ State is not conveyed by color alone: each row has the state text in `aria-label` and in `title`.
 */
export function TableNavigator({
  id,
  items,
  selectedTableInstanceId,
  onSelect,
  hidden = false,
  onCollapse,
  issueCounts,
}: TableNavigatorProps): JSX.Element {
  const [query, setQuery] = useState('');
  const [errorsOnly, setErrorsOnly] = useState(false);
  // The row that holds the Tab stop when the person moved with arrows (has not selected yet).
  const [activeId, setActiveId] = useState<number | null>(null);
  const tree = useRef<HTMLDivElement>(null);

  const allTables = useMemo(() => items.map((item) => item.table), [items]);
  const shown = useMemo(
    () => filterTableTree(items, { query, errorsOnly }, tableName, issueCounts),
    [items, query, errorsOnly, issueCounts],
  );
  const progress = useMemo(() => sheetProgress(items), [items]);
  const anyStatus = items.some((item) => item.state !== 'unknown');
  // ⚠ `null` — no counters (not checked / the role does not see them): no findings row.
  const issues =
    progress.errors === null && progress.warnings === null ? null : (progress.errors ?? 0) + (progress.warnings ?? 0);

  // ⚠ Tab stop: the row the person reached with arrows, otherwise the selected table, otherwise the first
  // shown. A selected one cut off by the filter does not hold the stop — otherwise Tab would lead nowhere.
  const tabStop =
    shown.find((item) => item.table.tableInstanceId === activeId)?.table.tableInstanceId ??
    shown.find((item) => item.table.tableInstanceId === selectedTableInstanceId)?.table.tableInstanceId ??
    shown[0]?.table.tableInstanceId;

  const focusItem = (tableInstanceId: number): void => {
    setActiveId(tableInstanceId);
    tree.current?.querySelector<HTMLElement>(`[data-tree-table="${String(tableInstanceId)}"]`)?.focus();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>, index: number): void => {
    const move = (to: number): void => {
      const target = shown[Math.max(0, Math.min(shown.length - 1, to))];
      if (target === undefined) return;
      event.preventDefault();
      focusItem(target.table.tableInstanceId);
    };

    switch (event.key) {
      case 'ArrowDown':
        move(index + 1);
        break;
      case 'ArrowUp':
        move(index - 1);
        break;
      case 'Home':
        move(0);
        break;
      case 'End':
        move(shown.length - 1);
        break;
      case 'Enter':
      case ' ': {
        const item = shown[index];
        if (item === undefined) return;
        event.preventDefault();
        onSelect(item.table.tableInstanceId);
        break;
      }
      default:
        break;
    }
  };

  const clearFilter = (): void => {
    setQuery('');
    setErrorsOnly(false);
  };

  return (
    <nav id={id} className="ecr-tnav" aria-label={t('grid.tree.label')} hidden={hidden} data-testid="table-navigator">
      {onCollapse !== undefined && (
        <div className="ecr-tnav-head">
          <span className="ecr-tnav-head-title">{t('grid.tree.label')}</span>
          <button
            type="button"
            className="ecr-tnav-hide"
            data-testid="table-navigator-hide"
            aria-expanded={!hidden}
            aria-controls={id}
            onClick={onCollapse}
          >
            <Icon path="M15 6l-6 6 6 6" size={14} />
            {t('grid.tree.hide')}
          </button>
        </div>
      )}
      <div className="ecr-tnav-progress">
        {/* ⛔ While there is no status, there is no bar or fraction: "0 of 91" about the unknown is false (`A7-28`). */}
        {anyStatus && progress.total > 0 && (
          <>
            <Progress
              size={4}
              radius="xl"
              value={(progress.filled / progress.total) * 100}
              aria-label={t('grid.tree.tablesFilledSheet', { filled: progress.filled, total: progress.total })}
            />
            {/* ✎ fx-sheet-header-ui (person, live b89): the line wraps instead of overflowing the panel onto the grid toolbar; "· Issues: N" — as one piece. */}
            <div className="ecr-tnav-progress-line" data-testid="table-navigator-progress">
              <span>{t('grid.tree.tablesFilledSheet', { filled: progress.filled, total: progress.total })}</span>
              {issues !== null && issues > 0 && (
                <span className={(progress.errors ?? 0) > 0 ? 'ecr-tnav-bad' : 'ecr-tnav-warn'}>
                  <span aria-hidden="true">· </span>
                  {t('grid.tree.issues', { count: issues })}
                </span>
              )}
            </div>
          </>
        )}
      </div>

      <div className="ecr-tnav-tools">
        <div className="ecr-tnav-search">
          <Icon path="M11 18a7 7 0 1 0 0-14 7 7 0 0 0 0 14zM20 20l-4-4" size={14} />
          <input
            type="search"
            value={query}
            placeholder={t('grid.tree.filter')}
            aria-label={t('grid.tree.filter')}
            onChange={(event) => {
              setQuery(event.currentTarget.value);
              setActiveId(null);
            }}
          />
        </div>
        <button
          type="button"
          className="ecr-icon-btn"
          aria-pressed={errorsOnly}
          aria-label={t('grid.tree.errorsOnly')}
          title={t('grid.tree.errorsOnly')}
          onClick={() => {
            setErrorsOnly((value) => !value);
            setActiveId(null);
          }}
        >
          <Icon path="M12 4l9 16H3zM12 10v4M12 17v.5" />
        </button>
      </div>

      {shown.length === 0 ? (
        <div className="ecr-tnav-empty" data-testid="table-navigator-empty">
          <span>{t('grid.tree.nothingFound')}</span>
          <button type="button" onClick={clearFilter}>
            {t('grid.tree.clearFilter')}
          </button>
        </div>
      ) : (
        <div ref={tree} className="ecr-tnav-tree" role="tree" aria-label={t('grid.tree.label')}>
          {shown.map((item, index) => {
            const tableId = item.table.tableInstanceId;
            const name = tableName(item.table);
            const state = stateText(item);
            const selected = tableId === selectedTableInstanceId;
            const number = tableNumber(item.table, allTables);
            // AN-69: rows without a methodology rule - separate from validation errors; in the tree row name too.
            const noRule = issueCounts?.get(item.table.tableCode) ?? 0;
            const noRuleText = noRule > 0 ? t('calculationIssues.badgeLabel', { count: noRule }) : null;

            return (
              <div
                key={tableId}
                role="treeitem"
                aria-level={1}
                aria-selected={selected}
                aria-label={`${String(number)} ${name}, ${state}${noRuleText === null ? '' : `, ${noRuleText}`}`}
                title={`${String(number)} ${name} · ${item.table.tableCode} — ${state}${noRuleText === null ? '' : ` — ${noRuleText}`}`}
                tabIndex={tableId === tabStop ? 0 : -1}
                className="ecr-tnav-item"
                data-tree-table={tableId}
                data-state={item.state}
                // ✎ integ-sheet-open-table AC-0: whether the table has entered data (the dot and the state text say the same).
                data-has-data={item.filledCells === null ? undefined : item.filledCells > 0 ? 'true' : 'false'}
                onClick={() => {
                  setActiveId(tableId);
                  onSelect(tableId);
                }}
                onKeyDown={(event) => {
                  onKeyDown(event, index);
                }}
              >
                <i className="ecr-dot" data-state={item.state} aria-hidden="true" />
                <span className="ecr-tnav-no" aria-hidden="true">
                  {number}
                </span>
                <span className="ecr-tnav-name" aria-hidden="true">
                  {name}
                </span>
                {/* Mockup: the row has only the error count; warnings are in the state text. */}
                {noRule > 0 && (
                  <span className="ecr-tnav-norule" aria-hidden="true" title={noRuleText ?? undefined} data-testid="table-no-rule-badge">
                    {noRule}
                  </span>
                )}
                {item.errors !== null && item.errors > 0 && (
                  <span className="ecr-tnav-count" aria-hidden="true">
                    {item.errors}
                  </span>
                )}
              </div>
            );
          })}
        </div>
      )}
    </nav>
  );
}

/** Table state in words — for the reader and hint; color only duplicates it. */
export function stateText(item: TableTreeItem): string {
  const words: Record<TableFillState, () => string> = {
    unknown: () => t('grid.tree.state.unknown'),
    none: () => t('grid.tree.state.none'),
    empty: () => t('grid.tree.state.empty'),
    partial: () =>
      t('grid.tree.state.partial', { filled: item.filledCells ?? 0, total: item.inputCells ?? 0 }),
    filled: () => t('grid.tree.state.filled'),
    error: () => t('grid.tree.state.error', { count: item.errors ?? 0 }),
  };

  const base = words[item.state]();
  if (item.state === 'error') return base;

  // ⛔ An unknown counter is "—", not "0" (a role with narrowed access or the document was not checked).
  if (item.state !== 'unknown' && item.errors === null) {
    return `${base}, ${t('grid.tree.state.error', { count: countText(null) })}`;
  }

  return item.warnings !== null && item.warnings > 0
    ? `${base}, ${t('grid.tree.warnings', { count: item.warnings })}`
    : base;
}

/** Outline icon — the mockup set (`kit.js`, `I`), no icon library in the chunk. */
export function Icon({ path, size = 16 }: { readonly path: string; readonly size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={path} />
    </svg>
  );
}
