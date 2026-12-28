import { Suspense, useState, type JSX, type ReactNode } from 'react';
import { Button, Group, Modal, Select, Stack, Text, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { ChangeProjectTimeZoneRequest, PeriodCalendarDto } from '@/api/types';
import { hasProjectGrant } from '@/features/documents/projectGrant';
import { projectsQuery } from '@/features/projects/allProjects';
import { ArchiveSettingsRow } from '@/features/projects/ArchiveSettingsRow';
import { CurrentPeriodSetting } from '@/features/projects/CurrentPeriodSetting';
import { ProjectRolloverSection } from '@/features/projects/ProjectRolloverSection';
import { ProjectWindowSection } from '@/features/projects/ProjectWindowSection';
import { SettingRow, SettingsGroup } from '@/features/projects/SettingRow';
import { StreamEnforcementSection } from '@/features/projects/StreamEnforcementSection';
import { timeZones } from '@/features/projects/timeZones';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { showApiError, showDone } from '@/shared/ui/notify';
import { lazyPart } from '@/shared/ui/lazyPart';

/* Policy manager - via `import()` (`D-132`): pulls `NumberInput`, and is needed only after a click. */
const PeriodPolicyManager = lazyPart(async () => ({
  default: (await import('@/features/projects/PeriodPolicyManager')).PeriodPolicyManager,
}));

/* ✎ B74 P4 (D-576) + ✎ 24.11: project templates with approval in one table - via `import()` for the same reason
   (route budget). */
const ProjectTemplatesTab = lazyPart(async () => ({
  default: (await import('@/features/projects/ProjectTemplatesTab')).ProjectTemplatesTab,
}));

/** The tab the page renders: Templates (templates and approval) or General (period, policy, time zone). */
export type ProjectSettingsView = 'templates' | 'general';

/** Tab section: an `h2` heading and content. */
function Section({ id, title, children }: { readonly id: string; readonly title: string; readonly children: ReactNode }): JSX.Element {
  return (
    <Stack component="section" gap="xs" mb="lg" aria-labelledby={`project-settings-${id}`} data-project-section={id} maw={880}>
      <Title order={2} size="h4" fz="md" id={`project-settings-${id}`}>
        {title}
      </Title>
      {children}
    </Stack>
  );
}

/**
 * ✎ Projects (mockup 08.11, row f5): project settings. ✎ 24.11 (human decision "One templates table"):
 * the former Settings tab is split into two -
 * - `templates`: the project approval route in one row and one table of templates with approval (`ProjectTemplatesTab`);
 * - `general`: current period (Automatic / Pin), project window with owner (✎ project-window, stage 2), month
 *   close policy and time zone.
 * Lifecycle (activation, clone, archive, deletion) - on the Lifecycle tab.
 *
 * ⛔ `F-19`: the permission says WHAT is allowed, and the grant - OVER WHAT. Every action on a project also requires a Manage grant on it -
 * otherwise the button would promise a 403.
 */
export function ProjectSettingsPage({
  projectId,
  view = 'general',
}: {
  readonly projectId: number;
  readonly view?: ProjectSettingsView;
}): JSX.Element | null {
  const queryClient = useQueryClient();
  const session = useSession();

  // T6/#52: the field value is EMPTY on open (directive PK-1 #06 §3) - the existing zone does not suggest a new one.
  const [changingTimeZone, setChangingTimeZone] = useState(false);
  const [newTimeZoneId, setNewTimeZoneId] = useState<string | null>(null);

  // ⛔ `X-07`: all pages, not the first 200 silently.
  const projects = useQuery({ ...projectsQuery });

  const periods = useQuery({
    queryKey: ['periods', projectId],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(projectId)}/periods`),
  });

  const selected = (projects.data?.items ?? []).find((p) => p.id === projectId);

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    await queryClient.invalidateQueries({ queryKey: ['periods', projectId] });
  };

  // T6/#52: allowed while no period has left `Scheduled` (FR-1.1a); the button - only for a draft as a visible proxy.
  const changeTimeZone = useMutation({
    mutationFn: (target: { id: number; timeZoneId: string }) =>
      apiFetch(`/api/v1/projects/${target.id}/timezone`, {
        method: 'PUT',
        body: JSON.stringify({ timeZoneId: target.timeZoneId } satisfies ChangeProjectTimeZoneRequest),
      }),
    onSuccess: async () => {
      await refresh();
      setChangingTimeZone(false);
      setNewTimeZoneId(null);
      showDone(t('periods.timezoneChanged'));
    },
    onError: showApiError,
  });

  if (selected === undefined) return null;

  const manages = can(session.data, 'Project.Manage');
  const managesSelected = hasProjectGrant(session.data ?? undefined, projectId, 'Manage');
  const managesProject = manages && managesSelected;
  // Pinning the current period - `Period.Configure` + Manage grant (`SetCurrentPeriodHandler`), as on Periods.
  const configures = can(session.data, 'Period.Configure') && managesSelected;

  const archivedNote =
    selected.status === 'Archived' ? (
      <Text size="sm" mb="sm" data-settings-readonly="">
        {t('projects.settings.archivedReadOnly')}
      </Text>
    ) : null;

  if (view === 'templates') {
    return (
      <>
        {archivedNote}
        {/* ✎ B74 P4 (D-576): project templates - visible to anyone who opened the tab (`Document.View`); add and detach -
            `Project.Manage` + Manage grant and a non-archived project. ✎ 24.11: approval (project route, route source of
            each template, B155 exception) - in the same table, with the project route permissions (`Project.Manage` + Manage). */}
        <Section id="templates" title={t('projects.templates.title')}>
          <Suspense fallback={null}>
            <ProjectTemplatesTab
              projectId={selected.id}
              readOnly={selected.status === 'Archived' || !managesProject}
              managesProject={managesProject}
              // ✎ project-window: the template rule on a row - only when the server returns the project window.
              rules={
                selected.effectiveWindowOffsetDays === undefined
                  ? undefined
                  : {
                      projectOffsetDays: selected.effectiveWindowOffsetDays,
                      timeZoneId: selected.timeZoneId,
                      monthlyProject: selected.periodKind === 'Monthly',
                      canEdit: managesProject && selected.status !== 'Archived',
                    }
              }
            />
          </Suspense>
        </Section>
      </>
    );
  }

  const archived = selected.status === 'Archived';
  const canChangeTimeZone = selected.status === 'Draft' && managesProject;
  const hasYearEnd = managesProject || manages;

  /* ✎ project-general-ui (mockup `docs/design/hybrid/project-settings`, human 18.12): five groups of compact rows -
     "label · value · status · Change…"; explanations - in "?" and in the action dialog, not on the page. All former actions
     in place, permissions the same (`F-19`: the permission says WHAT, the grant - OVER WHAT). */
  return (
    <>
      {archivedNote}

      <SettingsGroup id="periods" title={t('projects.general.group.periods')}>
        {/* ✎ Period clarity (item c): current period mode - Automatic by date / Pinned to <month> (`D-77`). */}
        <CurrentPeriodSetting projectId={selected.id} calendar={periods.data} canConfigure={configures} />
        {/* ✎ project-window (stage 2): project window - year, offset, window end, owner; system default (13.12). */}
        <ProjectWindowSection
          project={selected}
          calendar={periods.data}
          canManage={managesProject}
          canManageDefault={manages}
          me={session.data ?? undefined}
          canListUsers={can(session.data, 'Security.ManageUsers')}
        />
      </SettingsGroup>

      {/* Month close policy (T6/#37): a change immediately updates month states on the Periods tab (row e1). */}
      {manages && (
        <SettingsGroup id="close-policy" title={t('projects.general.group.closePolicy')}>
          <SettingRow
            id="policies"
            label={t('projects.settings.policy')}
            help={t('projectSettings.policiesActionDesc')}
            value={t('projects.general.policiesValue')}
            actionNode={
              <Suspense fallback={null}>
                <PeriodPolicyManager
                  openerLabel={t('projects.general.manage')}
                  openerAriaLabel={t('projectSettings.policiesAction')}
                  // ✎ f5: date preview - for this project (its calendar is already read above).
                  calendar={periods.data}
                  projectCode={selected.code}
                  // ✎ policy-calendar: month states are recalculated on save only in the active project.
                  projectActive={selected.status === 'Active'}
                  // ✎ project-window: template lane - the place where its rule is edited (same permissions as on Templates).
                  canEditRules={managesProject && !archived}
                />
              </Suspense>
            }
          />
        </SettingsGroup>
      )}

      {/* ✎ project-window (stage 5, §8.5): year transition - draft of the next year, recipients, system defaults. */}
      {hasYearEnd && (
        <SettingsGroup id="year-end" title={t('projects.general.group.yearEnd')}>
          <ProjectRolloverSection project={selected} canManage={managesProject} canManageDefault={manages} />
        </SettingsGroup>
      )}

      <SettingsGroup id="time-zone-archive" title={t('projects.general.group.zoneArchive')}>
        <SettingRow
          id="time-zone"
          label={t('periods.timeZone')}
          help={canChangeTimeZone ? t('projects.settings.timeZoneDesc') : t('projects.settings.timeZoneFixed')}
          value={<span data-project-time-zone="">{selected.timeZoneId}</span>}
          sub={canChangeTimeZone ? null : t('projects.settings.timeZoneFixed')}
          action={
            canChangeTimeZone ? { name: t('periods.timezoneChange'), onClick: () => setChangingTimeZone(true) } : null
          }
        />
        {manages && <ArchiveSettingsRow />}
      </SettingsGroup>

      {/* ✎ project-window (stage 4, human decision 13.12): strict PI stream rules. An older server without the field
          `streamEnforcement` - there is no group. */}
      {selected.streamEnforcement !== undefined && (
        <SettingsGroup id="pi-data" title={t('projects.general.group.piData')}>
          <StreamEnforcementSection project={selected} canManage={managesProject} />
        </SettingsGroup>
      )}

      <Modal opened={changingTimeZone} onClose={() => setChangingTimeZone(false)} title={t('periods.timezoneChange')}>
        <Text size="sm" mb="sm">
          {t('periods.timezoneChangeHint')}
        </Text>
        <Select
          required
          searchable
          limit={50}
          label={t('periods.timeZone')}
          data={timeZones()}
          value={newTimeZoneId}
          onChange={setNewTimeZoneId}
          data-autofocus
        />
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setChangingTimeZone(false)}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={newTimeZoneId === null}
            loading={changeTimeZone.isPending}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the dialog is always mounted, "Cancel" does not reset the zone - the button of a closed `Modal` (~200 ms
              // in the DOM) changed the project zone after the person had already declined.
              if (!changingTimeZone || changeTimeZone.isPending) return;
              if (newTimeZoneId !== null) changeTimeZone.mutate({ id: selected.id, timeZoneId: newTimeZoneId });
            }}
          >
            {t('periods.timezoneChange')}
          </Button>
        </Group>
      </Modal>
    </>
  );
}
