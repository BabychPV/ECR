import { useEffect, useRef, useState, type JSX } from 'react';
import { Checkbox, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import type { CreateDocumentRequest, DocumentIdResponse } from '@/api/types';
import { projectsQuery } from '@/features/projects/allProjects';
import { fetchProjectTemplates, projectTemplatesKey } from '@/features/projects/projectTemplatesApi';
import { listDocuments } from './documentListApi';
import { groupRuleViolations } from './groupRuleViolations';
import { localized } from '@/shared/i18n/localized';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { KeyValue } from '@/shared/ui/KeyValue';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';
import { t } from '@/shared/i18n';

/**
 * Document creation (`FR-3.1`, `FR-3.2`) — via a wizard (UI-31, `KIT.md` §6.9:
 * "≥ 2 steps or something to review before applying (create a document…)" →
 * `Wizard`; mockup — `docs/design/hybrid/screens-work.js`, `openCreate`).
 *
 * Steps: Project → Template → Sheets → Review (added by `Wizard`; ✎ Period clarity: there is no Period step — "one document
 * per object, all months inside").
 *
 * ✎ B74 P4 (D-576, human decision 13.11): a "year · object" project holds documents of SEVERAL templates, so the
 * Template step is back — but what is chosen is the project's TEMPLATE (`GET /projects/{id}/templates`), not a version: the version is
 * still determined by the project (V-12, V-11) and is shown in the step and in the summary. A single template is chosen at once, but the step
 * stays visible (the person sees which template the document is created from). Sheets — `document-template?templateId=`,
 * the create request carries `templateId`.
 *
 * ⛔ The action was missing from the UI: the guard considered `POST /documents` reachable because the
 * client READS `GET /documents` via the same address (`A7-42`).
 *
 * ⛔ The server validates sheet composition by `SheetGroupRule` (`FR-3.2`); here there is a
 * live warning, and the person sees the composition in the summary BEFORE creation ("N of M").
 * By default all sheets returned by the server are included (mockup: "All are included by
 * default") — `RequiresAll`/`RequiresOne` does not violate the full composition.
 *
 * ⛔ Sheets come ONLY from the `GET /projects/{id}/document-template` response: the server
 * does not return sheets the user cannot see (hidden sheet, P1), and the
 * client does not draw anything in on its own.
 *
 * ⚠ The selection lives in this component, not in the wizard's `data`: the queries
 * depend on the project (template, calendar), and query hooks must live here.
 * `Wizard` provides the steps, validation, error banner and summary.
 */

// ⚠ Straight from the schema: `api/types.ts` is a shared file.
type DocumentTemplateDto = components['schemas']['DocumentTemplateDto'];

/** ✎ fx-live-leftovers AC-1: 409 ECR-TMPL-0409 templateArchived — the project template is archived, no new documents can be created from it. */
export function isTemplateArchivedRefusal(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-TMPL-0409' &&
    error.problem.extensions2?.['messageKey'] === 'err.ECR-TMPL-0409.templateArchived'
  );
}

/** There is no wizard data: state is below, in the component (see the header). */
type NoData = Record<string, never>;
const NoInitialData: NoData = {};

export function CreateDocumentModal({
  opened,
  onClose,
  preferredPeriodKey = null,
}: {
  opened: boolean;
  onClose: () => void;
  /**
   * ✎ Period clarity (human 07.11, item e): there is no "Period" step any more — the document covers the whole year (the server does not
   * accept a period). The month chosen in the list only determines which month the document opens on after creation.
   */
  preferredPeriodKey?: number | null;
}): JSX.Element {
  const queryClient = useQueryClient();
  const navigate = useNavigate();

  // ⛔ T2-06: the dialog is mounted ALREADY open (lazy chunk + `creatingRequested &&` on the page), and
  // Mantine `useFocusReturn` remembers the element only on the TRANSITION of `opened` false → true. Without a transition
  // the first close (Esc) left focus on `BODY`. So the wizard is first mounted closed and
  // opened by the next render, while focus is still on the button.
  const [armed, setArmed] = useState(false);
  useEffect(() => {
    setArmed(true);
  }, []);

  // ✎ A-18: the PERSON's choice; `projectId` below is either that or the only active project (preselected).
  const [pickedProjectId, setProjectId] = useState<string | null>(null);

  // ✎ B74 P4: the project template chosen by the person; `null` — not chosen yet (a single template is substituted below).
  const [pickedTemplateId, setPickedTemplateId] = useState<string | null>(null);

  // `null` — default composition (all sheets from the server response); an array — the person's choice.
  const [pickedSheets, setPickedSheets] = useState<number[] | null>(null);

  // ⛔ Optional: `BusinessKey` stays a unique technical key regardless of the name.
  const [name, setName] = useState<LocalizedValue>({});

  // ⚠ Reset on every open — like the `Wizard` data itself: a previous
  // choice left in the fields is the quietest way to create a document for the wrong project.
  useEffect(() => {
    if (!opened) return;

    setProjectId(null);
    setPickedTemplateId(null);
    setPickedSheets(null);
    setName({});
  }, [opened]);

  const projects = useQuery({
    ...projectsQuery,
    enabled: opened,
  });

  /*
   * ✎ A-18 (tester 06.12): "the only project is not preselected". The only active project is chosen at once (like the only
   * template below): there is no choice, yet the step is still visible. The "Discard?" question counts only the person's choice (`hasInput`).
   */
  const activeProjects = (projects.data?.items ?? []).filter((project) => project.status === 'Active');
  const onlyProject = activeProjects.length === 1 && activeProjects[0] !== undefined ? String(activeProjects[0].id) : null;
  const projectId = pickedProjectId ?? onlyProject;

  /*
   * ✎ B74 P4: templates of the CHOSEN project — only they are offered in the Template step (a template outside the project the server
   * rejects anyway: `422 err.ECR-DOC-0422.templateNotInProject`).
   */
  const projectTemplates = useQuery({
    queryKey: projectTemplatesKey(Number(projectId)),
    queryFn: () => fetchProjectTemplates(Number(projectId)),
    enabled: opened && projectId !== null,
  });

  // ✎ fx-live-leftovers-2 (AC-1): an archived template is not offered — creation on it would fail anyway with
  // `ECR-TMPL-0409` (live: T401 gave a raw GUID and Retry). `=== true`: an older server without the field — as before.
  const templateRows = (projectTemplates.data ?? []).filter((row) => row.isArchived !== true);

  /*
   * ⚠ We read the failure HERE, in the component render, not only in the step's `render`: React Query re-renders the component only
   * for the properties it has read (tracked props), while the step's `render` is called by `Wizard` later. Until (B74)
   * the failure was "revealed" by outside re-renders of the project documents query; without that the failure banner did not appear.
   */
  const templatesError = projectTemplates.error;

  // The project's only template is chosen at once (the step is still visible); the person's choice — only among this project's templates.
  const templateId =
    pickedTemplateId !== null && templateRows.some((row) => String(row.templateId) === pickedTemplateId)
      ? pickedTemplateId
      : templateRows.length === 1 && templateRows[0] !== undefined
        ? String(templateRows[0].templateId)
        : null;

  const templateRow = templateRows.find((row) => String(row.templateId) === templateId) ?? null;

  /*
   * ✎ Pass2 item 4 (human pass 07.11, P3): repeated creation gave a second document without a word — the wizard
   * WARNS, showing the existing document (`listDocuments`).
   * ✎ B74 (human 24.11, live: "why do I see this and what for?"): a "year · object" project holds documents of SEVERAL
   * templates (D-576), so "the project already has a document" on the Project step was noise — a document of another template says nothing
   * about the new one. The warning is only about a document of the CHOSEN template of this project: the list is queried when
   * the project template's `documentCount` > 0, and filtered by the template code (`templateCode`, B109).
   * ⚠ "One document per project" is a TEMPLATE flag (B151, `409 ECR-DOC-4092 documentExistsForTemplate`,
   * `ProjectTemplateDto.singleDocumentPerProject`): a flagged template with a document blocks Next (`singleBlocked` below),
   * a template without the flag the server allows a second time — Next is available, the text just does not invite "create another".
   * ⚠ The key is under `['documents', …]`: creation invalidates it together with the list.
   */
  const templateCode = templateRow?.templateCode ?? null;
  const existing = useQuery({
    queryKey: ['documents', 'create-existing', projectId, templateCode],
    queryFn: () => listDocuments({ periodKey: null, projectId: Number(projectId), templateCode }),
    enabled:
      opened && projectId !== null && templateRow !== null && templateRow.singleDocumentPerProject && templateRow.documentCount > 0,
  });

  // ✎ b74-no-advisory (human 25.11): the warning is only for a template with the "one document per project" flag; without the flag — no banner at all.
  const existingDocs =
    templateRow !== null && templateRow.singleDocumentPerProject && templateRow.documentCount > 0 ? (existing.data?.items ?? []) : [];
  const firstExisting = existingDocs[0] ?? null;

  const template = useQuery({
    queryKey: ['projects', Number(projectId), 'document-template', templateId],
    queryFn: () =>
      apiFetch<DocumentTemplateDto>(
        `/api/v1/projects/${projectId ?? ''}/document-template?templateId=${templateId ?? ''}`,
      ),
    enabled: opened && projectId !== null && templateId !== null,
  });

  // ⚠ Same for the template composition failure: read here, it is tracked (see `templatesError`).
  const templateError = template.error;
  const versionId = template.data?.templateVersionId ?? null;
  const available = template.data?.sheets ?? [];
  const sheets = pickedSheets ?? available.map((sheet) => sheet.id);

  const projectCode =
    projects.data?.items.find((project) => String(project.id) === projectId)?.code ?? null;

  const sheetLabel = (sheet: (typeof available)[number]): string =>
    `${localized(sheet.nameL10n) || sheet.code} (${sheet.code})`;

  // ⛔ Directive "live warning about SheetGroupRule violations": does not block — the server
  // stays the last line of truth.
  const violations = groupRuleViolations(template.data, sheets);

  /*
   * ⛔ B145: one submission per wizard opening. The server accepts duplicate documents (it issues the key itself), so
   * every extra `POST` is an extra document, and `create.isPending` alone is not enough for a single request:
   *   - after the server response the call's `onSuccess` still awaits the list refetch (`invalidateQueries`):
   *     the mutation is no longer `isPending`, the wizard is still OPEN, and an active "Create" sent a second `POST`;
   *   - after `onClose` the wizard stays ~200 ms in the DOM (closing animation) — the same;
   *   - two clicks before the first re-render are not stopped by the button's busy state at all.
   * So — a flag: set by the click, cleared only by a server failure (the person fixes and retries) and
   * by a new opening. `created` keeps the button busy from success until close: an active button that does
   * nothing is a puzzle.
   */
  const creating = useRef(false);
  const [created, setCreated] = useState(false);

  useEffect(() => {
    if (!opened) return;

    creating.current = false;
    setCreated(false);
  }, [opened]);

  const create = useMutation({
    // ⛔ N3-05: the failure is shown by the wizard (banner in the Review step via `api.fail` in the per-call
    // `onError`). The global net (`queryClient.ts`) sees only `options.onError`/`meta.handled`,
    // so without the flag it added a second toast on top of the banner.
    meta: { handled: true },
    mutationFn: () =>
      apiFetch<DocumentIdResponse>('/api/v1/documents', {
        method: 'POST',
        body: JSON.stringify({
          projectId: Number(projectId),
          // ✎ B74 P4: the document is for the CHOSEN project template (the business key then carries the template code).
          templateId: Number(templateId),
          templateVersionId: Number(versionId),
          sheetDefIds: sheets,

          // ⚠ The field is omitted entirely, not sent as `undefined`
          // (`exactOptionalPropertyTypes`).
          ...(hasAnyText(name) ? { name } : {}),
        } satisfies CreateDocumentRequest),
      }),
  });

  /*
   * ⛔ The project list was assembled via `?? []`, so a server failure made
   * it empty and stayed silent: the person read it as "no active projects".
   */
  const sourceError = projects.error ?? null;

  /*
   * ✎ Pass2 item 5 (P3): Esc / ✕ / Cancel in the middle of the wizard silently lost the input. The selection lives here, not in the wizard's `data`
   * (see the header), so `Wizard` does not see "unsaved" — the question is asked by the document wizard itself when there is
   * something to lose (chosen project, changed sheet composition or name). An empty wizard closes at once.
   */
  const hasInput = pickedProjectId !== null || pickedTemplateId !== null || pickedSheets !== null || hasAnyText(name);
  const [discarding, setDiscarding] = useState(false);

  useEffect(() => {
    if (opened) setDiscarding(false);
  }, [opened]);

  const requestClose = (): void => {
    if (hasInput) setDiscarding(true);
    else onClose();
  };

  /** Open the existing document instead of creating another one (item 4). */
  const openExisting = async (documentId: number): Promise<void> => {
    onClose();
    await navigate(
      `/documents/${String(documentId)}` +
        (preferredPeriodKey === null ? '' : `?periodKey=${String(preferredPeriodKey)}`),
    );
  };

  /*
   * ✎ B74 (24.11): a "one document per project" template (B151, `singleDocumentPerProject`) with a document in this project —
   * Next is disabled, and the step's action is "Open <key>": the server would reject a second document anyway with `409 ECR-DOC-4092`.
   * The count is the project template's `documentCount` (it also counts documents invisible to the person, like the server); an invisible document is
   * a separate text without a key (another's document number is not disclosed, as in the 4092 details).
   */
  const limit = templateRow === null ? null : (templateRow.maxDocumentsPerProject ?? (templateRow.singleDocumentPerProject ? 1 : null));
  const singleBlocked = templateRow !== null && limit !== null && templateRow.documentCount >= limit;

  const hiddenSingleBanner =
    singleBlocked && firstExisting === null && existing.isSuccess ? (
      <Banner
        tone="warning"
        testId="create-existing-documents"
        title={t('documents.createExistsTitle')}
        text={t('documents.createExistsSingleHidden')}
      />
    ) : null;

  const existingBanner =
    firstExisting === null ? hiddenSingleBanner : (
      <Banner
        tone="warning"
        testId="create-existing-documents"
        title={t('documents.createExistsTitle')}
        text={
          singleBlocked
            ? limit === 1
              ? t('documents.createExistsSingleText', { key: firstExisting.businessKey })
              : t('documents.createLimitText', { limit: limit ?? 0, key: firstExisting.businessKey })
            : t('documents.createExistsText', { key: firstExisting.businessKey })
        }
        actions={[
          {
            label: t('documents.createExistsOpen', { key: firstExisting.businessKey }),
            onClick: () => void openExisting(firstExisting.id),
          },
          ...(existingDocs.length > 1 || (existing.data?.nextCursor ?? null) !== null
            ? [
                {
                  label: t('documents.createExistsShowAll'),
                  onClick: () => {
                    onClose();
                    // The document list is route `/`; the project filter is `?projectId=` (`documentListFilters`).
                    void navigate(`/?projectId=${String(projectId)}`);
                  },
                  variant: 'subtle' as const,
                },
              ]
            : []),
        ]}
      />
    );

  const steps: WizardStep<NoData>[] = [
    {
      id: 'project',
      label: t('documents.project'),
      hint: t('documents.createProjectHint'),
      canNext: () => projectId !== null,
      nextBlockedReason: () => t('periods.pickProject'),
      render: () => (
        <Stack gap="xs">
          {sourceError !== null && (
            <ErrorAlert error={sourceError} onRetry={() => void projects.refetch()} />
          )}

          <Select
            label={t('documents.project')}
            placeholder={t('periods.pickProject')}
            required
            // ⛔ Active only: in a draft the periods are closed (`A7-25`).
            data={activeProjects.map((project) => ({ value: String(project.id), label: project.code }))}
            value={projectId}
            onChange={(value) => {
              setProjectId(value);

              // Templates and sheets belong to the project: a selection left over from the previous one would send
              // identifiers from another structure to the server.
              setPickedTemplateId(null);
              setPickedSheets(null);
            }}
          />

          <LocalizedInput
            label={t('documents.name')}
            description={t('documents.nameHint')}
            value={name}
            onChange={setName}
          />
        </Stack>
      ),
    },
    {
      // ✎ B74 P4 (D-576): the new document's template — only templates of the chosen project.
      id: 'template',
      label: t('documents.template'),
      hint: t('documents.createTemplateStep'),
      // ✎ B74: a flagged template with a document — no way forward, only "Open <key>" in the step banner.
      canNext: () => templateId !== null && versionId !== null && !singleBlocked,
      render: () => (
        <Stack gap="xs">
          {templatesError !== null && (
            <ErrorAlert error={templatesError} onRetry={() => void projectTemplates.refetch()} />
          )}

          <Select
            label={t('documents.template')}
            required
            data={templateRows.map((row) => {
              const rowName = localized(row.templateNameL10n);

              return {
                value: String(row.templateId),
                label: rowName.length > 0 ? `${row.templateCode} · ${rowName}` : row.templateCode,
              };
            })}
            value={templateId}
            allowDeselect={false}
            onChange={(value) => {
              setPickedTemplateId(value);

              // Sheets belong to the template: the composition of another template cannot be assembled from this selection.
              setPickedSheets(null);
            }}
          />

          {/* ⚠ Failure in a separate banner: without it "no permission", an archived template (`ECR-TMPL-0409`) or a template
              outside the project (`ECR-DOC-0422`) would look like a template without sheets. */}
          {/* ✎ fx-live-leftovers AC-1: an archived template — a human explanation without code, correlation id and "Retry"
              (retry will not help: the template will not return from the archive by itself); other failures — as they were. */}
          {templateError !== null && isTemplateArchivedRefusal(templateError) && (
            <Banner
              tone="warning"
              testId="create-template-archived"
              title={t('documents.createTemplateArchivedTitle')}
              text={problemText(templateError).detail ?? t('documents.createTemplateArchivedText')}
            />
          )}
          {templateError !== null && !isTemplateArchivedRefusal(templateError) && (
            <ErrorAlert error={templateError} onRetry={() => void template.refetch()} />
          )}

          {template.data !== undefined && (
            <KeyValue
              items={[
                {
                  label: t('documents.version'),
                  value: `${template.data.templateCode} · v${template.data.version}`,
                  hint: t('documents.createTemplateHint'),
                },
              ]}
            />
          )}

          {/* ✎ B74: "document already exists" — only about the CHOSEN template, so its place is here, not on the Project step. */}
          {existingBanner}
        </Stack>
      ),
    },
    {
      id: 'sheets',
      label: t('documents.sheets'),
      hint: t('documents.createSheetsHint'),
      validate: () =>
        sheets.length === 0
          ? { message: t('documents.createNoSheets'), focus: 'input[type="checkbox"]' }
          : null,
      render: () => (
        <Stack gap="xs">
          <Text size="xs" c="dimmed">
            {t('documents.sheetsHint')}
          </Text>

          {available.map((sheet) => (
            <Checkbox
              key={sheet.id}
              label={sheetLabel(sheet)}
              checked={sheets.includes(sheet.id)}
              onChange={(event) => {
                // ⛔ `checked` is read IMMEDIATELY: React nulls `event.currentTarget` after
                // the handler, and the updater under `StrictMode` is called twice.
                const checked = event.currentTarget.checked;

                setPickedSheets(
                  checked ? [...sheets, sheet.id] : sheets.filter((id) => id !== sheet.id),
                );
              }}
            />
          ))}

          {violations.length > 0 && (
            <Stack gap="xs" mt="xs" data-testid="create-group-violations">
              {violations.map((message) => (
                <Text key={message} size="sm" c="statusError">
                  {message}
                </Text>
              ))}
            </Stack>
          )}
        </Stack>
      ),
    },
  ];

  const included = available.filter((sheet) => sheets.includes(sheet.id));

  // ✎ P-1129-ACCESS (AC-7): the server refused because of the limit — existing documents the person can see are opened from here. A reader
  // of owner mode sees and counts no foreign ones, so `singleBlocked` does not stop them: the final word is the server's.
  const limitLinks = limitRefusalDocuments(create.error);

  return (
    <>
    <Wizard<NoData>
      opened={opened && armed}
      title={t('documents.create')}
      initialData={NoInitialData}
      steps={steps}
      labels={{ back: t('wizard.back'), next: t('wizard.next'), review: t('wizard.review') }}
      applyLabel={t('documents.createApply')}
      isApplying={create.isPending || created}
      summary={() => (
        <Stack gap="xs">
        {limitLinks !== null && (
          <Banner
            tone="warning"
            testId="create-limit-refused"
            title={t('documents.createLimitTitle')}
            text={limitLinks.length === 0 ? t('documents.createLimitHidden') : t('documents.createLimitOpen')}
            actions={limitLinks.map((id) => ({
              label: t('documents.createLimitOpenOne', { id }),
              onClick: () => void openExisting(id),
            }))}
          />
        )}
        <KeyValue
          items={[
            { label: t('documents.project'), value: projectCode },
            // ✎ B74 P4 (D-576): the template — under its own label "Template"; the version — a separate row.
            {
              label: t('documents.template'),
              value: template.data === undefined ? null : template.data.templateCode,
              mono: true,
            },
            {
              label: t('documents.version'),
              value: template.data === undefined ? null : `v${template.data.version}`,
            },
            {
              label: t('documents.sheets'),
              value: t('documents.createSheetsCount', {
                included: included.length,
                total: available.length,
              }),
              hint: included.map((sheet) => localized(sheet.nameL10n) || sheet.code).join(' · '),
            },
            { label: t('documents.name'), value: hasAnyText(name) ? localized({ values: name }) : null },
          ]}
        />
        </Stack>
      )}
      // ✎ Pass2 item 4 / ✎ B74: the summary before creation also says that a document of the CHOSEN template already exists in the project.
      reviewText={
        firstExisting === null
          ? t('documents.createReviewText')
          : `${t('documents.createReviewText')} ${t('documents.createExistsReview', { key: firstExisting.businessKey })}`
      }
      onApply={(_data, api) => {
        // ⛔ B145: one submission per opening (see `creating` above).
        if (creating.current) return;
        creating.current = true;

        create.mutate(undefined, {
          onSuccess: async (result) => {
            setCreated(true);
            await queryClient.invalidateQueries({ queryKey: ['documents'] });

            // ⚠ Not `api.close()`: that is the wizard's same `onClose`, i.e. `requestClose` with the "Discard?" question —
            // after creation there is nothing to lose.
            onClose();
            showDone(t('documents.created'));

            // Open the document at once: otherwise the person looks for it in the list by
            // a business key they have not seen yet.
            // ✎ Period clarity: the document is for the whole year; it opens on the month chosen in the list, and without
            // one — on the current month (`DocumentPage`).
            await navigate(
              `/documents/${result.documentId}` +
                (preferredPeriodKey === null ? '' : `?periodKey=${String(preferredPeriodKey)}`),
            );
          },

          // ⚠ A failure (composition violation, 403, 409) — a banner in the Review step, without losing
          // the input: "Back" leads to the sheets where it can be fixed.
          onError: (error) => {
            creating.current = false;
            const shown = problemText(error);
            api.fail(shown.detail === null ? shown.title : `${shown.title}: ${shown.detail}`);
          },
        });
      }}
      onClose={requestClose}
      // ⚠ The wizard’s `dirty` never becomes `true` here (the selection lives in this component, `update` is not called),
      // so the "Discard?" question is asked by `requestClose` above (✎ Pass2 item 5), not by this callback.
      onExitUnsaved={() => true}
    />

    {/* ✎ Pass2 item 5: in-page confirmation (not `window.confirm`) — the same `ConfirmModal` as in
        `BindingWizard`/`AddTableWizard`. "Keep editing" keeps the wizard with the input. */}
    <ConfirmModal
      opened={opened && discarding}
      title={t('documents.createDiscardTitle')}
      text={t('documents.createDiscardText')}
      verb={t('documents.createDiscardVerb')}
      cancelLabel={t('documents.createKeepEditing')}
      onConfirm={() => {
        setDiscarding(false);
        onClose();
      }}
      onClose={() => setDiscarding(false)}
    />
    </>
  );
}

/**
 * Documents from the template limit failure (`409 ECR-DOC-4092`): `existingDocumentIds` (limit > 1) or `existingDocumentId`
 * (one per project, B151) — the server names only those visible to the person. `null` — this is not a limit failure.
 */
export function limitRefusalDocuments(error: unknown): readonly number[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-DOC-4092') return null;
  const details = error.problem.extensions2 ?? {};
  const many = details['existingDocumentIds'];
  const ids = Array.isArray(many) ? many : [details['existingDocumentId']];

  return ids.map(Number).filter((id) => Number.isSafeInteger(id) && id > 0);
}
