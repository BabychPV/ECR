import { useEffect, useMemo, useRef, type JSX } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useNavigate, useSearchParams } from 'react-router-dom';
import { RouteHeadingClass } from '@/shared/theme/routeHeading';
import { showApiError } from '@/shared/ui/notify';
import type { PermitType } from '../../api/types';
import { useMayEditPermitTypes, useMayPublishPermitTypes } from '../../permitRights';
import { PermitsPaths } from '../../shell/permitPaths';
import { removeTable, type TypeDraft } from '../draftModel';
import { EditorParams, readDialog, withoutDialog } from '../editorActions';
import { useTypeEditorApi } from '../editorContext';
import { useHeaderUsage } from '../header/useHeaderUsage';
import { hasPublishedVersion } from '../../lib/typeStatus';
import { selectedTableCode, typeWithDraft } from '../selection';
import { typeEditorKeys } from '../typeEditorKeys';
import { DeleteTableDialog } from './DeleteTableDialog';
import { TypeEditorDialogs } from './TypeEditorDialogs';

/**
 * Designer dialogs of the type, connected to the page state (`useTypeEditorApi`).
 *
 * - The dialogs see the SERVER type with the working copy applied (`typeWithDraft`), so the counters,
 *   the table list and the "no tables" check match the screen, not the last save.
 * - A local edit → `api.apply(draftModel…)`; a pure function that threw `DraftModelError` does not
 *   crash the page: the error is shown as a toast, the copy stays as it was.
 * - Publish and new version: `settle()` = `await api.flush()` and the freshest type from the cache (its
 *   `rowVersion` goes into the request); not saved — no request. The server response → `api.acceptServer`.
 * - Deleting a type does not save the draft (it disappears anyway) and leads to the type list.
 */
export function DialogsHost(): JSX.Element | null {
  const api = useTypeEditorApi();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [params, setParams] = useSearchParams();
  const latestParams = useRef(params);
  latestParams.current = params;

  const type = useMemo(() => typeWithDraft(api.type, api.draft), [api.type, api.draft]);
  const open = readDialog(params);
  const usage = useHeaderUsage(api.type, open?.id === 'publish-type');
  const mayEdit = useMayEditPermitTypes();
  const mayPublish = useMayPublishPermitTypes();
  // "Delete table" lives here, not in TypeEditorDialogs: without the right we also do not open it and clean the address.
  const deniedDeleteTable = open?.id === 'delete-table' && !mayEdit;
  useEffect(() => {
    if (deniedDeleteTable) setParams(withoutDialog(latestParams.current), { replace: true });
  }, [deniedDeleteTable, setParams]);

  // ⚠ "Delete type…" from the list menu leads here already with `?dialog=delete-type`: there is no trigger button on this page, so
  // the dialog's `useRestoreFocus` returns nothing and after Esc focus fell to `BODY`. When the host disappears (the dialog is closed) and
  // focus remained on `BODY`, it goes to the page heading (`h1` with `tabIndex=-1`). `mounted` cuts off a repeated
  // run of effects in StrictMode, and the trigger button (if the dialog was opened by this page's button) is not touched.
  const mounted = useRef(false);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      requestAnimationFrame(() => {
        if (mounted.current || document.activeElement !== document.body) return;
        document.querySelector<HTMLElement>(`.${RouteHeadingClass}`)?.focus({ preventScroll: true });
      });
    };
  }, []);

  // Selection of the just-added table, waiting for `?dialog=` to leave the address; disappears together with the host.
  const pendingSelect = useRef<string | null>(null);
  const applyPendingSelect = (from: URLSearchParams): void => {
    const code = pendingSelect.current;
    if (code === null) return;
    pendingSelect.current = null;
    const next = new URLSearchParams(from);
    next.set(EditorParams.table, code);
    next.delete(EditorParams.panel);
    setParams(next, { replace: true });
  };
  useEffect(() => {
    if (open === null) applyPendingSelect(params);
    // Only on address change: `applyPendingSelect` reads refs.
  }, [params]);

  const settle = async (): Promise<PermitType | null> => {
    if (!(await api.flush())) return null;
    return queryClient.getQueryData<PermitType>(typeEditorKeys.detail(api.code)) ?? api.type;
  };

  const onChange = (change: (draft: TypeDraft) => TypeDraft): void => {
    if (!mayEdit) return;
    api.apply((current) => {
      try {
        return change(current);
      } catch (error) {
        showApiError(error);
        return current;
      }
    });
  };

  return (
    <>
      <TypeEditorDialogs
        type={type}
        permitCount={hasPublishedVersion(api.type) ? usage.permitCount : undefined}
        selectedTableCode={selectedTableCode(params, api.draft)}
        onChange={onChange}
        settle={settle}
        mayEdit={mayEdit}
        mayPublish={mayPublish}
        onTypeReplaced={api.acceptServer}
        onReload={() => void api.reload()}
        onDeleted={() => {
          // The type draft disappears with it: without this the unsaved-edits guard would stop the navigation.
          api.acceptServer(api.type);
          void navigate(PermitsPaths.types);
        }}
        onSelectTable={(code) => {
          // ⚠ We do NOT write the address here: the dialog closes itself in the same tick, and `latestParams` is updated only by
          // a render (react-router navigation goes through `startTransition`) — writing from stale parameters
          // would put `?dialog=` back. The selection waits until the address no longer has the dialog (effect below).
          pendingSelect.current = code;
          if (readDialog(latestParams.current) === null) applyPendingSelect(latestParams.current);
        }}
      />
      {open?.id === 'delete-table' && mayEdit && open.tableCode !== null && (
        <DeleteTableDialog
          type={api.type}
          draft={api.draft}
          tableCode={open.tableCode}
          onRemove={(code) => {
            onChange((current) => removeTable(current, code));
          }}
          onClose={() => {
            setParams(withoutDialog(latestParams.current), { replace: true });
          }}
        />
      )}
    </>
  );
}
