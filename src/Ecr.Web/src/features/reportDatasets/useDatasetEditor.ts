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

/** Результат останньої перевірки і чи відповідає він тому, що зараз на екрані. */
export interface DatasetCheckState {
  readonly diagnostics: readonly DatasetDiagnostic[];
  readonly canPublish: boolean;
  /** Опис змінили після перевірки: зауваження можуть бути вже не про нього. */
  readonly stale: boolean;
}

export interface DatasetEditorState {
  readonly spec: DatasetSpec;
  readonly change: (update: (current: DatasetSpec) => DatasetSpec) => void;
  /** Є правки, не збережені в чернетку. */
  readonly dirty: boolean;
  /** На сервері є чернетка (інакше на екрані діюча редакція, і перше збереження створить чернетку). */
  readonly hasDraft: boolean;
  /** Відмітка збереженої чернетки — з нею чернетку публікують; `null`, поки чернетки немає. */
  readonly rowVersion: string | null;
  readonly save: () => void;
  readonly saving: boolean;
  /** Чернетку тим часом змінив хтось інший: зберегти не можна, лише перечитати. */
  readonly conflict: boolean;
  readonly check: () => void;
  readonly checking: boolean;
  readonly checked: DatasetCheckState | null;
}

/**
 * Стан редактора набору: локальний опис, збереження чернетки цілком із `rowVersion`, перевірка правилами публікації.
 *
 * ⚠ Автозбереження немає свідомо: чернетка зберігається цілком, а напівзаповнена матриця — нормальний проміжний стан,
 * який людина зберігає сама. Незбережене стереже спільний `UnsavedGuard` (реєстрація джерела нижче).
 * ⛔ 409 (`ECR-RDS-0409`) не перезаписує чужу правку: стан `conflict`, далі лише явне перечитування сторінкою.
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
      // Перелік показує «є неопублікована правка»; сам редактор живе на локальному стані й не перечитується.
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
