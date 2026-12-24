import { useState, type JSX } from 'react';
import { Badge, Button, Group, Menu } from '@mantine/core';
import { DisabledReason } from '@/features/common/DisabledReason';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { badgeLook, statusTone } from '@/shared/ui/StatusBadge';
import { PermitEditorHead } from '../shell/PermitEditorHead';
import { isNeverPublished } from '../lib/typeStatus';
import { useMayEditPermitTypes, useMayPublishPermitTypes } from '../permitRights';
import { PermitsPaths } from '../shell/permitPaths';
import { validateDraft, validateForPublish, type DraftProblem } from './draftModel';
import { useEditorActions } from './editorActions';
import { problemText } from './problemText';
import { useTypeEditorApi } from './editorContext';
import { secondaryTextOf, textOf } from './labels';
import { SaveStatus } from './SaveStatus';
import './typeEditor.css';

/** /** Version badge: "Draft v2" for a draft, "Published v1" for a published one. */
function VersionBadge({ draft, version }: { readonly draft: boolean; readonly version: number }): JSX.Element {
  const state = draft ? 'Draft' : 'Published';
  const look = badgeLook(statusTone('version', state));
  return (
    <Badge
      size="sm"
      variant="transparent"
      radius="xs"
      c={look.text}
      bg={look.bg}
      styles={{
        root: {
          height: 20,
          paddingInline: 'var(--mantine-spacing-xs)',
          border: `1px solid ${look.border}`,
          textTransform: 'none',
          letterSpacing: 'normal',
          fontWeight: 500,
          fontSize: 'var(--mantine-font-size-xs)',
        },
      }}
      data-version-state={state}
    >
      {`${draft ? t('status.version.Draft') : t('status.version.Published')} v${version}`}
    </Badge>
  );
}

/**
 * Header of the type designer (mockup: `.editor-head`): back, name + second language, version badge, the
 * save row, "Check" and "Publish…" actions. Dialog buttons call `EditorActions` (PM-08c).
 */
export function TypeEditorHeader(): JSX.Element {
  const api = useTypeEditorApi();
  const actions = useEditorActions();
  const [checked, setChecked] = useState<DraftProblem[] | null>(null);
  const { type, draft, editable, save, problems } = api;
  // `editable` — the type state (draft); only someone with the permission and not in simulation may write.
  const mayEdit = useMayEditPermitTypes();
  const mayPublish = useMayPublishPermitTypes();
  const writable = editable && mayEdit;

  const title = textOf(draft.nameL10n) || type.code;
  const subtitle = secondaryTextOf(draft.nameL10n, title);
  const version = editable ? (type.draftVersion ?? type.version + 1) : type.version;
  // Only a type that was never published can be deleted (server: `ECR-PRM-4094` for a published one).
  const deletable = writable && isNeverPublished(type);

  const check = (): void => setChecked([...validateDraft(draft, { typeCode: type.code, headerRoles: type.headerRoles }), ...validateForPublish(draft, type.headerRoles)]);

  return (
    <>
      <PermitEditorHead
        back={{ label: t('permits.back.types'), href: PermitsPaths.types }}
        title={title}
        subtitle={subtitle === '' ? undefined : subtitle}
        badge={<VersionBadge draft={editable} version={version} />}
        progress={
          <SaveStatus
            save={save}
            updatedAt={type.updatedAt}
            problemCount={problems.length}
            onRetry={api.retry}
            onReload={() => void api.reload()}
          />
        }
        actions={
          <Group gap="xs">
            {writable && (
              <Button variant="default" onClick={check}>
                {t('permits.editor.actions.check')}
              </Button>
            )}
            {/* ⛔ U-6 (audit 2026-11): `DisabledReason` — the button is in focus, the reason in `aria-describedby`, the click is swallowed. */}
            {writable && (
              <DisabledReason reason={mayPublish ? null : t('permits.editor.actions.publishNoRight')}>
                <Button onClick={actions.openPublish}>{t('permits.editor.actions.publish')}</Button>
              </DisabledReason>
            )}
            {!editable && mayEdit && <Button onClick={actions.openNewVersion}>{t('permits.editor.actions.newVersion')}</Button>}
            {deletable && (
              <Menu position="bottom-end" withinPortal>
                <Menu.Target>
                  <Button variant="default" aria-label={t('permits.editor.actions.more')}>
                    …
                  </Button>
                </Menu.Target>
                <Menu.Dropdown>
                  <Menu.Item color="statusError" onClick={actions.openDeleteType}>
                    {t('permits.editor.actions.deleteType')}
                  </Menu.Item>
                </Menu.Dropdown>
              </Menu>
            )}
          </Group>
        }
      />
      {checked !== null && (
        <Banner
          tone={checked.length === 0 ? 'success' : 'warning'}
          title={checked.length === 0 ? t('permits.editor.check.ok') : t('permits.editor.problems.title', { count: checked.length })}
          text={
            checked.length === 0 ? undefined : (
              <ul className="pt-list">
                {checked.map((problem, index) => (
                  <li key={`${problem.messageKey}-${index}`}>{problemText(problem)}</li>
                ))}
              </ul>
            )
          }
          dismiss={{ label: t('permits.editor.check.dismiss'), onDismiss: () => setChecked(null) }}
        />
      )}
    </>
  );
}
