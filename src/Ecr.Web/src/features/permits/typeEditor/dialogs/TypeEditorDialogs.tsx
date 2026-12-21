import { useEffect, useRef, useState, type JSX } from 'react';
import type { PermitType } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
import { useUrlState } from '@/shared/ui/useUrlState';
import { addColumn, addRule, addTable, appendColumns, type TypeDraft } from '../draftModel';
import { AddColumnDialog } from './AddColumnDialog';
import { AddRuleDialog } from './AddRuleDialog';
import { AddSeriesConfirm } from './AddSeriesConfirm';
import { AddTableWizard } from './AddTableWizard';
import { DeleteTypeConfirm } from './DeleteTypeConfirm';
import { NewVersionConfirm } from './NewVersionConfirm';
import { PublishTypeDialog } from './PublishTypeDialog';
import { findMonthUnit } from './names';
import { useTypeLifecycle } from './useTypeLifecycle';
import { useUnitOptions } from './useUnitOptions';

/** Dialog identifiers in `?dialog=` (the same as in the mockup). */
export const TypeEditorDialogIds = {
  addTable: 'add-table',
  addColumn: 'add-column',
  addSeries: 'add-series',
  addRule: 'add-rule',
  publish: 'publish-type',
  newVersion: 'new-version',
  deleteType: 'delete-type',
} as const;

/**
 * Host of the permit type builder dialogs (Permits, PM-08c): reads `?dialog=<id>` and shows
 * the corresponding dialog. Dialogs are self-sufficient; the host only ties them to the page state.
 *
 * Contract with the editor page:
 * - `onChange(change)` — a local edit (table, columns, validation) as a pure function over the working
 *   copy (`draftModel`); the page applies it to its draft. The server is not called here.
 * - `settle()` — before publishing and a new version: save the draft and return the freshest server
 *   type (its `rowVersion` goes into the request) or `null` if saving failed — then we send nothing.
 * - `onTypeReplaced(next)` — the server response after publishing / opening a new version.
 * - `onReload()` — `409 ECR-PRM-4093`: the definition was changed, it must be re-read.
 * - `onDeleted()` — the type is deleted, the page must be left.
 * - `onSelectTable(code)` — a just-added table is worth selecting in the tree.
 *
 * ⚠ `onSelectTable` is called synchronously right after `onChange`, and the wizard closes itself; two address writes
 * in one tick do not compose (`useUrlState`: UI audit, lane 3), so the page HOST does not write the address while
 * `?dialog=` is still in it, but defers the selection until the dialog disappears (`DialogsHost`, no timers).
 */
export interface TypeEditorDialogsProps {
  readonly type: PermitType;

  /** Table selected in the tree (for "Add column" / "Add 12 months"); `null` — the header is selected. */
  readonly selectedTableCode: string | null;

  /** Number of existing permits of the type, if the page knows it (list row). */
  readonly permitCount?: number | undefined;
  readonly onChange: (change: (draft: TypeDraft) => TypeDraft) => void;
  readonly settle?: (() => Promise<PermitType | null>) | undefined;
  readonly onTypeReplaced?: ((next: PermitType) => void) | undefined;
  readonly onReload?: (() => void) | undefined;
  readonly onDeleted?: (() => void) | undefined;
  readonly onSelectTable?: ((code: string) => void) | undefined;

  /**
   * Whether the user has the right to change types (and not in simulation). `false` — no dialog (they all write) is
   * opened, and `?dialog=` is removed from the address. Default `true`: the page host passes the real value.
   */
  readonly mayEdit?: boolean | undefined;

  /** Whether the user has the right to publish; `false` — the `publish-type` dialog is not opened. Default `true`. */
  readonly mayPublish?: boolean | undefined;
}

export function TypeEditorDialogs({
  type,
  selectedTableCode,
  permitCount,
  onChange,
  settle,
  onTypeReplaced,
  onReload,
  onDeleted,
  onSelectTable,
  mayEdit = true,
  mayPublish = true,
}: TypeEditorDialogsProps): JSX.Element | null {
  const [dialog, setDialog] = useUrlState('dialog');
  const [settling, setSettling] = useState(false);

  // The dialog open RIGHT NOW (not at the moment `settle` started): closed or abandoned during saving — we do not send.
  const openNow = useRef<string | null>(dialog);
  useEffect(() => {
    openNow.current = dialog;
    return () => {
      openNow.current = null;
    };
  }, [dialog]);

  const known = (Object.values(TypeEditorDialogIds) as string[]).includes(dialog ?? '');
  // All host dialogs write to the type; publishing — also a separate right.
  const denied = known && (!mayEdit || (dialog === TypeEditorDialogIds.publish && !mayPublish));
  useEffect(() => {
    if (denied) setDialog(null);
  }, [denied, setDialog]);

  /**
   * First saves the draft (`settle`), and only with the freshest type sends the request; not saved — does not send.
   * The dialog was closed while saving was going on, — no request either (the person declined).
   */
  const afterSettle = (id: string, send: (fresh: PermitType) => void): void => {
    setSettling(true);
    void (settle === undefined ? Promise.resolve(type) : settle())
      .then((fresh) => {
        if (fresh === null) showWarning(t('permits.editor.dialogs.unsaved'));
        else if (openNow.current === id) send(fresh);
      })
      .catch((error: unknown) => {
        showApiError(error);
      })
      .finally(() => {
        setSettling(false);
      });
  };
  const close = (): void => {
    setDialog(null);
  };

  const needsUnits =
    dialog === TypeEditorDialogIds.addTable ||
    dialog === TypeEditorDialogIds.addColumn ||
    dialog === TypeEditorDialogIds.addSeries;
  const { units, isPending: unitsPending } = useUnitOptions(needsUnits);

  const lifecycle = useTypeLifecycle(type, {
    onPublished: (next) => {
      close();
      onTypeReplaced?.(next);
    },
    onVersionOpened: (next) => {
      close();
      onTypeReplaced?.(next);
    },
    onDeleted: () => {
      close();
      onDeleted?.();
    },
    onConflict: () => {
      close();
      onReload?.();
    },
  });

  const table = type.tables.find((entry) => entry.code === selectedTableCode);

  if (denied) return null;

  switch (dialog) {
    case TypeEditorDialogIds.addTable:
      return (
        <AddTableWizard
          opened
          type={type}
          units={units}
          onApply={(added) => {
            // ⚠ Closed by the wizard itself (`api.close` → `onClose`): a second `close()` in the same tick
            // would lose both address changes.
            onChange((draft) => addTable(draft, added));
            onSelectTable?.(added.code);
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.addColumn:
      return table === undefined ? null : (
        <AddColumnDialog
          opened
          tableCode={table.code}
          existingCodes={table.columns.map((column) => column.code)}
          units={units}
          onApply={(column) => {
            onChange((draft) => addColumn(draft, table.code, column));
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.addSeries:
      return table === undefined || unitsPending ? null : (
        <AddSeriesConfirm
          opened
          tableCode={table.code}
          existingCodes={table.columns.map((column) => column.code)}
          unit={findMonthUnit(units)}
          onApply={(columns) => {
            onChange((draft) => appendColumns(draft, table.code, columns));
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.addRule:
      return (
        <AddRuleDialog
          opened
          type={type}
          defaultTableCode={selectedTableCode}
          onApply={(rule, where) => {
            onChange((draft) => addRule(draft, rule, where));
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.publish:
      return (
        <PublishTypeDialog
          opened
          type={type}
          permitCount={permitCount}
          isPending={lifecycle.publish.isPending || settling}
          onSubmit={(reason) => {
            afterSettle(TypeEditorDialogIds.publish, (fresh) => {
              lifecycle.publish.mutate({ reason, rowVersion: fresh.rowVersion });
            });
          }}
          onAddTable={() => {
            setDialog(TypeEditorDialogIds.addTable);
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.newVersion:
      return (
        <NewVersionConfirm
          opened
          type={type}
          isPending={lifecycle.openVersion.isPending || settling}
          onConfirm={() => {
            afterSettle(TypeEditorDialogIds.newVersion, () => {
              lifecycle.openVersion.mutate();
            });
          }}
          onClose={close}
        />
      );

    case TypeEditorDialogIds.deleteType:
      return (
        <DeleteTypeConfirm
          opened
          type={type}
          isPending={lifecycle.remove.isPending}
          onConfirm={() => {
            lifecycle.remove.mutate();
          }}
          onClose={close}
        />
      );

    default:
      return null;
  }
}
