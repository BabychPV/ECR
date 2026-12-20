import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { showApiError, showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import {
  DatasetConflictCode,
  saveDatasetDraft,
  validateDatasetDraft,
  type DatasetDiagnostic,
  type ReportDatasetCheck,
  type ReportDatasetEditor,
} from './api';
import type { DatasetSpec } from './draftModel';

const UnsavedSourceId = 'report-dataset-editor';

/** The result of the last check and whether it corresponds to what is on screen now. */
export interface DatasetCheckState {
  readonly diagnostics: readonly DatasetDiagnostic[];
  readonly canPublish: boolean;
  /** The description changed after the check: the remarks may no longer be about it. */
  readonly stale: boolean;
}

export interface DatasetEditorState {
  readonly spec: DatasetSpec;
  readonly change: (update: (current: DatasetSpec) => DatasetSpec) => void;
  /** There are edits not saved to the draft. */
  readonly dirty: boolean;
  /** There is a draft on the server (otherwise the screen shows the active revision, and the first save will create a draft). */
  readonly hasDraft: boolean;
  /** The saved draft marker — the draft is published with it; `null` while there is no draft. */
  readonly rowVersion: string | null;
  readonly save: () => void;
  readonly saving: boolean;
  /** Someone else changed the draft meanwhile: saving is not possible, only re-reading. */
  readonly conflict: boolean;
  readonly check: () => void;
  readonly checking: boolean;
  readonly checked: DatasetCheckState | null;
}

/**
 * The dataset editor state: the local description, saving the whole draft with `rowVersion`, checking by publication rules.
 *
 * ⚠ There is deliberately no autosave: the draft is saved whole, and a half-filled matrix is a normal intermediate state
 * that a person saves themselves. Unsaved changes are guarded by the shared `UnsavedGuard` (the source registration below).
 * ⛔ 409 (`ECR-RDS-0409`) does not overwrite someone else's edit: the `conflict` state, then only an explicit re-read by the page.
 */
export function useDatasetEditor(initial: ReportDatasetEditor): DatasetEditorState {
  const queryClient = useQueryClient();
  const datasetId = initial.datasetId;
  const [spec, setSpec] = useState<DatasetSpec>(initial.spec);
  const [saved, setSaved] = useState<{ json: string; rowVersion: string | null; hasDraft: boolean }>(() => ({
    json: JSON.stringify(initial.spec),
    rowVersion: initial.isDraft ? (initial.rowVersion ?? null) : null,
    hasDraft: initial.isDraft,
  }));
  const [conflict, setConflict] = useState(false);
  const [checked, setChecked] = useState<{ result: ReportDatasetCheck; json: string } | null>(null);

  const json = useMemo(() => JSON.stringify(spec), [spec]);
  const dirty = json !== saved.json;

  const dirtyRef = useRef(dirty);
  useEffect(() => {
    dirtyRef.current = dirty;
  }, [dirty]);
  useEffect(() => registerUnsavedSource(UnsavedSourceId, { hasUnsaved: () => dirtyRef.current }), []);

  const saveMutation = useMutation({
    mutationFn: (snapshot: { spec: DatasetSpec; json: string }) => saveDatasetDraft(datasetId, snapshot.spec, saved.rowVersion),
    onSuccess: async (result, snapshot) => {
      setSaved({ json: snapshot.json, rowVersion: result.rowVersion, hasDraft: true });
      showDone(t('reportDatasets.editor.saved'));
      // The list shows «there is an unpublished edit»; the editor itself lives on local state and is not re-read.
      await queryClient.invalidateQueries({ queryKey: queryKeys.reportDatasets.all(), exact: true });
    },
    onError: (error) => {
      if (error instanceof EcrApiError && error.problem.errorCode === DatasetConflictCode) {
        setConflict(true);
        return;
      }

      showApiError(error);
    },
  });

  const checkMutation = useMutation({
    mutationFn: (snapshot: { spec: DatasetSpec; json: string }) => validateDatasetDraft(datasetId, snapshot.spec),
    onSuccess: (result, snapshot) => setChecked({ result, json: snapshot.json }),
    onError: showApiError,
  });

  const change = useCallback((update: (current: DatasetSpec) => DatasetSpec) => setSpec(update), []);
  const { mutate: runSave, isPending: saving } = saveMutation;
  const { mutate: runCheck, isPending: checking } = checkMutation;

  const save = useCallback(() => {
    if (!saving && !conflict) {
      runSave({ spec, json });
    }
  }, [conflict, json, runSave, saving, spec]);

  const check = useCallback(() => {
    if (!checking) {
      runCheck({ spec, json });
    }
  }, [checking, json, runCheck, spec]);

  return {
    spec,
    change,
    dirty,
    hasDraft: saved.hasDraft,
    rowVersion: saved.rowVersion,
    save,
    saving,
    conflict,
    check,
    checking,
    checked:
      checked === null
        ? null
        : { diagnostics: checked.result.diagnostics, canPublish: checked.result.canPublish, stale: checked.json !== json },
  };
}
