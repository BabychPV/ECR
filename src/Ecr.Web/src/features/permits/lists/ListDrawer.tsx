import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Group, List, Stack, Text, TextInput } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { language, t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showDone, showWarning } from '@/shared/ui/notify';
import { EcrApiError } from '@/api/client';
import { textOf } from '../typeEditor/labels';
import { typeEditorPath } from '../shell/permitPaths';
import { showListChangeError } from './listErrors';
import { listsKeys } from './listsKeys';
import type { PermitListChange, PermitListDetail, PermitListValue } from './listsApi';
import { keptIn, kindLabel, usedCountText, valueLabels, type ListRow, type ListUse } from './listsModel';
import { useChangeListItems, useListDetail } from './useLists';
import './lists.css';

/** How many values the read-only drawer shows; the rest — "N more" and the reference. */
export const DrawerValueLimit = 12;

/** How many values the drawer shows where they can be edited: without a limit a value added at the end would not be visible. */
export const DrawerEditLimit = 200;

/** `404 ECR-REG-0404`: the entry (list value) from the request no longer exists (`RegistryAccess.EntryNotFound`). */
const EntryGoneCode = 'ECR-REG-0404';

function usedText(use: ListUse): string {
  return t('permits.lists.drawer.usedColumn', { type: use.typeName, table: use.tableName, column: use.columnName });
}

function UsedItem({ use }: { readonly use: ListUse }): JSX.Element {
  return <List.Item>{usedText(use)}</List.Item>;
}

interface ValuesProps {
  readonly row: ListRow;
  readonly detail: PermitListDetail;
}

/** List values: reading, and with the right — add, rename, remove (each action is a separate `PUT …/items` request). */
function ValueList({ row, detail }: ValuesProps): JSX.Element {
  const client = useQueryClient();
  const change = useChangeListItems(row.id);
  const saving = usePendingLoading(change.isPending);
  const [editing, setEditing] = useState<number | null>(null);
  const [text, setText] = useState('');
  const [fresh, setFresh] = useState('');
  const limit = row.editable ? DrawerEditLimit : DrawerValueLimit;
  const shown = detail.items.slice(0, limit);
  const root = useRef<HTMLDivElement>(null);
  // PA4-U-01: where to return focus after an action (an element the action removed would leave it on BODY); key - data-focus-key.
  const pendingFocus = useRef<string | null>(null);

  useEffect(() => {
    if (pendingFocus.current === null) return;
    const target = root.current?.querySelector<HTMLElement>(`[data-focus-key="${pendingFocus.current}"]`);
    if (target === null || target === undefined) return;
    pendingFocus.current = null;
    target.focus({ preventScroll: true });
  });

  function apply(changes: readonly PermitListChange[], done: string, after: () => void, value = ''): void {
    if (change.isPending) return;
    change.mutate(changes, {
      onSuccess: () => {
        showDone(done);
        after();
      },
      // PUI-4: the value was already removed elsewhere (a second tab, a stale screen) - a human explanation, not "Registry entry 30 was
      // not found.", and a re-read of the list so that no ghost row remains.
      onError: (error) => {
        if (!(error instanceof EcrApiError) || error.problem.errorCode !== EntryGoneCode) {
          showListChangeError(error, row.name, value);

          return;
        }
        showWarning(t('permits.lists.drawer.gone'));
        pendingFocus.current = 'add';
        setEditing(null);
        void client.invalidateQueries({ queryKey: listsKeys.detail(row.id) });
        void client.invalidateQueries({ queryKey: listsKeys.index });
      },
    });
  }

  function add(): void {
    if (fresh.trim() === '') return;
    apply(
      [{ action: 'Add', id: null, displayL10n: valueLabels(fresh, undefined, language()) }],
      t('permits.lists.drawer.added'),
      () => {
        pendingFocus.current = 'add';
        setFresh('');
      },
      fresh,
    );
  }

  function rename(item: PermitListValue): void {
    if (text.trim() === '') return;
    apply(
      [{ action: 'Update', id: item.id, displayL10n: valueLabels(text, item.displayL10n, language()) }],
      t('permits.lists.drawer.renamed'),
      () => {
        pendingFocus.current = `rename:${String(item.id)}`;
        setEditing(null);
      },
      text,
    );
  }

  function remove(item: PermitListValue): void {
    const at = shown.findIndex((candidate) => candidate.id === item.id);
    const next = shown[at + 1] ?? shown[at - 1];
    apply([{ action: 'Remove', id: item.id, displayL10n: null }], t('permits.lists.drawer.removed'), () => {
      pendingFocus.current = next === undefined ? 'add' : `rename:${String(next.id)}`;
      setEditing(null);
    });
  }

  return (
    <Stack gap="xs" data-list-values="" ref={root}>
      {shown.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('permits.lists.drawer.noValues')}
        </Text>
      ) : (
        <Stack component="ul" gap="xs" aria-label={t('permits.lists.drawer.values')} className="pl-values">
          {shown.map((item) => {
            const label = textOf(item.displayL10n) || item.code;

            return editing === item.id ? (
              <li key={item.id}>
                <form
                  onSubmit={(event) => {
                    event.preventDefault();
                    rename(item);
                  }}
                >
                  <Group align="flex-end" gap="xs" wrap="nowrap">
                    <TextInput
                      label={t('permits.lists.drawer.edit.label')}
                      value={text}
                      maxLength={256}
                      onChange={(event) => setText(event.currentTarget.value)}
                      style={{ flex: 1 }}
                      data-list-edit=""
                      data-focus-key="edit"
                      styles={{ root: { minWidth: 0 } }}
                    />
                    <Button type="submit" loading={saving} disabled={text.trim() === ''}>
                      {t('permits.lists.drawer.edit.save')}
                    </Button>
                    <Button
                      variant="default"
                      onClick={() => {
                        pendingFocus.current = `rename:${String(item.id)}`;
                        setEditing(null);
                      }}
                    >
                      {t('permits.lists.drawer.edit.cancel')}
                    </Button>
                  </Group>
                </form>
              </li>
            ) : (
              <li key={item.id}>
                <Group justify="space-between" gap="xs" wrap="nowrap">
                  {/* PA4-U-03: a value without spaces (code, URL) wraps instead of pushing Rename/Remove past the drawer edge. */}
                  <Text size="sm" className="pl-value-text">
                    {label}
                  </Text>
                  {row.editable && (
                    <Group gap="xs" wrap="nowrap" className="pl-value-actions">
                      <Button
                        variant="subtle"
                        size="xs"
                        data-focus-key={`rename:${String(item.id)}`}
                        aria-label={t('permits.lists.drawer.renameAria', { value: label })}
                        onClick={() => {
                          pendingFocus.current = 'edit';
                          setEditing(item.id);
                          setText(label);
                        }}
                      >
                        {t('permits.lists.drawer.rename')}
                      </Button>
                      <Button
                        variant="subtle"
                        color="statusError"
                        size="xs"
                        aria-label={t('permits.lists.drawer.removeAria', { value: label })}
                        disabled={change.isPending}
                        onClick={() => remove(item)}
                      >
                        {t('permits.lists.drawer.remove')}
                      </Button>
                    </Group>
                  )}
                </Group>
              </li>
            );
          })}
        </Stack>
      )}
      {detail.items.length > shown.length && (
        <Text size="sm" c="dimmed">
          {t('permits.lists.drawer.more', { count: detail.items.length - shown.length })}
        </Text>
      )}
      {row.editable && (
        <form
          onSubmit={(event) => {
            event.preventDefault();
            add();
          }}
        >
          <Group align="flex-end" gap="xs" wrap="nowrap">
            <TextInput
              label={t('permits.lists.drawer.add.label')}
              value={fresh}
              maxLength={256}
              onChange={(event) => setFresh(event.currentTarget.value)}
              style={{ flex: 1 }}
              data-list-add=""
              data-focus-key="add"
              styles={{ root: { minWidth: 0 } }}
            />
            <Button type="submit" variant="default" loading={saving} disabled={fresh.trim() === ''}>
              {t('permits.lists.drawer.add.submit')}
            </Button>
          </Group>
        </form>
      )}
      {row.editable && row.kind === 'shared' && (
        <Text size="sm" c="dimmed" data-list-in-use-note="">
          {t('permits.lists.editable')}
        </Text>
      )}
    </Stack>
  );
}

function Values({ row }: { readonly row: ListRow }): JSX.Element {
  const detail = useListDetail(row.id);

  return (
    <AsyncBoundary<PermitListDetail>
      isPending={detail.isPending}
      error={detail.error}
      data={detail.data}
      onRetry={() => void detail.refetch()}
    >
      {(loaded) => <ValueList row={row} detail={loaded} />}
    </AsyncBoundary>
  );
}

function note(row: ListRow): string {
  if (row.kind === 'shared') return t('permits.lists.drawer.note.shared');
  if (row.kind === 'type') {
    return row.editable
      ? t('permits.lists.drawer.note.typeEditable', { owner: row.owner })
      : t('permits.lists.drawer.note.type', { owner: row.owner });
  }

  return t('permits.lists.drawer.note.permit');
}

/**
 * List drawer (mockup `screens-permits.js`, Lists screen). Values are read from `GET /permit-lists/{key}`; with the right
 * (`row.editable` — a server decision) they are added, renamed and removed right here (PM-08e). A permit's list table
 * has no values: those are the rows of the permit itself.
 */
export function ListDrawer({ row }: { readonly row: ListRow }): JSX.Element {
  // PA4-U-01: the drawer is mounted already open, and on a wide screen without a focus trap Mantine does not move focus — we put
  // focus on the drawer itself (a dialog with a name), then Tab goes through its content. Closing returns focus to the row (DetailDrawer).
  useEffect(() => {
    const timer = window.setTimeout(() => {
      const root = [...document.querySelectorAll<HTMLElement>('[data-panel]')].find((element) => element.getAttribute('data-panel') === row.id);
      const dialog = root?.matches('[role="dialog"]') === true ? root : (root?.querySelector<HTMLElement>('[role="dialog"]') ?? null);
      if (dialog !== null && !dialog.contains(document.activeElement)) dialog.focus({ preventScroll: true });
    }, 0);

    return () => window.clearTimeout(timer);
  }, [row.id]);

  return (
    <DetailDrawer
      panelId={row.id}
      title={row.name}
      subtitle={row.kind === 'shared' ? kindLabel(row.kind) : `${kindLabel(row.kind)} · ${row.owner}`}
      closeLabel={t('permits.lists.drawer.close')}
      footer={
        <Group justify="flex-end" gap="xs">
          {row.kind === 'shared' && row.registryCode !== null ? (
            <Button
              component={Link}
              to={`/admin/registries/${encodeURIComponent(row.registryCode)}/entries`}
              data-list-open="registry"
            >
              {t('permits.lists.action.registries')}
            </Button>
          ) : (
            <Button component={Link} to={typeEditorPath(row.typeCode)} data-list-open="type">
              {t('permits.lists.action.openType')}
            </Button>
          )}
        </Group>
      }
    >
      <Stack gap="md" data-list-drawer={row.kind}>
        <KeyValue
          items={[
            { label: t('permits.lists.drawer.kind'), value: kindLabel(row.kind) },
            { label: t('permits.lists.drawer.kept'), value: keptIn(row) },
            { label: t('permits.lists.col.used'), value: usedCountText(row.used.length) },
          ]}
        />
        <Text size="sm">{note(row)}</Text>
        {row.kind !== 'permit' && <Values row={row} />}
        <Stack gap="xs">
          <Text fw={600} size="sm">
            {t('permits.lists.drawer.usedBy')}
          </Text>
          <List size="sm" data-list-used="">
            {row.used.map((use) => (
              <UsedItem key={`${use.typeCode}:${use.tableCode}:${use.columnCode}`} use={use} />
            ))}
          </List>
        </Stack>
      </Stack>
    </DetailDrawer>
  );
}
