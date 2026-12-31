import { Suspense, useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Button, FileButton, Skeleton, Text, Title } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { language, t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { joinedError } from '@/shared/ui/failedRead';
import { keptRead } from '@/shared/ui/keptRead';
import { showDone } from '@/shared/ui/notify';
import { PermitsPaths } from '../../shell/permitPaths';
import type { AirAnalysis, AirImportResult, AirPreview, ImportSpec } from '../airTypes';
import {
  AddColumnError,
  addPermitTableColumn,
  fieldFor,
  withColumnField,
  type AddColumnProblem,
  type NewColumnRequest,
} from './addColumn';
import {
  useAirLimits,
  useAirScopeCodes,
  useAirScopeFields,
  useAnalyseAirImport,
  useApplyAirImport,
  useImportProfile,
  usePreviewAirImport,
  useSaveImportProfile,
} from '../useAirLimits';
import { ApplyStep } from './ApplyStep';
import { ScopeStep } from './ScopeStep';
import { priorScope, scopeFormFields, scopeProblem } from './scopeModel';
import { FileStep } from './FileStep';
import {
  buildOptions,
  confirmedOwnerKeys,
  EmptyDraft,
  fileStepProblem,
  ImportSteps,
  previewSignature,
  profileSaveConflict,
  sendFailureOf,
  specPending,
  UnknownRead,
  type AnalysedSpec,
  type ImportDraft,
  type ImportStep,
  type ProfileSaveConflict,
  type SendFailure,
} from './importModel';
import { getImportProfile } from '../airApi';
import { useAirColumnNames } from './fieldLabels';
import { lazyPart } from '@/shared/ui/lazyPart';
// «Mapping» (header rows, added columns, rules editor, profile form) is its own chunk: the page stays within the client
// budget, and the step is only needed after the file is analysed.
const MappingStep = lazyPart(() => import('./MappingStep').then((module) => ({ default: module.MappingStep })));
import { PreviewStep } from './PreviewStep';
import '../air.css';

export interface AirImportWizardProps {
  readonly permitId: number;
  /** Type of the permit: its tables, scope columns and added columns are read, whatever the code is. */
  readonly typeCode: string;
  /** Permit number: the "Region and site" step shows it, like the "Import Parameters" dialog in Excel. */
  readonly permitNumber: string;
  /** Right `Registry.EditData` and not a simulation; without it the steps are read-only, and "Next"/"Apply" are disabled. */
  readonly mayImport: boolean;
  /** Right `Registry.EditDefinition`: saving the import profile. */
  readonly mayEditProfile: boolean;
  /** Rights `Permit.EditType` + `Permit.PublishType`: "Add as new column" (a new column of the permit table). */
  readonly mayAddColumn?: boolean;
}

function stepLabel(step: ImportStep): string {
  switch (step) {
    case 'scope':
      return t('permits.air.import.step.scope');
    case 'file':
      return t('permits.air.import.step.file');
    case 'mapping':
      return t('permits.air.import.step.mapping');
    case 'preview':
      return t('permits.air.import.step.preview');
    case 'apply':
      return t('permits.air.import.step.apply');
  }
}

/** `profileSaved` — a profile was saved on this step (UAT P3: «Nothing is saved yet» next to «Profile … saved» was untrue). */
function stepHint(step: ImportStep, profileSaved: boolean): string {
  switch (step) {
    case 'scope':
      return t('permits.air.import.hint.scope');
    case 'file':
      return t('permits.air.import.hint.file');
    case 'mapping':
      return profileSaved ? t('permits.air.import.hint.mappingSaved') : t('permits.air.import.hint.mapping');
    case 'preview':
      return t('permits.air.import.hint.preview');
    case 'apply':
      return t('permits.air.import.hint.apply');
  }
}

/**
 * Wizard "Import parameters…" (NAE plan N5 + AIR-ON-AIR; mockup "Wizard"): 1 Region and site → 2 File →
 * 3 Matching → 4 Preview (+ "Apply") → 5 Result. Everything that changes on the server — only step 4; steps 1-3
 * write nothing.
 */
export function AirImportWizard({ permitId, typeCode, permitNumber, mayImport, mayEditProfile, mayAddColumn = false }: AirImportWizardProps): JSX.Element {
  const [step, setStep] = useState<ImportStep>('scope');
  const [scopeIssue, setScopeIssue] = useState<'region' | 'area' | null>(null);
  const [draft, setDraft] = useState<ImportDraft>(EmptyDraft);
  const [analysis, setAnalysis] = useState<AirAnalysis | null>(null);
  // The specification with which the file was last laid out: preview is allowed only for it (otherwise someone else's layout would be seen).
  const [analysedSpec, setAnalysedSpec] = useState<AnalysedSpec>(null);
  // «Edit profile» on the File step: the mapping step opens with the rules editor shown.
  const [editorOpen, setEditorOpen] = useState(false);
  const [preview, setPreview] = useState<AirPreview | null>(null);
  const [previewSig, setPreviewSig] = useState('');
  const [forceStale, setForceStale] = useState(false);
  const [result, setResult] = useState<AirImportResult | null>(null);
  const [problem, setProblem] = useState<ReturnType<typeof fileStepProblem>>(null);
  const [failure, setFailure] = useState<unknown>(null);
  // A request with the workbook that got no answer: the file became unreadable, or the server was not reached.
  const [sendFailure, setSendFailure] = useState<SendFailure | null>(null);
  // What «Try again» repeats (read at click time with the current draft, not a closure over an old one).
  const [again, setAgain] = useState<{ readonly call: 'analyse'; readonly then: ImportStep | null } | { readonly call: 'preview' }>({
    call: 'analyse',
    then: null,
  });
  const [savedCode, setSavedCode] = useState<string | null>(null);
  const [saveConflict, setSaveConflict] = useState<ProfileSaveConflict | null>(null);
  const [readingCurrent, setReadingCurrent] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const arrived = useRef(false);
  // Pass 3: «Edit profile» on the File step — once the mapping step has the profile, its specification opens in the editor.
  const editIntent = useRef(false);

  const analyse = useAnalyseAirImport();
  const previewCall = usePreviewAirImport(permitId);
  const apply = useApplyAirImport(permitId);
  const saveProfile = useSaveImportProfile();
  const scopeFields = useAirScopeFields(typeCode);
  const scopeCodes = useAirScopeCodes();
  const scopeRead = keptRead(scopeFields, scopeCodes);
  // Re-import: a permit that already has rows under ONE region/area starts the scope step from it (the same card query as the tab).
  const card = useAirLimits(permitId);
  const prefilled = useRef(false);
  useEffect(() => {
    if (prefilled.current || card.data === undefined || scopeFields.data === undefined) return;
    prefilled.current = true;
    const found = priorScope(card.data.sources, scopeFields.data);
    // Never over a choice the user has already made while the card was loading.
    if (found !== null) setDraft((current) => (current.region === '' && current.area === '' ? { ...current, ...found } : current));
  }, [card.data, scopeFields.data]);
  const scopeForm = (snapshot: ImportDraft): Readonly<Record<string, string>> =>
    scopeFields.data === undefined || scopeCodes.data === undefined
      ? {}
      : scopeFormFields(scopeFields.data, scopeCodes.data, snapshot.region, snapshot.area);
  const profile = useImportProfile(step === 'mapping' ? draft.profileCode : undefined);
  const columnNames = useAirColumnNames(typeCode, step === 'mapping' || step === 'preview');
  const analysing = usePendingLoading(analyse.isPending);
  const previewing = usePendingLoading(previewCall.isPending);
  const applying = usePendingLoading(apply.isPending);
  const saving = usePendingLoading(saveProfile.isPending || readingCurrent);
  const queryClient = useQueryClient();
  const addColumn = useMutation<string, Error, NewColumnRequest>({
    mutationKey: ['permits', 'types', typeCode, 'add-column'],
    mutationFn: (request) =>
      addPermitTableColumn(typeCode, request, t('permits.air.import.add.reason', { name: request.name, column: request.letter })),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['permits', 'types'] }),
  });
  const addingColumn = usePendingLoading(addColumn.isPending);
  const [addProblem, setAddProblem] = useState<AddColumnProblem>(null);

  const patchDraft = useCallback((patch: Partial<ImportDraft>) => setDraft((current) => ({ ...current, ...patch })), []);

  // Focus on the step heading when the step changes (not on first show: there the page header takes focus).
  useEffect(() => {
    if (arrived.current) heading.current?.focus({ preventScroll: false });
    arrived.current = true;
  }, [step]);

  // The file was read with the profile itself: the editor's copy is that very specification, so no re-read is asked for.
  const editSpec = profile.data?.spec;
  useEffect(() => {
    if (step !== 'mapping' || !editIntent.current || editSpec === undefined) return;
    editIntent.current = false;
    setAnalysedSpec(editSpec);
    setEditorOpen(true);
    patchDraft({ spec: editSpec });
  }, [step, editSpec, patchDraft]);

  const clearFailure = (): void => {
    setFailure(null);
    setSendFailure(null);
  };

  /** Shows a refusal: a server answer as is (`ErrorAlert`), a request that got no answer with its reason and a way forward. */
  const fail = (error: unknown, file: File | null, repeat: typeof again): void => {
    setAgain(repeat);
    void sendFailureOf(error, file).then((kind) => {
      setSendFailure(kind);
      setFailure(error);
    });
  };

  const goTo = (next: ImportStep): void => {
    clearFailure();
    setStep(next);
  };

  /**
   * Re-reads the file; `override` — with this specification (set into the draft at the same time); `fileOverride` — a file
   * chosen again after the first one became unreadable (set into the draft too; the specification is kept).
   */
  const runAnalyse = (then: ImportStep | null, override?: ImportSpec, fileOverride?: File): void => {
    const file = fileOverride ?? draft.file;
    if (analyse.isPending || file === null) return;
    clearFailure();
    const current = { ...draft, file, ...(override === undefined ? {} : { spec: override }) };
    if (override !== undefined || fileOverride !== undefined) patchDraft({ file, spec: current.spec });
    const snapshot = current.spec;
    analyse.mutate(
      { file, options: { ...buildOptions(current), typeCode } },
      {
        onSuccess: (data) => {
          setAnalysis(data);
          setAnalysedSpec(snapshot);
          if (then !== null) goTo(then);
        },
        onError: (error) => fail(error, file, { call: 'analyse', then }),
      },
    );
  };

  /** «Choose the file again» after the chosen one became unreadable: the same mapping, the file read anew. */
  const onFileAgain = (file: File | null): void => {
    if (file === null) return;
    if (fileStepProblem({ ...draft, file }) !== null) {
      setProblem(fileStepProblem({ ...draft, file }));
      return;
    }
    runAnalyse(step === 'file' ? 'mapping' : null, undefined, file);
  };

  const runPreview = (): void => {
    if (previewCall.isPending || draft.file === null) return;
    clearFailure();
    const missing = preview?.preview.missing ?? [];
    const snapshot = draft;
    previewCall.mutate(
      { file: draft.file, options: buildOptions(snapshot, { missing }), scope: scopeForm(snapshot) },
      {
        onSuccess: (data) => {
          setPreview(data);
          setPreviewSig(previewSignature(snapshot, data.preview.missing));
          setForceStale(false);
          goTo('preview');
        },
        onError: (error) => fail(error, snapshot.file, { call: 'preview' }),
      },
    );
  };

  const runApply = (): void => {
    if (apply.isPending || draft.file === null || preview === null) return;
    clearFailure();
    const file = draft.file;
    apply.mutate(
      {
        file: draft.file,
        options: buildOptions(draft, {
          missing: preview.preview.missing,
          ownerKeys: confirmedOwnerKeys(preview, draft.confirmedReplace),
          fingerprint: preview.preview.fingerprint,
          baseVersion: preview.preview.baseVersion,
        }),
        scope: scopeForm(draft),
      },
      {
        onSuccess: (data) => {
          setResult(data);
          showDone(t('permits.air.import.done.toast', { permit: data.permitNumber }));
          goTo('apply');
        },
        onError: (error) => {
          // The server rejected the plan (`regPlanChanged`/`regReplaceNotConfirmed`): the preview no longer applies, a new one is needed.
          // A retry after an apply that got no answer starts from a new preview (the old one is stale now).
          fail(error, file, { call: 'preview' });
          setForceStale(true);
        },
      },
    );
  };

  const onAddColumn = (request: NewColumnRequest): void => {
    const base = draft.spec ?? profile.data?.spec;
    if (addColumn.isPending || base === undefined) return;
    clearFailure();
    setAddProblem(null);
    addColumn.mutate(request, {
      onSuccess: (code) => {
        showDone(t('permits.air.import.add.done', { name: request.name }));
        runAnalyse(null, withColumnField(base, fieldFor(code, request)));
      },
      onError: (error) => (error instanceof AddColumnError ? setAddProblem(error.problem) : setFailure(error)),
    });
  };

  /**
   * The one «Save as profile…»: the current specification — edited (header rows, sheet, added columns, rules) or, untouched,
   * the profile's own — goes into a new profile, which the wizard then uses (and the File step lists).
   *
   * `rowVersion` — «Overwrite» after «a profile with this code already exists» (pass 2, 07.11): the token of the profile as it is
   * now; `null` — a new profile. A taken code or the built-in profile comes back as `saveConflict` for the form, not as a failure.
   */
  const onSaveProfile = (
    code: string,
    name: string,
    rowVersion: string | null = null,
    names: Readonly<Record<string, string>> = { [language()]: name, en: name },
  ): void => {
    const spec = draft.spec ?? profile.data?.spec;
    if (saveProfile.isPending || spec === undefined) return;
    clearFailure();
    setSaveConflict(null);
    // A new save starts without the old status: its success (even for the same code — «Overwrite») closes the form again.
    setSavedCode(null);
    const analysed = !specPending(draft.spec, analysedSpec, profile.data?.spec);
    saveProfile.mutate(
      { code, body: { nameL10n: { ...names }, spec, rowVersion } },
      {
        onSuccess: (saved) => {
          setSavedCode(saved.code);
          // The file was read with this very specification: it stays read (profile instead of spec). Edits that were not
          // re-read yet still ask for a re-read before the preview.
          setAnalysedSpec(analysed ? null : UnknownRead);
          patchDraft({ profileCode: saved.code, spec: null });
        },
        onError: (error) => {
          const kind = profileSaveConflict(error);
          if (kind === null) setFailure(error);
          else setSaveConflict({ code, name, kind });
        },
      },
    );
  };

  /** «Overwrite»: reads the profile as it is now (its token) and saves over it; the built-in one is refused here too. */
  const onOverwriteProfile = (): void => {
    if (saveConflict === null || saveConflict.kind !== 'taken' || readingCurrent || saveProfile.isPending) return;
    const { code, name } = saveConflict;
    clearFailure();
    setReadingCurrent(true);
    getImportProfile(code)
      .then((current) => {
        if (current.builtIn) setSaveConflict({ code, name, kind: 'builtIn' });
        else onSaveProfile(code, name, current.rowVersion);
      })
      .catch(setFailure)
      .finally(() => setReadingCurrent(false));
  };

  /**
   * Pass 3 «Save to profile …» (after its confirmation): the edited mapping replaces the chosen profile under the same code and
   * names, with the token the profile was read with — a change made meanwhile by someone else is refused (`profileChanged`).
   */
  const onResaveProfile = (): void => {
    const current = profile.data;
    if (current === undefined || current.builtIn) return;
    onSaveProfile(current.code, current.nameL10n['en'] ?? current.code, current.rowVersion, current.nameL10n);
  };

  const editProfile = (): void => {
    editIntent.current = true;
    next();
  };

  const next = (): void => {
    if (step === 'scope') {
      if (scopeFields.data === undefined || scopeCodes.data === undefined) return;
      const found = scopeProblem(scopeFields.data, scopeCodes.data, draft.region, draft.area);
      setScopeIssue(found);
      if (found === null) goTo('file');
    } else if (step === 'file') {
      const found = fileStepProblem(draft);
      setProblem(found);
      setEditorOpen(false);
      if (found === null) runAnalyse('mapping');
    } else if (step === 'mapping') {
      runPreview();
    }
  };

  const back = (): void => {
    if (step === 'file') goTo('scope');
    else if (step === 'mapping') goTo('file');
    else if (step === 'preview') goTo('mapping');
  };

  const stale = forceStale || (preview !== null && previewSignature(draft, preview.preview.missing) !== previewSig);
  // The mapping in hand is not the one the file was read with (compared by content): the preview waits for a re-read.
  const pending = specPending(draft.spec, analysedSpec, profile.data?.spec);
  const index = ImportSteps.indexOf(step);

  return (
    <div className="pi-page">
      {/*
       * Pass 2 (07.11, P3): a completed step is a real button that goes BACK to it (as «Back» does — the draft is kept); the current
       * and the later steps are plain text, so a step is never skipped forward past its check. After «Apply» (Result) nothing goes
       * back: the preview there is used up.
       */}
      <ol className="pi-steps" aria-label={t('permits.air.import.steps.aria')}>
        {ImportSteps.map((id, at) => {
          const text = `${String(at + 1)} ${stepLabel(id)}`;
          const reachable = at < index && step !== 'apply';

          return (
            <li key={id} aria-current={id === step ? 'step' : undefined} data-done={at < index} data-link={reachable}>
              {reachable ? (
                <button type="button" className="pi-step-link" onClick={() => goTo(id)}>
                  {text}
                </button>
              ) : (
                text
              )}
            </li>
          );
        })}
      </ol>
      <div>
        <Title order={2} size="h4" tabIndex={-1} ref={heading}>
          {stepLabel(step)}
        </Title>
        <Text size="sm" c="dimmed">
          {stepHint(step, savedCode !== null)}
        </Text>
      </div>
      {failure !== null && sendFailure === null && <ErrorAlert error={failure} />}
      {failure !== null && sendFailure !== null && (
        <div className="pi-panel" data-testid="air-send-failure">
          <Banner
            tone="danger"
            title={sendFailure === 'fileUnreadable' ? t('permits.air.import.fileUnreadable.title') : t('permits.air.import.network.title')}
            text={sendFailure === 'fileUnreadable' ? t('permits.air.import.fileUnreadable.text') : t('permits.air.import.network.text')}
          />
          <div className="pi-actions">
            <FileButton onChange={onFileAgain} accept=".xlsx">
              {(props) => (
                <Button {...props} variant="default" loading={analysing}>
                  {t('permits.air.import.chooseAgain')}
                </Button>
              )}
            </FileButton>
            {sendFailure === 'network' && (
              <Button variant="default" onClick={() => (again.call === 'analyse' ? runAnalyse(again.then) : runPreview())}>
                {t('common.retry')}
              </Button>
            )}
          </div>
        </div>
      )}

      {step === 'scope' && (
        <ScopeStep
          permitNumber={permitNumber}
          fields={scopeFields.data}
          codes={scopeCodes.data}
          failure={scopeRead.lost === null ? null : joinedError(scopeFields, scopeCodes)}
          notice={scopeRead.notice}
          onRetry={() => {
            void scopeFields.refetch();
            void scopeCodes.refetch();
          }}
          draft={draft}
          onChange={patchDraft}
          problem={scopeIssue}
        />
      )}
      {step === 'file' && (
        <FileStep
          draft={draft}
          onChange={(patch) => {
            patchDraft(patch);
            // A shown «Choose a workbook» is re-checked against the new choice: a chosen .xlsx clears it.
            if (problem !== null && 'file' in patch) setProblem(fileStepProblem({ ...draft, ...patch }));
          }}
          problem={problem}
          mayEditProfile={mayEditProfile}
          onEditProfile={editProfile}
        />
      )}
      {step === 'mapping' && analysis !== null && (
        <Suspense fallback={<Skeleton height={240} role="status" aria-label={t('common.loading')} />}>
          <MappingStep
          analysis={analysis}
          file={draft.file}
          openEditor={editorOpen}
          pending={pending}
          reading={analyse.isPending}
          profile={profile.data}
          spec={draft.spec}
          onSpec={(spec) => patchDraft({ spec })}
          onReanalyse={() => runAnalyse(null)}
          reanalysing={analysing}
          mayEditProfile={mayEditProfile}
          onSaveProfile={onSaveProfile}
          onResaveProfile={onResaveProfile}
          saving={saving}
          savedCode={savedCode}
          saveConflict={saveConflict}
          onOverwriteProfile={onOverwriteProfile}
          onChooseAnotherCode={() => setSaveConflict(null)}
          onApplySpec={(spec) => runAnalyse(null, spec)}
          mayAddColumn={mayAddColumn}
          onAddColumn={onAddColumn}
          addingColumn={addingColumn}
          addProblem={addProblem}
          columnNames={columnNames}
          />
        </Suspense>
      )}
      {step === 'preview' && preview !== null && (
        <PreviewStep
          preview={preview}
          draft={draft}
          onDraft={patchDraft}
          stale={stale}
          onRerun={runPreview}
          rerunning={previewing}
          onApply={runApply}
          applying={applying}
          mayApply={mayImport}
          columnNames={columnNames}
        />
      )}
      {step === 'apply' && result !== null && <ApplyStep result={result} permitId={permitId} />}

      {step === 'mapping' && pending && !analysing && (
        // The way forward is right here: after a save or «Discard» the editor (and its own «Re-analyse») may be closed.
        <div className="pi-actions pi-end">
          <Text size="sm" c="dimmed" role="status">
            {t('permits.air.import.map.reanalyseFirst')}
          </Text>
          {draft.spec === null && (
            <Button variant="default" loading={analysing} onClick={() => runAnalyse(null)}>
              {t('permits.air.import.map.reanalyse')}
            </Button>
          )}
        </div>
      )}
      {step !== 'apply' && (
        <div className="pi-actions pi-footer">
          {step === 'scope' ? (
            <Button component={Link} variant="default" to={`${PermitsPaths.permits}/${String(permitId)}?tab=air`}>
              {t('common.cancel')}
            </Button>
          ) : (
            <Button variant="default" onClick={back}>
              {t('wizard.back')}
            </Button>
          )}
          {step === 'scope' && (
            <Button disabled={!mayImport || scopeFields.data === undefined || scopeCodes.data === undefined} onClick={next}>
              {t('wizard.next')}
            </Button>
          )}
          {step === 'file' && (
            <Button disabled={!mayImport} loading={analysing} onClick={next}>
              {t('permits.air.import.analyse')}
            </Button>
          )}
          {step === 'mapping' && analysis !== null && !analysis.analysis.canContinue && !pending && (
            // UX 20.11: a disabled «Next» says why, next to it (the step marks what to fix).
            <Text size="sm" c="dimmed" role="status" data-testid="air-next-blocked">
              {t('permits.air.import.map.blockedHint')}
            </Text>
          )}
          {step === 'mapping' && (
            <Button
              disabled={!mayImport || analysis === null || !analysis.analysis.canContinue || pending}
              loading={previewing}
              onClick={next}
            >
              {t('permits.air.import.toPreview')}
            </Button>
          )}
        </div>
      )}
    </div>
  );
}
