import { Suspense, useState, type JSX } from 'react';
import { Button, Group, Modal, NumberInput, Stack } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateCard } from '@/api/types';
import {
  archiveTemplate,
  dependentWorkCount,
  renameTemplate,
  restoreTemplate,
  setTemplateDocumentLimit,
  setTemplateYearEditWindow,
} from '@/features/templates/templateApi';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { templateCardKey, useTemplateCard } from '@/features/templates/templateCardQuery';
import { toTemplateListRow } from '@/features/templates/templateListModel';
import { TemplateVersionsSection, useTemplateVersions } from '@/features/templates/TemplateVersionsSection';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { CodeText } from '@/shared/ui/CodeText';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { KeyValue } from '@/shared/ui/KeyValue';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { PageHeader, type HeaderAction } from '@/shared/ui/PageHeader';
import { useUrlState } from '@/shared/ui/useUrlState';
import { showApiError, showDone, showUndo } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { lazyPart } from '@/shared/ui/lazyPart';

/* ✎ B155: the "Approval" section — behind `import()`, like the other page panels (route budget). */
const ApprovalRouteSection = lazyPart(async () => ({
  default: (await import('@/features/approvalRoutes/ApprovalRouteSection')).ApprovalRouteSection,
}));

/**
 * Template card (`/admin/templates/:id`, step `UI-09` of directive #15 §4).
 *
 * ⛔ Before this page the route `/admin/templates/:id` existed in the registry but had
 * no LEAF: the bare path rendered an empty `Outlet`, and `templateApi.ts`
 * (`fetchTemplateCard`/`renameTemplate`/`archiveTemplate`/`restoreTemplate`)
 * had exactly one consumer in the whole tree — its own test. That is,
 * template archiving was implemented on both sides and unreachable from the product.
 *
 * ⛔ **There is no archive button until the dependents count has arrived.** This is not
 * a matter of render order: an action shown before the number for the sake of which it is
 * pressed is a blind decision (`templateApi.ts`: "the dependents counter
 * arrives in THE SAME response... the screen must not show the button earlier
 * than the number"). Both header actions live inside `card.data !== undefined`, and
 * that is why `PageHeader` receives them conditionally, rather than always drawing them with `disabled`:
 * an unavailable button says "you are not allowed", while here the truth is different — "not known yet".
 *
 * ⛔ **The code is not editable anywhere.** It is a business key referenced by projects
 * (`templates.codeHint`), and `templateApi.ts` deliberately has no action that
 * changes it. That is why it is shown with `CodeText`, not a `TextInput` with `readOnly`:
 * a locked field looks like a temporary obstacle, monospace text — like a
 * property of the object.
 *
 * ⚠ **Undo here is not a silent deception** — a rare case in which §6 itself
 * allows it: the server can go "back" with one action (`POST …/restore`), so the button
 * in the toast calls a real request, not draws a cancellation that will not happen. The form
 * is COMPENSATION (`notify.ts`: the action is already done, "back" reverses it), not
 * deferral: there is no point in keeping archiving suspended for eight seconds, since
 * it destroys nothing — existing documents keep working.
 *
 * ⚠ Dialog state is in the URL (`?dialog=rename|archive`, rule `L2`): both
 * the confirmation and the rename form survive a reload, and
 * a link to an open dialog can be sent to a colleague. A local `useState`
 * here would give two different sources of truth about the same thing.
 */
export function TemplateCardPage(): JSX.Element {
  const { id } = useParams();
  const templateId = Number(id);

  const queryClient = useQueryClient();
  const session = useSession();
  const card = useTemplateCard(templateId);

  const [dialog, setDialog] = useUrlState('dialog');

  /*
   * ⚠ `null` means "the form has not been touched yet", not "the name is empty": the draft
   * is seeded from the current name below. Without this distinction a dialog
   * opened directly by URL (`?dialog=rename` in a pasted link)
   * would show empty fields — i.e. would offer to erase the name to someone who
   * simply followed a link.
   */
  const [draft, setDraft] = useState<LocalizedValue | null>(null);
  // P-1129-ACCESS (AC-7): document limit draft; '' — no limit.
  const [limitDraft, setLimitDraft] = useState<number | ''>('');

  const editable = can(session.data, 'Template.Edit');

  /**
   * Updates the card with the server response and the neighboring template list.
   *
   * ⚠ The card is written with the RESPONSE (`setQueryData`), while the list is only
   * invalidated: the response to an action is already the fresh state of this very template,
   * while the list also carries other people's rows, which this response does not describe.
   */
  async function applyCard(updated: TemplateCard): Promise<void> {
    queryClient.setQueryData(templateCardKey(templateId), updated);
    await queryClient.invalidateQueries({ queryKey: queryKeys.templates.list() });
  }

  const restore = useMutation({
    mutationFn: () => restoreTemplate(templateId),
    onSuccess: async (updated) => {
      await applyCard(updated);
      showDone(t('templates.restored'));
    },
    onError: showApiError,
  });

  const archive = useMutation({
    mutationFn: () => archiveTemplate(templateId),
    onSuccess: async (updated) => {
      await applyCard(updated);

      /*
       * ⛔ "Back" is offered ONLY from here — from the success branch. Showing it
       * after a failure (`409 ECR-TMPL-0409`: template already archived) would mean
       * offering to undo an action that did not happen: on click the person would
       * send `POST …/restore` and bring back into circulation a template they themselves had
       * not archived.
       */
      void showUndo(
        t('templates.archived'),
        () => {
          restore.mutate();
        },
        undefined,
        t('templates.undo'),
      );
    },
    onError: showApiError,

    // ⚠ The dialog closes in both cases: the reason for failure is carried by the toast
    // (`showApiError` — server text with the code), and a confirmation left
    // hanging above it would hide exactly this text.
    onSettled: () => {
      setDialog(null);
    },
  });

  /*
   * ✎ P-1129-ACCESS (AC-7): document limit per project as a number. A refusal (`409 ECR-TMPL-0409` — some project already has more
   * documents) is carried by a toast with the server text; the dialog stays open — the number can be corrected.
   */
  const documentPolicy = useMutation({
    mutationFn: (limit: number | null) => setTemplateDocumentLimit(templateId, limit),
    onSuccess: async (updated) => {
      await applyCard(updated);
      setDialog(null);
      showDone(t('templates.documentPolicySaved'));
    },
    onError: showApiError,
  });

  /* ✎ b14 (D-579): "edit window = project year + offset" — the same endpoint, the B151 flag is passed as current. */
  const yearEditWindow = useMutation({
    mutationFn: ({ current, enabled }: { current: TemplateCard; enabled: boolean }) =>
      setTemplateYearEditWindow(current, enabled),
    onSuccess: async (updated) => {
      await applyCard(updated);
      showDone(t('templates.yearEditWindowSaved'));
    },
    onError: showApiError,
  });

  const rename = useMutation({
    mutationFn: (nameL10n: LocalizedValue) => renameTemplate(templateId, nameL10n),
    onSuccess: async (updated) => {
      await applyCard(updated);
      setDraft(null);
      setDialog(null);
      showDone(t('templates.renamed'));
    },
    onError: showApiError,
  });

  const data = card.data;
  const name = data === undefined ? '' : localized(data.nameL10n);

  /*
   * ⚠ Page heading: the template name, and until it exists — the name of the LEVEL
   * ("Template"), not an empty string. An empty `<h3>` is `empty-heading` in
   * axe and a silent landmark for a screen reader, which moves
   * focus to the heading after navigation (`PageHeader`).
   *
   * ⚠ A name empty in ALL languages is also possible (the server requires non-empty
   * only one, and the page does not know whether it is of that language) — then the code is shown:
   * it is always there and unambiguously names the template.
   */
  const heading = name.length > 0 ? name : (data?.code ?? t('templates.card'));

  const currentName: LocalizedValue = data?.nameL10n.values ?? {};
  const renameValue = draft ?? currentName;

  /*
   * ⛔ ONE switch for both header actions, and it includes `data !== undefined` —
   * i.e. "the card has arrived", and hence the dependents count has arrived too: it lives in
   * THE SAME response (`templateApi.ts`). `undefined`, not a button with
   * `disabled`: a blocked button says "you are not allowed", while the truth here is different —
   * "it is not yet known how much work depends on this template".
   *
   * ⚠ The condition is deliberately gathered in one place: while it stood twice, it could
   * be weakened in one of the copies without touching a single assertion.
   */
  /*
   * ✎ b4b (mockup `screens-templates.js`, template card): state badge next to the name,
   * main action "Continue draft vX" when a draft exists, and rename and
   * archive — in "More" (KIT §1.2). State — from versions: a published one exists —
   * Published, only a draft — Draft; archived template — Deprecated.
   */
  const versions = useTemplateVersions(templateId);
  const versionItems = versions.data?.items;
  const draftVersion = versionItems?.find((version) => version.status === 'Draft');
  // N4-04: state — from the same model as the list card (`toTemplateListRow`): archive → `Archived` (dictionary
  // `project`), otherwise Published → Draft → Deprecated. Previously archive was shown as "Deprecated" (version one),
  // and a template with only outdated versions had no badge at all.
  const templateState =
    data === undefined || versionItems === undefined
      ? undefined
      : toTemplateListRow(
          { id: data.id, code: data.code, versionCount: versionItems.length, documentCount: 0, isArchived: !data.isActive },
          versionItems,
        ).state;

  const documentPolicyLoading = usePendingLoading(documentPolicy.isPending);
  const showActions = data !== undefined && editable;

  const isActive = data?.isActive ?? true;

  const primary: HeaderAction | undefined =
    editable && draftVersion !== undefined
      ? {
          label: t('templates.continueDraft', { version: draftVersion.version }),
          href: `/admin/templates/${String(templateId)}/versions/${String(draftVersion.id)}`,
        }
      : undefined;

  const more: readonly HeaderAction[] | undefined = showActions
    ? [
        {
          label: t('templates.rename'),
          onClick: () => {
            setDraft(data?.nameL10n.values ?? {});
            setDialog('rename');
          },
        },
        {
          label: t('templates.documentLimit'),
          onClick: () => {
            setLimitDraft(data?.maxDocumentsPerProject ?? '');
            setDialog('limit');
          },
        },
        {
          label: data?.yearEditWindow === true ? t('templates.yearEditWindowOff') : t('templates.yearEditWindowOn'),
          onClick: () => {
            if (data !== undefined) {
              yearEditWindow.mutate({ current: data, enabled: !data.yearEditWindow });
            }
          },
        },
        isActive
          ? {
              label: t('templates.archive'),
              onClick: () => {
                setDialog('archive');
              },
            }
          : {
              label: t('templates.restore'),
              onClick: () => {
                restore.mutate();
              },
            },
      ]
    : undefined;

  return (
    <>
      {/*
       * ⛔ U-19: a separate "← Templates" under the header is gone. The breadcrumb
       * "Templates / <code>" (`routes.adminTemplateSection`,
       * `AppLayout`) already leads to the same place and sits one line above — two "back" links one
       * under the other forced a choice between identical actions.
       */}
      <PageHeader
        title={heading}
        meta={data !== undefined && !data.isActive ? t('templates.archivedHint') : undefined}
        back={{ label: t('nav.backToTemplates'), href: '/admin/templates' }}
        badge={
          templateState === undefined || templateState === null ? undefined : templateState === 'Archived' ? (
            <StatusBadge kind="project" state="Archived" />
          ) : (
            <StatusBadge kind="version" state={templateState} />
          )
        }
        primary={primary}
        more={more}
      />

      {/*
       * ⛔ `L10`: a failure is an `ErrorAlert` with the server reason, code and
       * "retry", not an empty card. The difference here is not theoretical: an empty
       * card with "rename" and "archive" buttons would offer to act
       * on a template that may not exist (`404 ECR-TMPL-0404`).
       *
       * ⚠ `skeleton="form"` — under the header a short list of "label → value"
       * pairs will appear, not a table.
       */}
      <AsyncBoundary
        isPending={card.isPending}
        error={card.error}
        data={data}
        skeleton="form"
        onRetry={() => void card.refetch()}
      >
        {(loaded) => (
          <Stack gap="md">
            <KeyValue
              items={[
                {
                  label: t('templates.code'),
                  value: <CodeText>{loaded.code}</CodeText>,
                  hint: t('templates.codeHint'),
                },
                {
                  /*
                   * ⛔ ONE number — the sum of works that rely on the template
                   * (`dependentWorkCount`). Versions are deliberately not included:
                   * they belong to the template itself, and the question before
                   * archiving is "how much of SOMEONE ELSE'S work relies on it".
                   */
                  label: t('templates.dependentWork'),
                  value: String(dependentWorkCount(loaded)),
                  hint: t('templates.dependentBreakdown', {
                    projects: loaded.dependents.projects,
                    documents: loaded.dependents.documents,
                  }),
                },
                {
                  // B151 / P-1129-ACCESS (AC-7): how many documents of a template can be in one project (= project year).
                  label: t('templates.documentsPerProject'),
                  value:
                    loaded.maxDocumentsPerProject == null
                      ? t('templates.documentsPerProjectMany')
                      : t('templates.documentsPerProjectLimit', { limit: loaded.maxDocumentsPerProject }),
                  hint: t('templates.documentsPerProjectHint'),
                },
                {
                  // ✎ b14 (D-579): until when the yearly document data of the template is editable in a monthly project.
                  label: t('templates.yearEditWindow'),
                  value: loaded.yearEditWindow
                    ? t('templates.yearEditWindowProjectYear')
                    : t('templates.yearEditWindowPeriodState'),
                  hint: t('templates.yearEditWindowHint'),
                },
              ]}
            />

            {/* ⛔ U-19: template versions with a link to each one's structure —
                previously the structure editor could be reached only back
                through the template list. */}
            <TemplateVersionsSection
              templateId={templateId}
              editable={editable}
              newVersionIsPrimary={draftVersion === undefined}
              {...(data === undefined ? {} : { templateCode: data.code })}
            />

            {/* ✎ B155 (variant C): template approval route in all projects — read with Template.View, change with
                Template.Edit (`canEdit` comes from the server). */}
            {(editable || can(session.data, 'Template.View')) && (
              <Suspense fallback={null}>
                <ApprovalRouteSection
                  id="template"
                  title={t('approvalRoutes.title')}
                  hint={t('approvalRoutes.templateHint')}
                  scope={{ kind: 'template', templateId }}
                />
              </Suspense>
            )}
          </Stack>
        )}
      </AsyncBoundary>

      {/*
       * ⛔ The confirmation is mounted only together with the card: the dialog title
       * must carry the object's NAME (`L6`), and before the response arrives it
       * does not exist — a dialog "Archive „“?" is worse than its absence.
       */}
      {data !== undefined && (
        <ConfirmModal
          opened={dialog === 'archive'}
          title={t('templates.archiveTitle', { name: heading })}
          text={t('templates.archiveText')}
          consequences={[
            t('templates.archiveDependents', { count: dependentWorkCount(data) }),
            { text: t('templates.archiveNote'), note: true },
          ]}
          verb={t('templates.archive')}
          isPending={archive.isPending}
          onConfirm={() => archive.mutate()}
          onClose={() => setDialog(null)}
        />
      )}

      <Modal opened={dialog === 'limit'} onClose={() => setDialog(null)} title={t('templates.documentLimit')}>
        <NumberInput
          label={t('templates.documentLimitLabel')}
          description={t('templates.documentLimitHint')}
          value={limitDraft}
          onChange={(value) => setLimitDraft(typeof value === 'number' ? value : '')}
          min={1}
          max={10_000}
          allowDecimal={false}
          allowNegative={false}
          data-autofocus
        />
        <Group justify="flex-end" mt="md" gap="xs">
          <Button variant="default" onClick={() => setDialog(null)}>
            {t('common.cancel')}
          </Button>
          <Button
            loading={documentPolicyLoading}
            disabled={limitDraft !== '' && limitDraft < 1}
            onClick={() => {
              if (dialog !== 'limit' || documentPolicy.isPending) return;

              documentPolicy.mutate(limitDraft === '' ? null : limitDraft);
            }}
          >
            {t('common.save')}
          </Button>
        </Group>
      </Modal>

      <Modal
        opened={dialog === 'rename'}
        onClose={() => {
          setDraft(null);
          setDialog(null);
        }}
        title={t('templates.rename')}
      >
        {/* ⚠ The code is absent from this form — and this is not an omission but the requirement itself:
            a business key cannot be changed, and a field the server would
            reject anyway is worse than its absence. */}
        <LocalizedInput
          label={t('templates.name')}
          description={t('templates.nameHint')}
          value={renameValue}
          onChange={setDraft}
        />

        <Group justify="flex-end" mt="md" gap="xs">
          <Button
            variant="default"
            onClick={() => {
              setDraft(null);
              setDialog(null);
            }}
          >
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!hasAnyText(renameValue)}
            loading={rename.isPending}
            onClick={() => {
              // ⛔ B145b: a dialog that has closed (still ~200 ms in the DOM) and a request in flight do not rename a second time. Probe:
              // the draft is already reset, the value falls back to the card name, the button is active — the second click sent a second
              // `PUT /templates/{id}` with the current name.
              if (dialog !== 'rename' || rename.isPending) return;

              rename.mutate(renameValue);
            }}
          >
            {t('common.save')}
          </Button>
        </Group>
      </Modal>
    </>
  );
}
