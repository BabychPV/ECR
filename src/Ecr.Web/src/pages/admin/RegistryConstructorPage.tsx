import { Suspense, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Badge, Group, Skeleton, Tabs, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { useParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { allUsersQuery } from '@/features/security/allUsers';
import type {
  RegistryDefDto,
  RegistryDefinitionDto,
  SaveRegistryDefinitionDto,
  UnitRef,
} from '@/api/types';
import { RegistryFields } from '@/features/registries/RegistryFields';
import { RegistryDraftPanel, type SaveRegistryDraftBody } from '@/features/registries/RegistryDraftPanel';
import { CompositionEditorLink } from '@/features/registries/rc816/CompositionEditorLink';
import { getRegistryHierarchy } from '@/features/registries/tree/treeApi';
import { fieldPanelId } from '@/features/registries/retirement/fieldPanelId';
import { RegistryDeletionPanel } from '@/features/registries/deletion/RegistryDeletionPanel';
import {
  buildSaveRequest,
  draftLevelEdits,
  draftRoleEdits,
  draftLinkEdits,
  type LevelEdits,
  type RoleEdits,
  type LinkEdits,
  emptyField,
  emptyRule,
  isComplete,
  isFieldComplete,
  NumericFieldTypes,
  openSums,
  toDraft,
  type FieldDraft,
  type RuleDraft,
  type SumForms,
} from '@/features/registries/definition';
import {
  draftNewFields,
  draftRules,
  getRegistryDraft,
  registryDraftKey,
} from '@/features/registries/registryDraft';
import { language, t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DrawerNotLoaded } from '@/shared/ui/drawerNotLoaded';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { lazyPart } from '@/shared/ui/lazyPart';
import { PageHeader } from '@/shared/ui/PageHeader';
import { preloadPart } from '@/shared/ui/partFailures';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { useUrlState } from '@/shared/ui/useUrlState';

// Budget D-132: the page opens on «Fields»; the other tabs and the panel of a field are loaded after its first screen.
const loadTabs = () => import('@/features/registries/RegistryConstructor');
const RegistryRelations = lazyPart(async () => ({ default: (await loadTabs()).RegistryRelations }));
const RegistryRules = lazyPart(async () => ({ default: (await loadTabs()).RegistryRules }));
const RegistryMappings = lazyPart(async () => ({ default: (await loadTabs()).RegistryMappings }));
const RegistryHistory = lazyPart(async () => ({ default: (await loadTabs()).RegistryHistory }));
const loadUsage = () => import('@/features/registries/RegistryUsage');
const RegistryUsagePanel = lazyPart(async () => ({ default: (await loadUsage()).RegistryUsagePanel }));
const loadFieldPanel = () => import('@/features/registries/retirement/RegistryFieldPanel');
const RegistryFieldPanel = lazyPart(async () => ({ default: (await loadFieldPanel()).RegistryFieldPanel }), DrawerNotLoaded);

/** In the place of a tab until it is loaded. */
function TabWaits(): JSX.Element {
  return <Skeleton height={120} radius="sm" />;
}

/** A short line "what the tab shows and why" above its content. */
function TabHint({ children }: { readonly children: string }): JSX.Element {
  return (
    <Text size="xs" c="dimmed" mb="xs">
      {children}
    </Text>
  );
}

/** Everything a person can change here, except an open form "Sum of the parts". */
interface FormState {
  readonly rules: RuleDraft[];
  readonly newFields: FieldDraft[];
  readonly linkEdits: LinkEdits;
  readonly levelEdits: LevelEdits;
  readonly roleEdits: RoleEdits;
  readonly reason: string;
}

/** Whether the form is still the same as the one sent for the draft save (fields, rules, reason). */
function sameDraft(sent: SaveRegistryDraftBody, current: SaveRegistryDefinitionDto | null): boolean {
  if (current === null) return false;

  return (
    JSON.stringify([sent.fields, sent.rules, sent.reason]) ===
    JSON.stringify([current.fields, current.rules, current.reason])
  );
}

/**
 * Registry builder (`FR-8.12`): fields, relations, rules, mapping, history.
 *
 * ⛔ A separate route, not a tab in the registry list. The list answers the
 * question "which values can be chosen", the builder - "how this registry
 * is structured"; these are different questions and different permissions (`Registry.EditData` versus
 * `Registry.EditDefinition`). It must be possible to give a link to the second
 * (`FR-14.29`).
 *
 * ⛔ Rules are the area where existing entries are EDITED. Fields are the area where only
 * NEW ones are ADDED: the code and type of an EXISTING field reinterpret already saved values
 * (`D2-202`), and the form does not touch them - but a new field can be added, because the server
 * distinguishes "new" from "edit of an existing one" by `id === null`, the same principle
 * as for rules. Relations are computed from data (`Q-027`), and mapping is created on the
 * source screen, where the tag list is nearby - here it is display only. A form
 * that lets you press where the server will refuse is worse than a missing button.
 */
export function RegistryConstructorPage(): JSX.Element {
  const { code = '' } = useParams();
  const session = useSession();

  const [rules, setRules] = useState<RuleDraft[]>([]);
  const [sums, setSums] = useState<SumForms>({});
  const [newFields, setNewFields] = useState<FieldDraft[]>([]);
  const [reason, setReason] = useState('');
  const [linkEdits, setLinkEdits] = useState<LinkEdits>({});
  const [levelEdits, setLevelEdits] = useState<LevelEdits>({});
  const [roleEdits, setRoleEdits] = useState<RoleEdits>({});
  const [tab, setTab] = useState('fields');
  const [panel, setPanel] = useUrlState('panel');

  const definition = useQuery({
    queryKey: queryKeys.registries.definition(code),
    queryFn: () =>
      apiFetch<RegistryDefinitionDto>(
        `/api/v1/registries/${encodeURIComponent(code)}/definition`,
      ),

    // ⛔ There can be no background refetch here. Rules are a form, and the server
    // response seeds the draft: a refetch on focus return would wipe an
    // unfinished rule exactly when the person switched to a
    // neighbouring window to look at a tag path. A registry description is changed a handful of times
    // a year, so the cost of "stale" data here is zero, and the cost of a lost
    // edit is a whole session's work.
    refetchOnWindowFocus: false,
    staleTime: Number.POSITIVE_INFINITY,
  });

  /**
   * Description draft (`BE-24` step 2).
   *
   * ⛔ The same key as in `RegistryDraftPanel`: both within one
   * `QueryClient` share the cache, so there is ONE request, and the panel and form never
   * show drafts of different ages. The panel saves and publishes; the page
   * only seeds the form with it.
   */
  const draft = useQuery({
    queryKey: registryDraftKey(code),
    queryFn: () => getRegistryDraft(code),
    refetchOnWindowFocus: false,
    staleTime: Number.POSITIVE_INFINITY,
  });

  /**
   * Hierarchy levels - for choosing the node type (level) a field belongs to (NAE, 03.11). A flat registry responds with an empty
   * list or a refusal: then there is simply no column or level choice, and the page does not break.
   */
  const hierarchy = useQuery({
    queryKey: queryKeys.registries.hierarchy(code),
    queryFn: () => getRegistryHierarchy(code),
    retry: false,
    refetchOnWindowFocus: false,
  });
  const levelOptions = useMemo(
    () =>
      hierarchy.data?.isHierarchical === true
        ? [...hierarchy.data.levels]
            .sort((a, b) => a.ordinal - b.ordinal)
            .map((level) => ({ value: level.code, label: localized(level.name) || level.code }))
        : [],
    [hierarchy.data],
  );

  const history = useQuery({
    queryKey: queryKeys.registries.history(code),
    queryFn: () =>
      apiFetch<components['schemas']['RegistryHistoryDto']>(
        `/api/v1/registries/${encodeURIComponent(code)}/history`,
      ),
  });

  /**
   * The user list - so that history shows the author's NAME, not a bare
   * `changedByUserId` (sibling fix to the one missed in `AuditPage.tsx`).
   *
   * ⛔ PSS-19c: all users (`allUsersQuery`, permission `Security.ManageUsers`), not the first 200 silently: an author
   * beyond the first page stayed "unresolved". The same query description as in the log and "My groups" -
   * one cache entry for all three screens.
   *
   * ⛔ NOT under the main `<AsyncBoundary>` below - and not in ITS OWN. The main boundary
   * concerns `definition`: without the registry description there is no page at all.
   * The permission to read the user list is a DIFFERENT permission (`Security.ManageUsers`
   * versus `Registry.EditDefinition`/`Registry.View`), and a `403` on it must
   * not hide the rest of the page under its own "no permission" screen -
   * a viewer without this permission should still see the HISTORY, only without author
   * names. `RegistryHistory` itself shows a bare identifier and an "unresolved"
   * badge in a row where the name was not found (no permission, or
   * the user was deleted).
   */
  const users = useQuery(allUsersQuery);

  const userNames = useMemo(() => {
    const map = new Map<number, string>();
    for (const user of users.data?.items ?? []) {
      map.set(user.id, user.displayName);
    }
    return map;
  }, [users.data]);

  /**
   * The registry list - so that a `Lookup` field picks its target from a list rather than
   * requiring the identifier to be guessed from memory. The same key and query as
   * `RegistriesPage.tsx` (`queryKeys.registries.list()`): both within
   * one `QueryClient` share the cache.
   */
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });

  const registryOptions = useMemo(
    () =>
      (registries.data ?? []).map((registry) => ({
        value: String(registry.id),
        label: `${localized(registry.nameL10n)} (${registry.code})`,
      })),
    [registries.data],
  );

  // How many live entries the registry has: with zero, a new field may be required (server:
  // `newFieldsMayBeRequired`). Unknown (the list is still loading or failed to read) - we do not allow it.
  const entryCount = (registries.data ?? []).find((r) => r.id === definition.data?.id)?.entryCount ?? null;

  /**
   * Units of measure - for choosing a numeric field's unit and for labelling the units of existing fields by name.
   * The same key and query as `templates/ColumnEditor.tsx`. ⚠ Enabled only when they are needed,
   * so that a page without numeric fields does not make an extra request.
   */
  const needsUnits =
    newFields.some((field) => NumericFieldTypes.includes(field.dataType)) ||
    (definition.data?.fields ?? []).some((field) => field.unitId !== null);
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    staleTime: 60 * 60 * 1000,
    enabled: needsUnits,
  });

  const unitOptions = useMemo(
    () =>
      (units.data ?? []).map((unit) => ({
        value: String(unit.id),
        label: `${unit.code} (${unit.dimensionCode})`,
      })),
    [units.data],
  );

  /** The last successful draft save (body and version), until the form seeding consumes it (L9-39). */
  const sentDraft = useRef<{ body: SaveRegistryDraftBody; rowVersion: string } | null>(null);
  const latestRequest = useRef<SaveRegistryDefinitionDto | null>(null);
  const anySumOpen = useRef(false);

  // The page is a source of unsaved changes: leaving it or changing the language would drop them. ⚠ No `flush`, as in `LocalDraft`: a draft is
  // written only by its button. Unsaved is what differs from the last seed, so a saved draft that is only read does not count.
  const form: FormState = { rules, newFields, linkEdits, levelEdits, roleEdits, reason };
  const latestForm = useRef(form);
  latestForm.current = form;
  /** What is saved: the form as it was seeded, or the body that was sent if the form was edited on during the save; `null` - not seeded yet. */
  const seeded = useRef<string | SaveRegistryDraftBody | null>(null);
  useEffect(
    () =>
      registerUnsavedSource('registry-constructor', {
        hasUnsaved: () => {
          const kept = seeded.current;
          if (kept === null) return false;
          if (anySumOpen.current) return true;
          return typeof kept === 'string' ? JSON.stringify(latestForm.current) !== kept : !sameDraft(kept, latestRequest.current);
        },
      }),
    [],
  );

  /*
   * ⚠ The draft of rules and new fields is synchronised with the server response, and
   * not built during render: otherwise every keystroke would roll the field back to
   * the value from the query cache.
   *
   * ⛔ The source is the DRAFT, if there is one, and only otherwise the published description. This is
   * step 2 of `BE-24`: a person who returned to the screen must see what
   * they (or a neighbour) saved, not the version that is in force. Showing the published one
   * over an existing draft would mean quietly offering to overwrite someone else's
   * unfinished work - and calling it the "current state".
   *
   * ⚠ We wait for BOTH responses: while the draft is still in flight, the form must not be seeded
   * with the published description - otherwise the draft contents would appear for a moment
   * and vanish, and what was typed in that moment would be lost.
   */
  useEffect(() => {
    if (definition.data === undefined || draft.isPending) return;

    const saved = draft.data?.draft ?? null;

    // ⛔ L9-39: this is a refetch after OUR save, and the form was edited further while the request
    // was in flight - the server returned exactly what was sent, and the seed would roll back newer edits.
    // ⚠ Only if our own version was refetched: a neighbour's newer draft seeds the form, otherwise
    // our next save with its `rowVersion` would silently overwrite the neighbour (review AN-35, P3).
    const sent = sentDraft.current;
    sentDraft.current = null;
    if (
      saved !== null &&
      sent !== null &&
      saved.rowVersion === sent.rowVersion &&
      (anySumOpen.current || !sameDraft(sent.body, latestRequest.current))
    ) {
      seeded.current = sent.body;
      return;
    }

    const seed = (next: FormState): void => {
      seeded.current = JSON.stringify(next);
      setRules(next.rules);
      setNewFields(next.newFields);
      setLinkEdits(next.linkEdits);
      setLevelEdits(next.levelEdits);
      setRoleEdits(next.roleEdits);
      setReason(next.reason);
    };

    setSums({}); // They are about the rules that are replaced now.
    if (saved === null) {
      // New fields are reset right here: after publishing they have already become
      // EXISTING fields in the fresh `definition.data`, and leaving them as a draft
      // would mean sending them again under `id === null`, i.e. as a duplicate.
      seed({
        rules: definition.data.rules.map((rule) => toDraft(rule, language())),
        newFields: [],
        linkEdits: {},
        levelEdits: {},
        roleEdits: {},
        reason: '',
      });
      return;
    }

    seed({
      rules: draftRules(saved, language(), definition.data.rules),
      newFields: draftNewFields(saved, language()),
      linkEdits: draftLinkEdits(saved.fields, definition.data),
      levelEdits: draftLevelEdits(saved.fields, definition.data),
      roleEdits: draftRoleEdits(saved.fields, definition.data),
      reason: saved.reason,
    });
  }, [definition.data, draft.data, draft.isPending]);

  // ⛔ L9-18: under simulation the server rejects EVERY non-GET (`ECR-SIM-0403`), and `can()` sees the TARGET's permissions - the form
  // stayed editable and every save failed with `403`. The "Usage" tab is reading (`GET …/usage`),
  // so it stays governed by the permission alone.
  const mayView = can(session.data, 'Registry.EditDefinition');
  const mayEdit = mayView && session.data?.isSimulation !== true;
  const mayDelete = can(session.data, 'Registry.Delete') && session.data?.isSimulation !== true;
  const filledIn = rules.every(isComplete) && newFields.every((field) => isFieldComplete(field, entryCount === 0));
  const ready = filledIn && reason.trim().length > 0;

  /**
   * Full form state for saving the draft; `null` - not ready yet.
   *
   * ⚠ The same form as the direct `PUT …/definition` (`buildSaveRequest`):
   * the draft saves EXACTLY what will be applied on publish, and a second
   * assembly of the same body would silently diverge from the first.
   */
  const request = useMemo<SaveRegistryDefinitionDto | null>(
    () =>
      ready && definition.data !== undefined
        ? buildSaveRequest(definition.data, rules, newFields, reason, language(), linkEdits, levelEdits, roleEdits)
        : null,
    [ready, definition.data, rules, newFields, reason, linkEdits, levelEdits, roleEdits],
  );

  // ⚠ The seeding effect reads the current form via a ref: with `request` in the dependencies the seeding would fire
  // on every edit.
  latestRequest.current = request;
  const summing = openSums(sums, rules);
  anySumOpen.current = summing.length > 0;

  // Retiring a field rereads the description, and that seeds the form again: unsaved edits would be lost.
  const unsaved =
    newFields.length > 0 ||
    summing.length > 0 ||
    [linkEdits, levelEdits, roleEdits].some((edits) => Object.keys(edits).length > 0) ||
    reason.trim() !== '' ||
    (definition.data !== undefined &&
      draft.data?.draft == null &&
      JSON.stringify(rules) !== JSON.stringify(definition.data.rules.map((rule) => toDraft(rule, language()))));
  const retireBlocked = unsaved
    ? t('registries.fieldPanel.unsaved')
    : mayEdit && can(session.data, 'Registry.Publish')
      ? null
      : t('registries.fieldPanel.noRight');

  // The "Mapping" tab disappears (local registry without mapping), "Usage" - without permission:
  // an active tab that disappeared returns to the first available one, rather than leaving Tabs with a nonexistent value.
  const showMapping =
    definition.data !== undefined &&
    (definition.data.mappings.length > 0 || definition.data.sourceKind !== 'Local');
  const available = new Set(['fields', 'relations', 'rules', 'history']);
  if (showMapping) available.add('mapping');
  if (mayView) available.add('usage');
  const activeTab = available.has(tab) ? tab : 'fields';

  const firstScreen = definition.data !== undefined;
  useEffect(() => {
    if (!firstScreen) return;
    preloadPart(loadTabs);
    if (!mayView) return;
    preloadPart(loadUsage);
    preloadPart(loadFieldPanel);
  }, [firstScreen, mayView]);

  return (
    <>
      <PageHeader
        title={t('registries.constructor')}
        description={t('registries.constructor.description')}
        back={{ label: t('registries.data.back'), href: `/admin/registries?code=${encodeURIComponent(code)}` }}
        actions={
          <Group gap="xs" align="end">
            {definition.data !== undefined && (
              <Badge variant="light">
                {t('registries.definitionVersion', {
                  version: definition.data.definitionVersion,
                })}
              </Badge>
            )}
          </Group>
        }
      />

      <AsyncBoundary<RegistryDefinitionDto>
        isPending={definition.isPending}
        error={definition.error}
        data={definition.data}
        onRetry={() => void definition.refetch()}
      >
        {(loaded) => (
          <>
            <Group gap="xs" mb="sm">
              <Text fw={600}>{localized(loaded.nameL10n) || loaded.code}</Text>
              <Text size="xs" c="dimmed">
                {loaded.code}
              </Text>
              <Badge variant="light">{loaded.sourceKind}</Badge>
              {loaded.isTemporal && <Badge variant="light">{t('registries.temporal')}</Badge>}
              <CompositionEditorLink code={loaded.code} />
            </Group>

            {/* ⛔ The draft and publish sit BEFORE the tabs, not in the page
                header: they concern everything below, and the header is shared
                among all administrative screens and has no room for a status strip
                there. */}
            <RegistryDraftPanel
              code={loaded.code}
              definitionVersion={loaded.definitionVersion}
              request={request}
              // Without a reason `unsaved` speaks of the other edits; a saved draft is a change by itself.
              waitingFor={!filledIn ? 'incomplete' : unsaved || draft.data?.draft != null ? 'reason' : 'unchanged'}
              saveBlocked={summing.length > 0 ? t('registries.rules.sumOpen', { rules: summing.join(', ') }) : null}
              reason={reason}
              onReasonChange={setReason}
              onSaved={(body, rowVersion) => {
                sentDraft.current = { body, rowVersion };
              }}
            />

            <Tabs value={activeTab} onChange={(value) => setTab(value ?? 'fields')} keepMounted={false}>
              <Tabs.List>
                <Tabs.Tab value="fields">{t('registries.tabFields')}</Tabs.Tab>
                <Tabs.Tab value="relations">{t('registries.tabRelations')}</Tabs.Tab>
                <Tabs.Tab value="rules">{t('registries.tabRules')}</Tabs.Tab>
                {/* ⚠ Mapping is read-only, and for a local registry without mapping it is always empty:
                    a tab that leads to "nothing" only confuses. An external/hybrid
                    registry without mapping keeps it - the empty state there is the answer. */}
                {showMapping && <Tabs.Tab value="mapping">{t('registries.tabMapping')}</Tabs.Tab>}
                <Tabs.Tab value="history">{t('registries.tabHistory')}</Tabs.Tab>
                {/* ⚠ Only with the `Registry.EditDefinition` permission - the same permission as
                    on the server (`GetRegistryUsageHandler`): a tab without the permission
                    would lead to a known refusal. */}
                {mayView && <Tabs.Tab value="usage">{t('registries.tabUsage')}</Tabs.Tab>}
              </Tabs.List>

              <Tabs.Panel value="fields" pt="sm">
                {/*
                  ⛔ Directive D15 §0, rule L10: a refusal of `GET /api/v1/registries`
                  gave `registryOptions === []`, i.e. the list of targets for a
                  `Lookup` field consisted of only "—". The field author saw exactly the same
                  as with a registry that has no neighbour at all, and could not save
                  (`isFieldComplete` requires a target) - and the hint below said
                  "field incomplete", i.e. named the WRONG reason.
                */}
                {registries.error !== null && (
                  <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
                )}

                {units.error !== null && (
                  <ErrorAlert error={units.error} onRetry={() => void units.refetch()} />
                )}

                <RegistryFields
                  definition={loaded}
                  {...(mayView ? { onOpenField: (fieldCode: string) => setPanel(fieldPanelId(fieldCode)) } : {})}
                  canEdit={mayEdit}
                  newFields={newFields}
                  registryOptions={registryOptions}
                  unitOptions={unitOptions}
                  entryCount={entryCount}
                  levelOptions={levelOptions}
                  levelEdits={levelEdits}
                  onChangeLevel={(fieldId, levelCode) => setLevelEdits((all) => ({ ...all, [fieldId]: levelCode }))}
                  roleEdits={roleEdits}
                  onChangeRole={(fieldId, role) => setRoleEdits((all) => ({ ...all, [fieldId]: role }))}
                  onAddField={() => setNewFields((all) => [...all, emptyField()])}
                  onChangeField={(index, field) =>
                    setNewFields((all) => all.map((item, i) => (i === index ? field : item)))
                  }
                  onRemoveField={(index) =>
                    setNewFields((all) => all.filter((_, i) => i !== index))
                  }
                />
              </Tabs.Panel>

              {mayView && loaded.fields.some((field) => fieldPanelId(field.code) === panel) && (
                <Suspense fallback={null}>
                  <RegistryFieldPanel code={loaded.code} fields={loaded.fields} blocked={retireBlocked} />
                </Suspense>
              )}

              <Tabs.Panel value="relations" pt="sm">
                {/* The same as on the Fields tab: without the list of registries there is nothing to choose a target from. */}
                {registries.error !== null && (
                  <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
                )}
                <Suspense fallback={<TabWaits />}>
                  <RegistryRelations
                    definition={loaded}
                    canEdit={mayEdit}
                    registryOptions={registryOptions}
                    linkEdits={linkEdits}
                    onChangeLink={(fieldId, target) =>
                      setLinkEdits((all) => ({ ...all, [fieldId]: target }))
                    }
                    newFields={newFields}
                    entryCount={entryCount}
                    levelOptions={levelOptions}
                    recordsPath={`/admin/registries/${encodeURIComponent(loaded.code)}/entries`}
                    onAddRelation={() => setNewFields((all) => [...all, emptyField('Lookup')])}
                    onChangeField={(index, field) =>
                      setNewFields((all) => all.map((item, i) => (i === index ? field : item)))
                    }
                    onRemoveField={(index) =>
                      setNewFields((all) => all.filter((_, i) => i !== index))
                    }
                  />
                </Suspense>
              </Tabs.Panel>

              <Tabs.Panel value="rules" pt="sm">
                <Suspense fallback={<TabWaits />}>
                  <RegistryRules
                    rules={rules}
                    sums={{
                      registryId: loaded.id,
                      limitOf: loaded.incompleteSum,
                      forms: sums,
                      onChange: (index, values) =>
                        setSums((all) => {
                          const { [index]: _, ...others } = all;
                          return values === null ? others : { ...others, [index]: values };
                        }),
                    }}
                    canEdit={mayEdit}
                    onChange={(index, rule) =>
                      setRules((all) => all.map((item, i) => (i === index ? rule : item)))
                    }
                    onAdd={() => setRules((all) => [...all, emptyRule('Expression')])}
                  />
                </Suspense>
              </Tabs.Panel>

              {showMapping && (
                <Tabs.Panel value="mapping" pt="sm">
                  <TabHint>{t('registries.tabHint.mapping')}</TabHint>
                  <Suspense fallback={<TabWaits />}>
                    <RegistryMappings definition={loaded} />
                  </Suspense>
                </Tabs.Panel>
              )}

              <Tabs.Panel value="history" pt="sm">
                <TabHint>{t('registries.tabHint.history')}</TabHint>
                {/*
                  ⛔ The costliest place on this page: `history.data ?? []` on
                  a refusal gave `entries.length === 0`, and `RegistryHistory`
                  on zero entries says "there were no changes". I.e. a refusal was read
                  as a CLAIM about the change log - exactly where people come with
                  the question "who changed this and why". The order is the same as in
                  `AsyncBoundary`: `error` → `isPending` → data.

                  ⚠ `AsyncBoundary` is unsuitable here: it draws its own
                  `<Title order={4}>`, and the page already has a heading and a `<Title
                  order={2}>` in the tab itself - inserting it would break the heading
                  order (`heading-order`, `a11y` gates).
                */}
                {history.error !== null && (
                  <ErrorAlert error={history.error} onRetry={() => void history.refetch()} />
                )}

                {history.error === null && history.isPending && (
                  <Skeleton height={120} radius="sm" data-registry-history="pending" />
                )}

                {history.error === null && !history.isPending && (
                  <Suspense fallback={<TabWaits />}>
                    <RegistryHistory
                      entries={history.data.items}
                      part={history.data.part}
                      userNames={userNames}
                      usersResolved={!users.isPending}
                    />
                  </Suspense>
                )}
              </Tabs.Panel>

              {mayView && (
                <Tabs.Panel value="usage" pt="sm">
                  <TabHint>{t('registries.tabHint.usage')}</TabHint>
                  <Suspense fallback={<TabWaits />}>
                    <RegistryUsagePanel code={loaded.code} />
                  </Suspense>
                </Tabs.Panel>
              )}
            </Tabs>

            {/* ✎ 29.11 (P-1129-REGDEL): archive and final deletion - only `Registry.Delete` and not under simulation
                (the server rejects every non-GET under simulation). */}
            {mayDelete && <RegistryDeletionPanel code={loaded.code} />}
          </>
        )}
      </AsyncBoundary>
    </>
  );
}
