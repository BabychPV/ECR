import { useId, type JSX } from 'react';
import { ActionIcon, Anchor, Badge, Menu } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatNumber } from '@/shared/format/number';
import { language, t } from '@/shared/i18n';
import type { DataTableColumn } from '@/shared/ui/DataTable';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import type { PermitTypeListItem } from '../api/types';
import { usedInText } from '../list/permitsListModel';
import { hasPublishedVersion } from '../lib/typeStatus';
import { typeEditorPath } from '../shell/permitPaths';
import { categoryLabel, hasDraftChanges, tablesText, typeName, typeSubtitle } from './typesListModel';

/**
 * Type state (mockup: `v3` for published, `Draft changes` for a type with changes). The label is a word, not
 * a colour (`FR-14.18`); neutral tone: colour in the table only for what is wrong.
 */
export function TypeStateBadge({ item }: { readonly item: PermitTypeListItem }): JSX.Element {
  const draft = hasDraftChanges(item);

  return (
    <Badge
      size="sm"
      variant="transparent"
      radius="xs"
      c="dimmed"
      tt="none"
      fw={400}
      miw="fit-content"
      data-type-state={draft ? 'draft' : 'published'}
    >
      {draft ? t('permits.types.state.draft') : t('permits.types.state.published', { version: item.version })}
    </Badge>
  );
}

/**
 * Row action menu (PA-U-02): "Delete type…" leads to the editor with the dialog open (`?dialog=delete-type`),
 * because the confirmation and the DELETE call live there. The server does not delete a published type (`ECR-PRM-4094`):
 * the item is disabled, the reason is in `title`. The click does not open the row.
 */
function RowMenu({ item, onDelete }: { readonly item: PermitTypeListItem; readonly onDelete: (item: PermitTypeListItem) => void }): JSX.Element {
  const blocked = hasPublishedVersion(item);
  const reasonId = useId();

  return (
    <Menu position="bottom-end" withinPortal>
      <Menu.Target>
        <ActionIcon
          variant="subtle"
          color="gray"
          aria-label={`${t('permits.editor.actions.more')}: ${typeName(item, language())}`}
          data-type-menu={item.code}
          onClick={(event) => {
            event.stopPropagation();
          }}
        >
          <span aria-hidden="true">⋯</span>
        </ActionIcon>
      </Menu.Target>
      {/* The menu is in a portal, but React events go up the tree to the row: a click on the menu does not open the row. */}
      <Menu.Dropdown onClick={(event) => event.stopPropagation()}>
        {/* PA2-U-04: native `disabled` removes the item from the keyboard, and the reason was only in `title`. Here the item is reachable
            (`aria-disabled`, click does nothing), the reason is visible to the screen reader via `aria-describedby`. */}
        <Menu.Item
          data-type-action="delete"
          color="statusError"
          title={blocked ? t('permits.editor.dialogs.deleteType.published') : undefined}
          {...(blocked
            ? { 'aria-disabled': true, 'aria-describedby': reasonId, style: { opacity: 0.6, cursor: 'not-allowed' } }
            : {})}
          onClick={(event) => {
            event.stopPropagation();
            if (!blocked) onDelete(item);
          }}
        >
          {t('permits.editor.actions.deleteType')}
          {blocked && (
            <span id={reasonId} style={{ position: 'absolute', width: 1, height: 1, overflow: 'hidden', clip: 'rect(0 0 0 0)' }}>
              {t('permits.editor.dialogs.deleteType.published')}
            </span>
          )}
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  );
}

function typeUsedIn(item: PermitTypeListItem): string | null {
  const count = usedInText(item);

  return count === null ? null : t('permits.usage.typeListUsedIn', { count });
}

/**
 * Type list columns (mockup `screens-permits.js`, seven not exceeded): Type · Category · Tables ·
 * Permits · Updated · State, plus an actions column when there is the right to edit types (`onDelete`). The type name is
 * a link to the editor, so the row is keyboard-reachable; a click on the rest of the row leads to the same place (`onRowClick`).
 */
export function typeColumns(
  onDelete?: (item: PermitTypeListItem) => void,
): readonly DataTableColumn<PermitTypeListItem>[] {
  const lang = language();

  const columns: DataTableColumn<PermitTypeListItem>[] = [
    {
      key: 'name',
      label: t('permits.types.col.type'),
      minWidth: 220,
      sortValue: (item) => typeName(item, lang).toLocaleLowerCase(),
      render: (item) => (
        <TwoLine
          primary={
            <Anchor
              component={Link}
              to={typeEditorPath(item.code)}
              size="sm"
              data-type-open={item.code}
              onClick={(event) => {
                // The navigation is done by the link itself; without this the row click would fire too.
                event.stopPropagation();
              }}
            >
              {typeName(item, lang)}
            </Anchor>
          }
          secondary={typeSubtitle(item, lang)}
        />
      ),
    },
    {
      key: 'category',
      label: t('permits.types.col.category'),
      render: (item) => categoryLabel(item.category),
      sortValue: (item) => item.category,
    },
    {
      key: 'tables',
      label: t('permits.types.col.tables'),
      minWidth: 240,
      sortValue: (item) => item.tables.length,
      render: (item) => tablesText(item, lang),
    },
    {
      key: 'permits',
      label: t('permits.types.col.permits'),
      title: t('usage.closedNotCounted'),
      num: true,
      sortValue: (item) => item.permitCount,
      // PERMIT-USAGE: in how many documents the type's permits are chosen — as a second line, not an eighth column (`L5`, ≤ 7);
      // nowhere is 0, as in the permit list (F412); a number that has not come has no line.
      render: (item) => (
        <TwoLine
          primary={formatNumber(item.permitCount)}
          secondary={typeUsedIn(item)}
        />
      ),
    },
    {
      key: 'updated',
      label: t('permits.types.col.updated'),
      sortValue: (item) => item.updatedAt,
      render: (item) => (
        <TwoLine primary={<Timestamp value={item.updatedAt} dateOnly />} secondary={item.updatedByDisplayName} />
      ),
    },
    {
      key: 'state',
      label: t('permits.types.col.state'),
      sortValue: (item) => (hasDraftChanges(item) ? 0 : item.version),
      render: (item) => <TypeStateBadge item={item} />,
    },
  ];

  if (onDelete !== undefined) {
    columns.push({
      key: 'actions',
      label: t('permits.list.col.actions'),
      sortable: false,
      render: (item) => <RowMenu item={item} onDelete={onDelete} />,
    });
  }

  return columns;
}
