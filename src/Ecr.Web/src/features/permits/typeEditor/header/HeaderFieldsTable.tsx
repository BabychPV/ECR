import { useLayoutEffect, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { t } from '@/shared/i18n';
import type { PermitTypeColumn } from '../../api/types';
import { dataTypeLabel } from '../labels';
import { fieldName, roleOf, sameCode, type HeaderRoleDef } from './headerRoles';

export interface HeaderFieldsTableProps {
  readonly columns: readonly PermitTypeColumn[];
  readonly roles: readonly HeaderRoleDef[];
  readonly selectedCode: string | null;
  /** The inspector is open and the table is narrow: one tag per row, the rest as "+N" with the full list in the tooltip. */
  readonly compact?: boolean | undefined;
  readonly isNew?: ((code: string) => boolean) | undefined;
  readonly onSelect: (code: string) => void;
  /** A role tag was pressed: the owner opens the strip and moves focus to the selector of that role. */
  readonly onChangeRole: (roleCode: string) => void;
}

/**
 * The header fields: name with the code under it, type, required, part of key, and the role the field is used as.
 * A long name is cut with an ellipsis and the full text is in the tooltip. A row opens the inspector (Enter/Space).
 */
export function HeaderFieldsTable({ columns, roles, selectedCode, compact = false, isNew, onSelect, onChangeRole }: HeaderFieldsTableProps): JSX.Element {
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
  }, [columns.length]);

  const onKey = (event: KeyboardEvent<HTMLTableRowElement>, code: string): void => {
    if (event.target !== event.currentTarget) return;
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      onSelect(code);
    }
  };

  return (
    <div ref={wrap} className="ph-table-wrap" {...(scrolls ? { tabIndex: 0, role: 'region', 'aria-label': t('permits.editor.header.table.region') } : {})}>
      <table className={compact ? 'ph-table ph-compact' : 'ph-table'}>
        <thead>
          <tr>
            <th scope="col">{t('permits.editor.header.table.field')}</th>
            <th scope="col">{t('permits.editor.header.table.type')}</th>
            <th scope="col" className="ph-c">
              {t('permits.editor.header.table.required')}
            </th>
            <th scope="col" className="ph-c">
              {t('permits.editor.header.table.key')}
            </th>
            <th scope="col">{t('permits.editor.header.table.usedAs')}</th>
          </tr>
        </thead>
        <tbody>
          {columns.map((column) => {
            const name = fieldName(column);
            const role = roleOf(roles, column);
            const typeText = dataTypeLabel(column.dataType);
            return (
              <tr
                key={column.code}
                className="ph-row"
                tabIndex={0}
                aria-label={name}
                aria-selected={sameCode(selectedCode, column.code)}
                onClick={() => onSelect(column.code)}
                onKeyDown={(event) => onKey(event, column.code)}
              >
                <td className="ph-name">
                  <span className="ph-cut" title={name}>
                    {name}
                  </span>
                  <small className="ph-cut ph-mono" title={column.code}>
                    {column.code}
                  </small>
                </td>
                <td>
                  <span className="ph-cut" title={typeText}>
                    {typeText}
                  </span>
                </td>
                <td className="ph-c">{column.required && <span role="img" aria-label={t('permits.editor.header.table.required')}>✓</span>}</td>
                <td className="ph-c">{column.key && <span role="img" aria-label={t('permits.editor.header.table.key')}>✓</span>}</td>
                <td>
                  <span className="ph-tags">
                    {role !== undefined && (
                      <button
                        type="button"
                        className="ph-tag ph-tag-role"
                        title={t('permits.editor.header.table.changeRole', { role: role.name })}
                        aria-label={t('permits.editor.header.table.changeRole', { role: role.name })}
                        onClick={(event) => {
                          event.stopPropagation();
                          onChangeRole(role.code);
                        }}
                      >
                        {role.name}
                      </button>
                    )}
                    {column.dataType === 'Bool' &&
                      (compact && role !== undefined ? (
                        <span className="ph-tag ph-more" title={t('permits.editor.header.table.flag')} aria-label={t('permits.editor.header.table.flag')}>
                          +1
                        </span>
                      ) : (
                        <span className="ph-tag">{t('permits.editor.header.table.flag')}</span>
                      ))}
                    {isNew?.(column.code) === true && <span className="ph-tag">{t('permits.editor.header.table.new')}</span>}
                  </span>
                </td>
              </tr>
            );
          })}
          {columns.length === 0 && (
            <tr>
              <td colSpan={5} className="ph-empty">
                {t('permits.editor.header.table.empty')}
              </td>
            </tr>
          )}
        </tbody>
      </table>
    </div>
  );
}
