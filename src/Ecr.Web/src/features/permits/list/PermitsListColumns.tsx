import type { JSX } from 'react';
import { ActionIcon, Anchor, Menu } from '@mantine/core';
import { Link } from 'react-router-dom';
import { language, t } from '@/shared/i18n';
import { formatDate } from '@/shared/format';
import type { DataTableColumn } from '@/shared/ui/DataTable';
import { TwoLine } from '@/shared/ui/TwoLine';
import type { PermitListItem } from '../api/types';
import { permitSheetBindingsEnabled } from '../permitFeatures';
import { PermitStateBadge } from '../ui/PermitStateBadge';
import {
  actionLabel,
  actionsFor,
  isEndingSoon,
  permitHref,
  permitTypeName,
  readByText,
  rowsText,
  usedInText,
  type PermitAction,
} from './permitsListModel';

/** Label under the validity range: «Ends in 40 days» or «Ended early 01.06.2026». */
function validitySecondary(item: PermitListItem): string | null {
  if (isEndingSoon(item) && item.endsInDays !== null) return t('permits.list.endsIn', { days: item.endsInDays });
  if (item.actualEnd !== null && item.actualEnd !== item.validTo) {
    return t('permits.list.endedEarly', { date: formatDate(item.actualEnd) });
  }

  return null;
}

function validityText(item: PermitListItem): string {
  if (item.validFrom === null || item.validTo === null) return '';

  return `${formatDate(item.validFrom)} - ${formatDate(item.validTo)}`;
}

/** Row action menu: only those the server allows for the state; a click does not open the row. */
function RowMenu({
  item,
  onAction,
}: {
  readonly item: PermitListItem;
  readonly onAction: (item: PermitListItem, action: PermitAction) => void;
}): JSX.Element | null {
  const actions = actionsFor(item.status);
  if (actions.length === 0) return null;

  return (
    <Menu position="bottom-end" withinPortal>
      <Menu.Target>
        <ActionIcon
          variant="subtle"
          color="gray"
          aria-label={t('permits.list.rowMenu', { number: item.number })}
          data-permit-menu={item.id}
          onClick={(event) => {
            event.stopPropagation();
          }}
        >
          <span aria-hidden="true">⋯</span>
        </ActionIcon>
      </Menu.Target>
      <Menu.Dropdown>
        {actions.map((action) => (
          <Menu.Item
            key={action}
            data-permit-action={action}
            {...(action === 'delete' || action === 'end' ? { color: 'statusError' } : {})}
            onClick={(event) => {
              event.stopPropagation();
              onAction(item, action);
            }}
          >
            {actionLabel(action)}
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  );
}

/**
 * Permit list columns (mockup `screens-permits.js` §1, at most seven — `L5`): Permit · Type · Validity ·
 * Rows · Read by · State, plus an actions column. The number is a link to the permit page (by keyboard), a click on the rest of the
 * row leads there too (`onRowClick` of the page).
 *
 * `onAction === undefined` (no right to write) — no actions column at all: hidden, not disabled.
 */
export function permitColumns(
  onAction?: (item: PermitListItem, action: PermitAction) => void,
): readonly DataTableColumn<PermitListItem>[] {
  const lang = language();
  const columns: DataTableColumn<PermitListItem>[] = [
    {
      key: 'number',
      label: t('permits.list.col.permit'),
      minWidth: 200,
      sortValue: (item) => item.number.toLocaleLowerCase(),
      render: (item) => (
        <TwoLine
          primary={
            <Anchor
              component={Link}
              to={permitHref(item.id)}
              size="sm"
              data-permit-open={item.id}
              onClick={(event) => {
                // The navigation is done by the link itself; without this the row click would fire as well.
                event.stopPropagation();
              }}
            >
              {item.number}
            </Anchor>
          }
          secondary={item.location}
        />
      ),
    },
    {
      key: 'type',
      label: t('permits.list.col.type'),
      minWidth: 180,
      sortValue: (item) => permitTypeName(item, lang).toLocaleLowerCase(),
      render: (item) => <TwoLine primary={permitTypeName(item, lang)} secondary={item.typeCode} />,
    },
    {
      key: 'validity',
      label: t('permits.list.col.validity'),
      minWidth: 200,
      sortValue: (item) => item.validFrom,
      render: (item) => <TwoLine primary={validityText(item)} secondary={validitySecondary(item)} />,
    },
    {
      key: 'rows',
      label: t('permits.list.col.rows'),
      num: true,
      sortValue: (item) => item.rowCount,
      render: (item) => <span style={{ whiteSpace: 'nowrap' }}>{rowsText(item)}</span>,
    },
    // PERMIT-USAGE: «Read by» (sheets with a binding) is hidden together with bindings; in its place — in how many documents
    // the permit is chosen as a value (`usedInDocumentCount`). Columns remain ≤ 7 (`L5`).
    permitSheetBindingsEnabled()
      ? {
          key: 'readBy',
          label: t('permits.list.col.readBy'),
          sortValue: (item) => item.boundSheetCount,
          render: (item) => readByText(item),
        }
      : {
          key: 'usedIn',
          label: t('permits.usage.listColumn'),
          title: `${t('permits.usage.listColumnHint')}. ${t('usage.closedNotCounted')}`,
          num: true,
          sortValue: (item) => item.usedInDocumentCount,
          render: (item) => usedInText(item),
        },
    {
      key: 'state',
      label: t('permits.list.col.state'),
      sortValue: (item) => item.status,
      render: (item) => <PermitStateBadge state={item.status} />,
    },
  ];

  if (onAction !== undefined) {
    columns.push({
      key: 'actions',
      label: t('permits.list.col.actions'),
      sortable: false,
      render: (item) => <RowMenu item={item} onAction={onAction} />,
    });
  }

  return columns;
}
