import { useState, type JSX } from 'react';
import { Anchor, Button, Group, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { templateVersionsQuery } from './templateQueries';
import type { TemplateVersionSummary } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TruncatedListNote } from '@/shared/ui/TruncatedListNote';
import { t } from '@/shared/i18n';
import { NewTemplateVersionModal } from './NewTemplateVersionModal';
import { TemplateExportButton } from './TemplateExportButton';
import { versionLabel } from './versionLabel';
import './templateVersionsTimeline.css';

/** The version structure page address — the same as in the template list. */
function templateVersionHref(templateId: number, versionId: number): string {
  return `/admin/templates/${String(templateId)}/versions/${String(versionId)}`;
}

/**
 * Template versions on its card (`U-19`).
 *
 * ⛔ The template page knew LESS than the list row it was reached
 * from: the list has versions with links and "New version", the card has
 * only the code and the number of dependants. The only way to the structure editor was back
 * through the list.
 *
 * ⚠ The request is THE SAME as on other screens (`templateVersionsQuery`, key `versionsOf`, all pages — PSS-19c):
 * going to the card takes the versions from the cache, and creating a version from here refreshes all screens with one invalidation.
 *
 * ⛔ "New version" — only with `editable`, and this is the same check
 * `can(session, 'Template.Edit')` as in the list; it is decided by the page, not by
 * this component, so that the rule lives in one place per screen.
 *
 * ⚠ The button is `variant="default"`: the main card action is "Rename template" in the
 * header, and `L1` allows exactly one `filled` on a screen.
 */
/**
 * All template versions — one request per card: it is read by both the version timeline
 * and the card header (the state badge, "Continue draft", b4b).
 */
export function useTemplateVersions(templateId: number) {
  return useQuery(templateVersionsQuery(templateId));
}

export function TemplateVersionsSection({
  templateId,
  editable,
  newVersionIsPrimary = false,
  templateCode = 'template',
}: {
  templateId: number;
  editable: boolean;
  /** The template code — only for the fallback export file name (the main one is named by the server). */
  templateCode?: string;
  /**
   * b4b (mockup: "New draft from vX" — the main card action when there is no draft):
   * then "New version" is a filled button; when a draft exists, the main one is
   * "Continue draft" in the header, and this one stays secondary (one filled, L1).
   */
  newVersionIsPrimary?: boolean;
}): JSX.Element {
  const [creating, setCreating] = useState(false);

  const versions = useTemplateVersions(templateId);

  const items = versions.data?.items;

  /** The latest version — the next one is cloned from it (the `TemplatesPage` rule). */
  const latest = items === undefined || items.length === 0 ? null : (items[items.length - 1]?.id ?? null);

  /*
   * ✎ b4b (mockup `screens-templates.js`, `timeline`): a version timeline from newest to
   * oldest instead of a table. "Current" — the latest published: new
   * documents are created from it. The contract gives no change description or author (D15-06) — they do not exist.
   */
  const newestFirst = items === undefined ? undefined : [...items].reverse();
  const current = newestFirst?.find((version) => version.status === 'Published')?.id ?? null;
  return (
    <Stack gap="xs" data-template-versions>
      <Group justify="space-between">
        {/* ⚠ h2 under the template card h1 (axe `heading-order`, a11y batch-4 pass); the look of h4. */}
        <Title order={2} size="h4">{t('templates.versions')}</Title>

        {editable && (
          <Button variant={newVersionIsPrimary ? 'filled' : 'default'} onClick={() => setCreating(true)}>
            {t('templates.newVersion')}
          </Button>
        )}
      </Group>

      <AsyncBoundary<TemplateVersionSummary[]>
        isPending={versions.isPending}
        error={versions.error}
        data={newestFirst}
        isEmpty={(rows) => rows.length === 0}
        emptyTitle={t('templates.versionsEmpty')}
        emptyHint={t('templates.versionsEmptyHint')}
        onRetry={() => void versions.refetch()}
      >
        {(rows) => (
          <ol className="tpl-tl" data-template-timeline="">
            {rows.map((version) => {
              const kind =
                version.id === current ? 'current' : version.status === 'Draft' ? 'draft' : 'old';

              return (
                <li key={version.id} data-version-kind={kind}>
                  <span className="tpl-tl-pt" aria-hidden="true">
                    <span className="tpl-tl-dot" data-kind={kind} />
                  </span>
                  <Stack gap="xs" miw={0}>
                    <Group gap="xs" wrap="wrap">
                      <Anchor
                        component={Link}
                        to={templateVersionHref(templateId, version.id)}
                        className="tpl-tl-version"
                        {...(kind === 'old' ? { c: 'dimmed' } : {})}
                      >
                        {versionLabel(version)}
                      </Anchor>
                      <StatusBadge kind="version" state={version.status} quiet />
                      {kind === 'current' && (
                        <Text size="xs" c="dimmed">
                          {t('templates.currentVersion')}
                        </Text>
                      )}
                      {/* The version package export (`Template.View`, the component hides the button itself). */}
                      <TemplateExportButton
                        templateVersionId={version.id}
                        templateCode={templateCode}
                        version={version.version}
                      />
                      {/* ✎ AC-14: the look edits counter is technical, it is not in the list (it stays in the version details). */}
                    </Group>
                    {version.publishedAt !== null && (
                      <Text size="xs" c="dimmed">
                        {t('templates.versionPublishedAt')} <Timestamp value={version.publishedAt} />
                      </Text>
                    )}
                  </Stack>
                </li>
              );
            })}
          </ol>
        )}
      </AsyncBoundary>
      {/* PSS-19c / L4: the versions were read only up to the safeguard — said directly (newer ones — at the end of the list). */}
      <TruncatedListNote list={versions.data} />
      <NewTemplateVersionModal
        templateId={creating ? templateId : null}
        cloneFrom={latest}
        onClose={() => setCreating(false)}
      />
    </Stack>
  );
}
