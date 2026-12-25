import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Group, Modal, MultiSelect, NumberInput, Select, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { MeQueryKey } from '@/shared/session/useSession';
import { apiFetch } from '@/api/client';
import { templatesListQuery } from '@/features/templates/templateQueries';
import { versionsOfTemplatesQuery } from '@/features/templates/versionsOfTemplates';
import type {
  CreateProjectRequest,
  PeriodPolicyDto,
  ProjectIdResponse,
} from '@/api/types';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { partFilter } from '@/shared/ui/listPart';
import { showApiError } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { t } from '@/shared/i18n';

/** Period kinds; values match the domain `PeriodKind`. */
const PeriodKinds = ['Monthly', 'Quarterly', 'Yearly', 'Custom'];

/** Fifty zones at once; the last item says how many there are. */
const ZoneFilter = partFilter(50);

// ⚠ `timeZones` lives in `./timeZones` (D-132): `PeriodsPage` takes it
// statically, while the dialog itself is only a lazy chunk; the re-export keeps the old path.
export { timeZones } from './timeZones';
import { timeZones } from './timeZones';

/**
 * Request body for creating a project.
 *
 * ⛔ Deliberately extracted from the component as a SEPARATE function. Defect `A7-56` lived
 * right here: the body had neither `templateVersionId` nor `periodPolicyId`, and
 * the server rejected every attempt (`ECR-TMPL-0404`). This can be checked by rendering
 * Mantine in jsdom, but one such test runs over two minutes, so
 * it would get disabled. A pure function is checked in milliseconds and guards exactly
 * what broke: **the body composition**.
 *
 * ⚠ Numbers are converted HERE. `Select` yields a string, but the server expects an `int`:
 * `"42"` in the `templateVersionId` field would give `400` before the handler.
 */
export function createProjectBody(form: {
  code: string;
  name: LocalizedValue;
  periodKind: string;
  timeZoneId: string;
  versionId: string | null;
  policyId: string | null;
  customPeriodCount?: number | null;
  /** ✎ B74 P4 (D-576): versions of the project's ADDITIONAL templates for a "year · object" project; the primary one is `versionId`. */
  extraVersionIds?: readonly string[] | undefined;
}): CreateProjectRequest {
  // ⚠ The primary version among the additional ones is a template repeat (`422 duplicateTemplate`); it is dropped here.
  const extras = (form.extraVersionIds ?? []).filter((id) => id !== form.versionId);

  return {
    // ✎ B74 P4: several templates — `templateVersionIds`, the FIRST is the primary (the same as `templateVersionId`); without
    // additional ones the field is not sent at all — the body of a single-template project does not change.
    ...(extras.length > 0 ? { templateVersionIds: [Number(form.versionId), ...extras.map(Number)] } : {}),
    code: form.code.trim(),
    nameL10n: form.name,
    periodKind: form.periodKind,

    // ⚠ The time zone belongs to the PROJECT, not the server or the browser: period boundaries
    // are computed in it (`D-6`). A server in Europe must not decide when
    // a month ended at the production site — and neither must the configurator's browser.
    timeZoneId: form.timeZoneId,
    templateVersionId: Number(form.versionId),
    periodPolicyId: Number(form.policyId),
    // ✎ no-hardcode PR6: "not a data source" (golden-test project) is set only by the HSE400 builder; from the screen — an ordinary project.
    excludeFromSources: false,

    // ⛔ T6/#36: sent only for `Custom` — for the other periodicities
    // the kind itself determines the count, and the field stays `null`, not zero or
    // the stale value from an earlier `Custom` choice in the same form.
    customPeriodCount: form.periodKind === 'Custom' ? (form.customPeriodCount ?? null) : null,
  };
}

/**
 * Default template version — the latest PUBLISHED one (`FR-1.2`).
 *
 * ⚠ This is only the initial form value: the project pins a version, there is no following of
 * new versions, migration is an explicit migrate-version. "Latest" is by
 * `publishedAt` (on a tie or missing date — the larger `id`); unpublished ones
 * are ignored. An empty list → `null`.
 */
export function latestPublishedVersionId(
  versions: ReadonlyArray<{ id: number; status: string; publishedAt: string | null }>,
): string | null {
  let best: { id: number; at: number } | null = null;
  for (const version of versions) {
    if (version.status !== 'Published') continue;
    const parsed = version.publishedAt === null ? Number.NaN : Date.parse(version.publishedAt);
    const at = Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed;
    if (best === null || at > best.at || (at === best.at && version.id > best.id)) {
      best = { id: version.id, at };
    }
  }
  return best === null ? null : String(best.id);
}

/** A published template version as a choice item — with the template it belongs to. */
export interface TemplateVersionOption {
  readonly value: string;
  readonly label: string;
  readonly templateId: number;
}

/**
 * ✎ B74 P4 (D-576): what to offer in "Project templates" (additional templates) and what of the already chosen remains valid.
 *
 * ⛔ Each template in a project appears ONCE (`422 ECR-TMPL-0422 duplicateTemplate`): the primary version's template is not
 * offered, and of the versions of an already chosen additional template only the chosen one remains. A chosen additional one whose template
 * became the primary drops out of `chosen` — otherwise the form would send a request that is guaranteed to be rejected.
 */
export function extraTemplateChoices(
  options: readonly TemplateVersionOption[],
  primaryVersionId: string | null,
  extraVersionIds: readonly string[],
): { available: TemplateVersionOption[]; chosen: string[] } {
  const templateOf = new Map(options.map((option) => [option.value, option.templateId]));
  const primaryTemplateId = primaryVersionId === null ? undefined : templateOf.get(primaryVersionId);

  const chosen: string[] = [];
  const chosenTemplates = new Set<number>();
  for (const id of extraVersionIds) {
    const templateId = templateOf.get(id);
    if (templateId === undefined || templateId === primaryTemplateId || chosenTemplates.has(templateId)) continue;
    chosen.push(id);
    chosenTemplates.add(templateId);
  }

  const available = options.filter(
    (option) =>
      option.templateId !== primaryTemplateId &&
      (chosen.includes(option.value) || !chosenTemplates.has(option.templateId)),
  );

  return { available, chosen };
}

/** A create-project form field that may be missing for submission. */
type MissingProjectField = 'code' | 'name' | 'timeZone' | 'version' | 'policy' | 'customPeriodCount';

/** Label key for each missing field — the same as in the `label` of the fields below. */
export const ProjectFieldLabelKey: Record<MissingProjectField, string> = {
  code: 'periods.code',
  name: 'periods.name',
  timeZone: 'periods.timeZone',
  version: 'periods.templateVersion',
  policy: 'periods.policy',
  customPeriodCount: 'periods.customCount',
};

/**
 * What the form still lacks before it can be submitted.
 *
 * ⛔ Extracted as a SEPARATE pure function for the same reason as
 * {@link createProjectBody} (`D1-12`): rendering Mantine in jsdom for this form
 * takes over two minutes, so such a test would be disabled. And there is something to check here —
 * the zone became required, and precisely a forgotten item in this list would allow
 * submitting the form without it.
 *
 * ⚠ `timeZoneId === null` means "not chosen". An empty string does not get here:
 * `Select` yields either a value from the list or `null`.
 *
 * ⛔ Q-298: previously there was only a `boolean` (`createProjectIncomplete` below) —
 * the button became `disabled` with no explanation of WHICH field is still
 * empty. The list of missing fields is computed here too, as a pure function, without
 * Mantine rendering in jsdom — the same approach that should one day also
 * replace the bare `disabled={...}` in `CreateDocumentModal.tsx`.
 */
export function createProjectMissingFields(form: {
  code: string;
  name: LocalizedValue;
  timeZoneId: string | null;
  versionId: string | null;
  policyId: string | null;
  periodKind?: string;
  customPeriodCount?: number | null;
}): MissingProjectField[] {
  const missing: MissingProjectField[] = [];

  if (form.code.trim().length === 0) missing.push('code');
  if (!hasAnyText(form.name)) missing.push('name');
  if (form.timeZoneId === null) missing.push('timeZone');
  if (form.versionId === null) missing.push('version');
  if (form.policyId === null) missing.push('policy');

  // ⛔ T6/#36: `Custom` without a count sends `customPeriodCount: null`,
  // and the server rejects it as `0` outside the `1..12` range (`ECR-PRD-4224`) —
  // better not to allow submitting a request that is guaranteed to be rejected.
  if (form.periodKind === 'Custom' && !(form.customPeriodCount && form.customPeriodCount > 0)) {
    missing.push('customPeriodCount');
  }

  return missing;
}

/**
 * Whether the form is ready to submit.
 *
 * ⚠ A thin wrapper over {@link createProjectMissingFields}: existing calls and
 * tests expect a `boolean`, while the component additionally shows the list ITSELF
 * (`missingFields` below) as a hint by the button — two different promises from
 * one check, not duplicated logic.
 */
export function createProjectIncomplete(form: {
  code: string;
  name: LocalizedValue;
  timeZoneId: string | null;
  versionId: string | null;
  policyId: string | null;
  periodKind?: string;
  customPeriodCount?: number | null;
}): boolean {
  return createProjectMissingFields(form).length > 0;
}

/**
 * Project creation (`FR-1.1`, `D-5`).
 *
 * ⛔ The form was extracted from the page not for brevity. `A7-56`: it sent
 * a request **without a template version and without a period policy**, and the server rejects
 * creation without them (`ECR-TMPL-0404`, `ECR-PRD-0422`). So the first step
 * of working with the system never worked from the UI, while the guard "every
 * server action has a consumer" was green: the consumer existed, it just never
 * fired. A separate component gives this form its own test that looks
 * at the **request body**, not at whether the form opened.
 *
 * ⚠ A project is created as a DRAFT: periods stay closed until it is
 * activated. This is not an extra step — the calendar is built from decisions that until then
 * can still be fixed without a trace in the audit.
 */
export function CreateProjectModal({
  opened,
  onClose,
  onCreated,
}: {
  opened: boolean;
  onClose: () => void;
  onCreated: (projectId: number) => void | Promise<void>;
}): JSX.Element {
  const [code, setCode] = useState('');
  const [name, setName] = useState<LocalizedValue>({});
  const [periodKind, setPeriodKind] = useState('Monthly');

  // ⛔ The field starts EMPTY (directive ПК-1 №06 §3 cancelled `D1-09`).
  // The browser's zone used to be the initial value here — and that is the same silent
  // substitution, only one step later: the form could be submitted without ever
  // looking at the field, and the configurator's zone became an ETERNAL property
  // of the project (`FR-1.1a`). Say the configurator sits in Kyiv (+02:00/+03:00),
  // the site is in Atyrau (+05:00): every period would close 2–3 hours
  // later than expected on site, and it would be noticed from the complaint "could not submit in time".
  const [timeZoneId, setTimeZoneId] = useState<string | null>(null);
  const [versionId, setVersionId] = useState<string | null>(null);
  const [policyId, setPolicyId] = useState<string | null>(null);

  // T6/#36: how many periods in a Custom project; only meaningful when
  // `periodKind === 'Custom'` — for the others the kind determines the count.
  const [customPeriodCount, setCustomPeriodCount] = useState<number | null>(null);

  // ⛔ PSS-19c: all templates and all their versions, not the first 100 silently (`templateQueries.ts`).
  const templates = useQuery({ ...templatesListQuery, enabled: opened });

  // ⛔ Q-274: `GET /api/v1/templates/{id}/versions` is a cursor endpoint
  // (Q-225), the response is `{items, nextCursor, totalCount}`, not a bare array.
  // The type used to be `TemplateVersionSummary[]`, so `.data` on a paginated
  // response was an OBJECT, not `undefined` — `?? []` did not help, and
  // `.filter` below crashed on every opening of this form (`ECR-WEB-8662`).
  // Now it is `versionsOfTemplatesQuery`: the full list of versions of each template (`templateVersionsQuery`), but
  // no more than four requests at once (review L10, L5) — not one request per template at the same moment.
  const queryClient = useQueryClient();
  const templateItems = templates.data?.items ?? [];
  const versionsOfAll = useQuery({
    ...versionsOfTemplatesQuery(queryClient, templateItems.map((template) => template.id)),
    enabled: opened && templateItems.length > 0,
  });

  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  /** Published versions of all templates, labelled with the template code. */
  const publishedVersions: TemplateVersionOption[] = templateItems.flatMap((template, index) =>
    (versionsOfAll.data?.[index]?.items ?? [])
      .filter((version) => version.status === 'Published')
      .map((version) => ({
        value: String(version.id),
        label: `${template.code} · ${version.version}`,
        templateId: template.id,
      })),
  );

  // ✎ B74 P4 (D-576): additional templates of a "year · object" project; the primary one is the version field above.
  const [extraVersionIds, setExtraVersionIds] = useState<string[]>([]);
  const extras = extraTemplateChoices(publishedVersions, versionId, extraVersionIds);

  // The initial value is the latest published version; as soon as the person
  // touches the field (or has already received a value), the form no longer touches it.
  const versionTouched = useRef(false);
  const defaultVersionId = latestPublishedVersionId(
    (versionsOfAll.data ?? []).flatMap((page) => page.items),
  );
  useEffect(() => {
    if (!versionTouched.current && defaultVersionId !== null) setVersionId(defaultVersionId);
  }, [defaultVersionId]);

  const create = useMutation({
    mutationFn: () =>
      apiFetch<ProjectIdResponse>('/api/v1/projects', {
        method: 'POST',
        body: JSON.stringify(
          // `timeZoneId` is no longer `null` here: the button is unavailable until the zone
          // is chosen (`incomplete` below).
          createProjectBody({
            code, name, periodKind, timeZoneId: timeZoneId ?? '', versionId, policyId, customPeriodCount,
            extraVersionIds: extras.chosen,
          }),
        ),
      }),
    onSuccess: async (result) => {
      setCode('');
      setName({});
      setTimeZoneId(null);
      setVersionId(null);
      setExtraVersionIds([]);
      versionTouched.current = false;
      setPolicyId(null);
      setCustomPeriodCount(null);
      // ⚠ fx-activate-after-clone: the grant on a new project comes only from /me (staleTime 30 s).
      await queryClient.invalidateQueries({ queryKey: MeQueryKey });
      onClose();
      await onCreated(result.projectId);
    },
    onError: showApiError,
  });

  // ⛔ The zone is in the list of required fields. Without it the form could be submitted
  // (the browser value was substituted by itself), and the server accepted it — with a foreign
  // zone that cannot be changed after the first period opens (`FR-1.1a`).
  //
  // ⛔ Q-298: previously a `boolean` was computed here straight away, and the button became
  // `disabled` with no explanation of what is missing (the same UX
  // gap as `CreateDocumentModal.tsx` before its fix). The list of missing
  // fields is computed once and used twice: for `incomplete` and
  // for the hint by the button below.
  const missingFields = createProjectMissingFields({
    code, name, timeZoneId, versionId, policyId, periodKind, customPeriodCount,
  });
  const incomplete = missingFields.length > 0;

  /*
   * ⛔ Both required lists — template version and period policy —
   * were collected via `?? []`, so on a server failure they became EMPTY and
   * stayed silent. And the hint below (`StillNeeded`) dutifully listed them
   * as "not filled in yet".
   *
   * ⚠ The consequence is not "the person did not understand": the configurator reads an empty list
   * as "there are no published template versions yet" or "no policies defined" — and
   * goes to create ANOTHER template version or ANOTHER policy. The failed request
   * pushes them to make an extra and then a duplicate configuration that someone
   * would have to clean up.
   *
   * ⚠ Versions are one `versionsOfAll` request (a pool across templates); the FIRST
   * failure of all three sources is taken. Three banners side by side would tell
   * about the client's internals instead of what happened.
   */
  const loadError =
    templates.error ??
    policies.error ??
    versionsOfAll.error ??
    null;

  const refetchSources = (): void => {
    void templates.refetch();
    void policies.refetch();
    void versionsOfAll.refetch();
  };

  return (
    <Modal opened={opened} onClose={onClose} title={t('periods.create')}>
      {/*
       * ⛔ Before the fields, not after: the person must see the reason BEFORE
       * starting to guess why the lists are empty. The rest of the form stays working —
       * code, name and zone can be filled in, and the button is blocked anyway, because
       * the required fields are not chosen.
       */}
      {loadError !== null && <ErrorAlert error={loadError} onRetry={refetchSources} />}

      {/*
       * ⛔ U-13: every field that can appear in the "Still needed" line below
       * is marked `required` — i.e. with an asterisk. Previously only the zone had it, and
       * the line below listed five unfilled ones: the form said one thing
       * with the mark and another with the text. The period kind is marked too, although it cannot
       * be empty: it is just as required, it simply has an initial
       * value, and a field without an asterisk among the marked ones would read as
       * optional.
       */}
      <TextInput
        required
        label={t('periods.code')}
        description={t('periods.codeHint')}
        value={code}
        onChange={(event) => setCode(event.currentTarget.value)}
        data-autofocus
      />

      <LocalizedInput required label={t('periods.name')} value={name} onChange={setName} />

      {/* ⛔ The period kind is set at creation and then determines the whole
          calendar: in a quarterly project `Sequence` goes from 1 to 4, and
          changing it later would mean rewriting the keys of all data. */}
      <Select
        mt="sm"
        required
        label={t('periods.kind')}
        description={t('periods.kindHint')}
        data={PeriodKinds}
        value={periodKind}
        onChange={(value) => setPeriodKind(value ?? 'Monthly')}
        allowDeselect={false}
      />

      {/* ⛔ T6/#36: without this field `PeriodKind.Custom` was unreachable through the
          API — the domain understood it, but the form had nowhere to get the count of
          periods, so the request would always go with it missing. Visible only
          for `Custom`: for the other kinds the kind itself determines the count. */}
      {periodKind === 'Custom' && (
        <NumberInput
          mt="sm"
          required
          label={t('periods.customCount')}
          description={t('periods.customCountHint')}
          min={1}
          max={12}
          value={customPeriodCount ?? ''}
          onChange={(value) => setCustomPeriodCount(typeof value === 'number' ? value : null)}
        />
      )}

      {/* ⛔ The zone is VISIBLE, REQUIRED and without an initial value (directive
          ПК-1 №06 §3). First it was sent silently from the browser, then the browser
          only supplied the initial value — both variants allowed
          creating a project without ever looking at the field. The error cannot be
          fixed after the first period opens (`ФВ-1.1a`). */}
      <Select
        mt="sm"
        required
        searchable
        // ⚠ There are about six hundred zones. Without a limit the whole list is drawn: search
        // stays over the WHOLE list, only what is shown is truncated.
        filter={ZoneFilter}
        label={t('periods.timeZone')}
        description={t('periods.timeZoneHint')}
        data={timeZones()}
        value={timeZoneId}
        onChange={setTimeZoneId}
      />

      {/* ⚠ Only PUBLISHED versions: a draft has neither a frozen
          structure nor a guarantee that cells will find their descriptions. */}
      <Select
        mt="sm"
        required
        label={t('periods.templateVersion')}
        description={t('periods.templateVersionHint')}
        data={[...publishedVersions, ...truncatedOption(templates.data)]}
        value={versionId}
        onChange={(value) => {
          versionTouched.current = true;
          setVersionId(value);
        }}
      />

      {/* ✎ B74 P4 (D-576, human decision 13.11): a "year · object" project — documents of several templates. The primary one is the
          field above (first in `templateVersionIds`); here — the rest, one version per template. Optional: templates
          can be added later, in the project settings. */}
      <MultiSelect
        mt="sm"
        searchable
        label={t('projects.create.templates')}
        description={t('projects.create.templatesHint')}
        data={extras.available.map(({ value, label }) => ({ value, label }))}
        value={extras.chosen}
        onChange={setExtraVersionIds}
        disabled={versionId === null}
      />

      <Select
        mt="sm"
        required
        label={t('periods.policy')}
        description={t('periods.policyHint')}
        data={(policies.data ?? []).map((policy) => ({
          value: String(policy.id),
          label: `${policy.code} · +${policy.graceOffsetDays}/${policy.hardCloseOffsetDays}`,
        }))}
        value={policyId}
        onChange={setPolicyId}
      />

      {/* ⛔ Q-298: the button used to be just `disabled` without any
          explanation of what exactly is missing: the user saw a dead button
          and had to guess which field still needed filling. `CreateDocumentModal.tsx`
          has the same defect (`disabled={...}` without a hint) — this fix
          does not touch it yet, only documents the same shape of solution for
          the future.
          ⚠ U-18: the line is now shared (`StillNeeded`) — the same as in
          «New registry». */}
      <StillNeeded fields={missingFields.map((field) => t(ProjectFieldLabelKey[field]))} />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={incomplete}
          loading={create.isPending}
          onClick={() => {
            // ⛔ B149 (KIT §6.9): `ProjectsPage` keeps the dialog mounted, closing does not reset the form — the button of a closed
            // `Modal` (~200 ms in the DOM) created a project after "Cancel".
            if (!opened || create.isPending) return;
            create.mutate();
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Modal>
  );
}
