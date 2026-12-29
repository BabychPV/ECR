import { Fragment, Suspense, useState, type JSX, type ReactNode } from 'react';
import { Badge, Button, Group, Modal, Select, Stack, Switch, Table, Text, VisuallyHidden } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodPolicyDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { templatesListQuery, templateVersionsQuery } from '@/features/templates/templateQueries';
import { versionsOfTemplatesQuery } from '@/features/templates/versionsOfTemplates';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { CodeText } from '@/shared/ui/CodeText';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { showDone } from '@/shared/ui/notify';
import {
  attachProjectTemplate,
  detachProjectTemplate,
  fetchProjectTemplates,
  invalidateProjectTemplates,
  projectTemplatesKey,
  type ProjectTemplateDto,
} from './projectTemplatesApi';
import { dayText, ruleKindOf, ruleLabel, windowLastDay } from './windowModel';
import { lazyPart } from '@/shared/ui/lazyPart';

/* ✎ project-window: the rule editor is behind `import()`: needed only after clicking "Rule". */
const TemplateRuleEditor = lazyPart(async () => ({
  default: (await import('./TemplateRuleEditor')).TemplateRuleEditor,
}));

/**
 * ✎ project-window (stage 2, §5.3): the template rule in the project on a table row — what is needed from the project to
 * show and edit it.
 */
export interface ProjectTemplateRules {
  /** Effective project window offset — the ceiling of the template's own offset. */
  readonly projectOffsetDays: number;
  /** Site time zone: the end of the template window is shown as its date. */
  readonly timeZoneId: string;
  /** Monthly project (for a row from an older server without `ruleKind`). */
  readonly monthlyProject: boolean;
  /** `Project.Manage` + the Manage grant and a non-archived project. */
  readonly canEdit: boolean;
}

/**
 * Why the row cannot be detached — or `null` if it can.
 *
 * ⚠ Only what is obvious from the row itself: the primary template and a template with documents. The rest (own approval route,
 * archived project, race with a new document) is told by the server — with a `409 ECR-PRD-0409` refusal carrying the reason key.
 */
export function detachBlockedReason(row: ProjectTemplateDto): string | null {
  if (row.isPrimary) return t('err.ECR-PRD-0409.primaryTemplate', { templateCode: row.templateCode });
  if (row.documentCount > 0) return t('projects.templates.detachBlockedDocuments');

  return null;
}

/**
 * Initial version to attach — the latest PUBLISHED one (by `publishedAt`, on a tie — the larger `id`).
 *
 * ⚠ Deliberately not an import of `latestPublishedVersionId` from `CreateProjectModal`: that module is a lazy chunk of the create
 * dialog, and a static import would pull it into the Settings tab (route budget `D-132`).
 */
function latestPublished(versions: ReadonlyArray<{ id: number; status: string; publishedAt: string | null }>): string | null {
  let best: { id: number; at: number } | null = null;
  for (const version of versions) {
    if (version.status !== 'Published') continue;
    const parsed = version.publishedAt === null ? Number.NaN : Date.parse(version.publishedAt);
    const at = Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed;
    if (best === null || at > best.at || (at === best.at && version.id > best.id)) best = { id: version.id, at };
  }

  return best === null ? null : String(best.id);
}

/**
 * ✎ 24.11 (human decision "One template table"): what the Templates tab adds to a template row — an approval
 * column, an "exception" action next to "Detach" and an editor expanded under the row. Data — its own extension query
 * (`GET /projects/{id}/template-routes`), matched to the row by `templateId`.
 */
export interface ProjectTemplateExtension {
  /** Header of the extra column. */
  readonly header: string;
  /** Column content for a template. */
  readonly cell: (row: ProjectTemplateDto) => ReactNode;
  /** Row action (before "Detach"). */
  readonly action: (row: ProjectTemplateDto) => ReactNode;
  /** Full-table-width row under the template; `null` — none. */
  readonly expansion: (row: ProjectTemplateDto) => ReactNode;
}

/**
 * ✎ B74 P4 (D-576, human decision 13.11): project settings → "Templates". A "year · object" project holds
 * documents of SEVERAL templates: a table (code and name, version, documents, "Primary" mark), "Add template" (a template
 * and its published version) and "Detach" with confirmation.
 *
 * ⛔ "Detach" is unavailable for the primary template and for a template with documents — with a hint why; a server refusal
 * (template route, archived project, race) is shown by a banner with the catalog text (`messageKey`), not silence.
 *
 * ⚠ `readOnly` — an archived project or no `Project.Manage` + the Manage grant (like the other Settings tab actions):
 * then only the list, without actions.
 */
export function ProjectTemplatesSection({
  projectId,
  readOnly,
  toolbar,
  extension,
  rules,
}: {
  readonly projectId: number;
  readonly readOnly: boolean;
  /** ✎ 24.11 "One template table": a row above the table (the project's approval route for all templates). */
  readonly toolbar?: ReactNode;
  /** ✎ 24.11: the approval column, the "exception" action and the editor row under a template — in THIS table, not a second one. */
  readonly extension?: ProjectTemplateExtension | undefined;
  /** ✎ project-window: the template rule column and the "Rule" action with the editor. Without the prop there is no column. */
  readonly rules?: ProjectTemplateRules | undefined;
}): JSX.Element {
  const queryClient = useQueryClient();

  const templates = useQuery({
    queryKey: projectTemplatesKey(projectId),
    queryFn: () => fetchProjectTemplates(projectId),
  });

  const [attaching, setAttaching] = useState(false);
  const [templateId, setTemplateId] = useState<string | null>(null);
  const [versionId, setVersionId] = useState<string | null>(null);
  const [versionTouched, setVersionTouched] = useState(false);

  const [detaching, setDetaching] = useState<ProjectTemplateDto | null>(null);
  // ✎ fx-live-leftovers-2 (AC-1): archived templates are behind a toggle, hidden by default.
  const [showArchived, setShowArchived] = useState(false);
  const [detachError, setDetachError] = useState<unknown>(null);

  // ✎ project-window: the row whose rule is being edited; the editor is mounted on first opening and stays.
  const [ruleRow, setRuleRow] = useState<ProjectTemplateDto | null>(null);
  const [ruleOpened, setRuleOpened] = useState(false);
  // Code of the monthly rule's offset set — from the policy list; read only when such a rule exists.
  const hasMonthlyRule = rules !== undefined && (templates.data ?? []).some((row) => row.ruleKind === 'Monthly');
  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: hasMonthlyRule,
  });
  const policyCode = (id: number | null | undefined): string | undefined =>
    (policies.data ?? []).find((policy) => policy.id === id)?.code;

  // Template catalog and versions — the same query descriptions as in the create-project dialog (`templateQueries.ts`).
  const catalog = useQuery({ ...templatesListQuery, enabled: attaching });
  const versions = useQuery({
    ...templateVersionsQuery(templateId === null ? undefined : Number(templateId)),
    enabled: attaching && templateId !== null,
  });

  const attachedIds = new Set((templates.data ?? []).map((row) => row.templateId));
  // ⚠ The server will not attach an archived template (`ECR-TMPL-0409`), and an already attached one — `templateAlreadyAttached`.
  const candidates = (catalog.data?.items ?? []).filter((template) => !template.isArchived && !attachedIds.has(template.id));
  // ✎ B74 UX: as in "New project" (`CreateProjectModal`) and the document wizard — only templates with a PUBLISHED
  // version are offered: a template with only a draft left the required "Version" field empty without explanation. Versions are the same pool
  // (`versionsOfTemplatesQuery`, key `versionsOf(id)`) as in the create-project dialog.
  const publishedOf = useQuery({
    ...versionsOfTemplatesQuery(queryClient, candidates.map((template) => template.id)),
    enabled: attaching && candidates.length > 0,
  });
  const templateOptions = candidates
    .filter((_, index) => (publishedOf.data?.[index]?.items ?? []).some((version) => version.status === 'Published'))
    .map((template) => {
      const name = localized(template.nameL10n);

      return { value: String(template.id), label: name.length > 0 ? `${template.code} · ${name}` : template.code };
    });

  const versionItems = versions.data?.items ?? [];
  const versionOptions = versionItems
    .filter((version) => version.status === 'Published')
    .map((version) => ({ value: String(version.id), label: version.version }));
  const effectiveVersionId = versionTouched ? versionId : (versionId ?? latestPublished(versionItems));

  const resetAttach = (): void => {
    setTemplateId(null);
    setVersionId(null);
    setVersionTouched(false);
  };

  const attach = useMutation({
    // ⚠ The refusal is shown by the dialog itself (banner below) — the global toast net adds nothing.
    meta: { handled: true },
    mutationFn: (target: number) => attachProjectTemplate(projectId, target),
    onSuccess: async () => {
      await invalidateProjectTemplates(queryClient, projectId);
      setAttaching(false);
      resetAttach();
      showDone(t('projects.templates.attached'));
    },
  });

  // FR-14.26: the spinner only if the request is delayed (no flicker on a fast response).
  const attachLoading = usePendingLoading(attach.isPending);

  const detach = useMutation({
    meta: { handled: true },
    mutationFn: (target: number) => detachProjectTemplate(projectId, target),
    onSuccess: async () => {
      setDetaching(null);
      await invalidateProjectTemplates(queryClient, projectId);
      showDone(t('projects.templates.detached'));
    },
    onError: (error) => {
      // Banner above the table: a refusal states the reason (documents, route, primary template) with the catalog text.
      setDetaching(null);
      setDetachError(error);
    },
  });

  // ✎ 24.11: the actions column — "Detach" (manages the project) and/or the extension action (route "exception").
  const editsRules = rules?.canEdit === true;
  const hasActions = !readOnly || extension !== undefined || editsRules;
  const columnCount = 3 + (rules === undefined ? 0 : 1) + (extension === undefined ? 0 : 1) + (hasActions ? 1 : 0);

  return (
    <Stack gap="xs" data-project-templates="">
      <Text size="sm" c="dimmed">
        {t('projects.templates.hint')}
      </Text>

      {toolbar}

      {detachError !== null && <ErrorAlert error={detachError} />}

      {/* ✎ fx-live-leftovers-2 (AC-1): the toggle only when archived templates exist; `=== true` — an older server without the field. */}
      {(templates.data ?? []).some((row) => row.isArchived === true) && (
        <Switch
          size="sm"
          label={t('projects.templates.showArchived')}
          checked={showArchived}
          onChange={(event) => setShowArchived(event.currentTarget.checked)}
          data-testid="project-templates-show-archived"
        />
      )}

      <AsyncBoundary<ProjectTemplateDto[]>
        isPending={templates.isPending}
        error={templates.error}
        data={templates.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('projects.templates.empty')}
        skeleton="table"
        onRetry={() => void templates.refetch()}
      >
        {(everything) => {
          // The primary template stays visible even if archived: otherwise its documents and Detach are not visible (the "Archived" mark exists).
          const all = showArchived ? everything : everything.filter((row) => row.isArchived !== true || row.isPrimary);

          return (
          <Table.ScrollContainer minWidth={420}>
            <Table data-testid="project-templates" verticalSpacing="xs">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th scope="col">{t('projects.templates.template')}</Table.Th>
                  <Table.Th scope="col">{t('projects.templates.version')}</Table.Th>
                  <Table.Th scope="col">{t('projects.templates.documents')}</Table.Th>
                  {rules !== undefined && <Table.Th scope="col">{t('projects.rule.column')}</Table.Th>}
                  {extension !== undefined && <Table.Th scope="col">{extension.header}</Table.Th>}
                  {hasActions && (
                    <Table.Th scope="col">
                      <VisuallyHidden>
                        {extension === undefined ? t('projects.templates.detach') : t('approvalRoutes.colActions')}
                      </VisuallyHidden>
                    </Table.Th>
                  )}
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {all.map((row) => {
                  const name = localized(row.templateNameL10n);
                  const blocked = detachBlockedReason(row);
                  const expansion = extension?.expansion(row) ?? null;
                  const ruleEnd = rules === undefined ? null : windowLastDay(row.templateWindowEndsAtUtc, rules.timeZoneId);

                  return (
                    <Fragment key={row.templateId}>
                      <Table.Tr
                        data-project-template={row.templateCode}
                        data-primary={row.isPrimary}
                        data-archived={row.isArchived === true}
                      >
                        <Table.Td>
                          {/* ⚠ `wrap`, not `nowrap`: Mantine `Code` has `overflow: auto`, so in a nowrap flex row at 375 px it
                              shrinks below its text and becomes a scroll region without focus (axe
                              scrollable-region-focusable). Wrapping moves «Primary» under the code instead. */}
                          <Group gap="xs" wrap="wrap">
                            <CodeText>{row.templateCode}</CodeText>
                            {row.isPrimary && (
                              <Badge variant="light" data-testid="project-template-primary">
                                {t('projects.templates.primary')}
                              </Badge>
                            )}
                            {row.isArchived === true && (
                              <Badge variant="outline" color="gray" data-testid="project-template-archived">
                                {t('projects.templates.archivedBadge')}
                              </Badge>
                            )}
                          </Group>
                          {name.length > 0 && (
                            <Text size="xs" c="dimmed">
                              {name}
                            </Text>
                          )}
                        </Table.Td>
                        <Table.Td>{row.version}</Table.Td>
                        <Table.Td data-project-template-documents={row.documentCount}>{row.documentCount}</Table.Td>
                        {rules !== undefined && (
                          <Table.Td data-project-template-rule={ruleKindOf(row, rules.monthlyProject)}>
                            <Text size="sm">{ruleLabel(row, policyCode(row.periodPolicyId), rules.monthlyProject)}</Text>
                            {ruleEnd !== null && (
                              <Text size="xs" c="dimmed" data-project-template-window-end="">
                                {row.windowOffsetDays === null || row.windowOffsetDays === undefined
                                  ? t('projects.rule.windowUntil', { date: dayText(ruleEnd) })
                                  : t('projects.rule.windowUntilOwn', { date: dayText(ruleEnd), days: row.windowOffsetDays })}
                              </Text>
                            )}
                          </Table.Td>
                        )}
                        {extension !== undefined && <Table.Td>{extension.cell(row)}</Table.Td>}
                        {hasActions && (
                          <Table.Td>
                            <Group gap="xs" wrap="wrap">
                              {extension?.action(row)}
                              {editsRules && (
                                <Button
                                  size="xs"
                                  variant="default"
                                  aria-label={t('projects.rule.editOf', { template: row.templateCode })}
                                  onClick={() => {
                                    setRuleRow(row);
                                    setRuleOpened(true);
                                  }}
                                  data-project-template-rule-edit=""
                                >
                                  {t('projects.rule.edit')}
                                </Button>
                              )}
                              {!readOnly && (
                                /* ⚠ `aria-disabled`, not `disabled`: a disabled button gets neither focus nor hover,
                                   so the "why not" hint would be unreachable. */
                                <Hint label={blocked ?? ''} disabled={blocked === null}>
                                  <Button
                                    size="xs"
                                    variant="default"
                                    aria-disabled={blocked !== null}
                                    data-disabled={blocked !== null}
                                    aria-label={`${t('projects.templates.detach')} ${row.templateCode}`}
                                    onClick={(event) => {
                                      if (blocked !== null) {
                                        event.preventDefault();
                                        return;
                                      }
                                      setDetachError(null);
                                      setDetaching(row);
                                    }}
                                  >
                                    {t('projects.templates.detach')}
                                  </Button>
                                </Hint>
                              )}
                            </Group>
                          </Table.Td>
                        )}
                      </Table.Tr>
                      {expansion !== null && (
                        <Table.Tr data-project-template-expansion={row.templateCode}>
                          <Table.Td colSpan={columnCount}>{expansion}</Table.Td>
                        </Table.Tr>
                      )}
                    </Fragment>
                  );
                })}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
          );
        }}
      </AsyncBoundary>

      {!readOnly && (
        <Group>
          <Button
            variant="default"
            onClick={() => {
              attach.reset();
              resetAttach();
              setAttaching(true);
            }}
          >
            {t('projects.templates.attach')}
          </Button>
        </Group>
      )}

      <Modal opened={attaching} onClose={() => setAttaching(false)} title={t('projects.templates.attach')}>
        <Stack gap="xs">
          {(catalog.error ?? publishedOf.error ?? versions.error) !== null && (
            <ErrorAlert
              error={catalog.error ?? publishedOf.error ?? versions.error}
              onRetry={() => {
                void catalog.refetch();
                void publishedOf.refetch();
                if (templateId !== null) void versions.refetch();
              }}
            />
          )}

          <Select
            required
            searchable
            label={t('projects.templates.template')}
            description={t('projects.templates.pickTemplate')}
            data={templateOptions}
            value={templateId}
            onChange={(value) => {
              setTemplateId(value);
              setVersionId(null);
              setVersionTouched(false);
            }}
            data-autofocus
          />

          <Select
            required
            label={t('projects.templates.version')}
            data={versionOptions}
            value={effectiveVersionId}
            disabled={templateId === null}
            onChange={(value) => {
              setVersionTouched(true);
              setVersionId(value);
            }}
          />

          {attach.error !== null && <ErrorAlert error={attach.error} />}

          <Group justify="flex-end" mt="md">
            <Button variant="default" onClick={() => setAttaching(false)}>
              {t('common.cancel')}
            </Button>
            <Button
              disabled={effectiveVersionId === null}
              loading={attachLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) must not attach a template after "Cancel".
                if (!attaching || attach.isPending || effectiveVersionId === null) return;
                attach.mutate(Number(effectiveVersionId));
              }}
            >
              {t('projects.templates.attachApply')}
            </Button>
          </Group>
        </Stack>
      </Modal>

      {rules !== undefined && ruleRow !== null && (
        <Suspense fallback={null}>
          <TemplateRuleEditor
            opened={ruleOpened}
            onClose={() => setRuleOpened(false)}
            projectId={projectId}
            row={ruleRow}
            projectOffsetDays={rules.projectOffsetDays}
            timeZoneId={rules.timeZoneId}
            monthlyProject={rules.monthlyProject}
          />
        </Suspense>
      )}

      <ConfirmModal
        opened={detaching !== null}
        title={t('projects.templates.detach')}
        text={detaching === null ? '' : t('projects.templates.detachConfirm', { templateCode: detaching.templateCode })}
        verb={t('projects.templates.detach')}
        cancelLabel={t('common.cancel')}
        danger
        isPending={detach.isPending}
        onConfirm={() => {
          if (detaching === null || detach.isPending) return;
          detach.mutate(detaching.templateId);
        }}
        onClose={() => setDetaching(null)}
      />
    </Stack>
  );
}
