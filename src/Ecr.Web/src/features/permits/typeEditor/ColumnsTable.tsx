import { useLayoutEffect, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { t } from '@/shared/i18n';
import type { PermitTypeColumn, PermitTypeTable } from '../api/types';
import { columnTypeLabel, secondaryTextOf, textOf } from './labels';
import './typeEditor.css';

export interface ColumnsTableProps {
  readonly columns: readonly PermitTypeColumn[];
  /** All tables of the type: for the "Link → table" label. */
  readonly tables: readonly PermitTypeTable[];
  /** Code of the column opened in the inspector. */
  readonly selectedCode: string | null;
  /** Unit by identifier; unknown — `''` (we do not show a number instead of a unit). */
  readonly unitCode: (unitId: number) => string;
  /** Header fields are read-only: a click opens nothing. */
  readonly readOnly?: boolean | undefined;
  readonly onSelect: (columnCode: string) => void;
}

const Mark = ({ on, label }: { on: boolean; label: string }): JSX.Element =>
  on ? (
    <span aria-label={label} role="img">
      ✓
    </span>
  ) : (
    <span aria-hidden="true" />
  );

/**
 * Column table (mockup: `.pm-t.pm-map`): name with the second language, code, type, unit, "required",
 * "part of key", group. A row is a button by keyboard (Enter/Space) and by mouse; the selected one has
 * `aria-selected`.
 */
export function ColumnsTable({ columns, tables, selectedCode, unitCode, readOnly = false, onSelect }: ColumnsTableProps): JSX.Element {
  const onKey = (event: KeyboardEvent<HTMLTableRowElement>, code: string): void => {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      onSelect(code);
    }
  };

  // PA3-U-02: the area scrolls at narrow width - axe `scrollable-region-focusable`. Previously it was focusable
  // only without rows; now under a GENERAL condition: the content is wider than the area (`scrollWidth > clientWidth`, measured
  // on mount, on column change and on resize), regardless of the number of columns. A narrow area has no extra `tabIndex`.
  const wrap = useRef<HTMLDivElement>(null);
  const [scrolls, setScrolls] = useState(false);
  useLayoutEffect(() => {
    const element = wrap.current;
    if (element === null) return undefined;
    const measure = (): void => setScrolls(element.scrollWidth > element.clientWidth);
    measure();
    if (typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    return () => observer.disconnect();
  }, [columns]);
  const focusable = columns.length === 0 || scrolls;

  return (
    <div
      ref={wrap}
      className="pt-table-wrap"
      {...(focusable ? { tabIndex: 0, role: 'region', 'aria-label': t('permits.editor.cols.region') } : {})}
    >
      <table className="pt-table">
        <thead>
          <tr>
            <th scope="col">{t('permits.editor.cols.column')}</th>
            <th scope="col">{t('permits.editor.cols.code')}</th>
            <th scope="col">{t('permits.editor.cols.type')}</th>
            <th scope="col">{t('permits.editor.cols.unit')}</th>
            <th scope="col" className="pt-c">
              {t('permits.editor.cols.required')}
            </th>
            <th scope="col" className="pt-c">
              {t('permits.editor.cols.key')}
            </th>
            <th scope="col">{t('permits.editor.cols.group')}</th>
          </tr>
        </thead>
        <tbody>
          {columns.map((column) => {
            const name = textOf(column.nameL10n) || column.code;
            const second = secondaryTextOf(column.nameL10n, name);
            return (
              <tr
                key={column.code}
                className={readOnly ? undefined : 'pt-row'}
                tabIndex={readOnly ? undefined : 0}
                aria-label={readOnly ? undefined : name}
                aria-selected={readOnly ? undefined : selectedCode === column.code}
                onClick={readOnly ? undefined : () => onSelect(column.code)}
                onKeyDown={readOnly ? undefined : (event) => onKey(event, column.code)}
              >
                <td className="pt-first">
                  <span className="pt-two-line">
                    {name}
                    <small>{second === '' ? '—' : second}</small>
                  </span>
                </td>
                <td className="pt-mono">{column.code}</td>
                <td>{columnTypeLabel(column, tables)}</td>
                <td className="pt-mono">{column.unitId === null ? '' : unitCode(column.unitId)}</td>
                <td className="pt-c">
                  <Mark on={column.required} label={t('permits.editor.cols.required')} />
                </td>
                <td className="pt-c">
                  <Mark on={column.key} label={t('permits.editor.cols.key')} />
                </td>
                <td>{column.group ?? ''}</td>
              </tr>
            );
          })}
          {columns.length === 0 && (
            <tr>
              <td colSpan={7} className="pt-empty">
                {t('permits.editor.cols.empty')}
              </td>
            </tr>
          )}
        </tbody>
      </table>
    </div>
  );
}
