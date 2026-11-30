import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Code, Group, List, Loader, Modal, Stack, Text, Textarea, TextInput } from '@mantine/core';
import type { RegistryDeletionBlocker } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError } from '@/shared/ui/notify';
import {
  useRegistryDeletionAction,
  useRegistryDeletionPreview,
  type RegistryDeletionAction,
} from './registryDeletion';

/** Найдовша причина — та сама межа, що на сервері (`RegistryDeletionHandler.MaxReasonLength`). */
const MaxReasonLength = 500;

/** Ключ відмови «спершу архівуйте» (`RegistryDeletionHandler.NotArchivedKey`). */
const NotArchivedKey = 'err.ECR-REG-0409.registryNotArchived';

/** Місце коду в перекладі підпису: переклад може ставити `{code}` будь-де в реченні. */
const CodeMarker = '⁣';

/** Назви видів блокерів — літеральні ключі (каталог рядків бачить кожен). */
const KindLabels: Readonly<Record<string, () => string>> = {
  templateColumn: () => t('registries.deletion.kind.templateColumn'),
  headerField: () => t('registries.deletion.kind.headerField'),
  registryField: () => t('registries.deletion.kind.registryField'),
  registryUse: () => t('registries.deletion.kind.registryUse'),
  methodologyScript: () => t('registries.deletion.kind.methodologyScript'),
  expression: () => t('registries.deletion.kind.expression'),
  externalSource: () => t('registries.deletion.kind.externalSource'),
  externalKey: () => t('registries.deletion.kind.externalKey'),
  permit: () => t('registries.deletion.kind.permit'),
  documentData: () => t('registries.deletion.kind.documentData'),
  methodology: () => t('registries.deletion.kind.methodology'),
  registryLink: () => t('registries.deletion.kind.registryLink'),
  system: () => t('registries.deletion.kind.system'),
  foreignKey: () => t('registries.deletion.kind.foreignKey'),
};

function kindLabel(kind: string): string {
  return KindLabels[kind]?.() ?? kind;
}

/** Підпис звичайним текстом, у якому моноширинний лише сам код довідника. */
function CodeLabel({ text, code }: { readonly text: string; readonly code: string }): JSX.Element {
  const [before, ...rest] = text.split(CodeMarker);
  if (rest.length === 0) return <>{text}</>;

  return (
    <>
      {before}
      <Code data-registry-delete-code="">{code}</Code>
      {rest.join(code)}
    </>
  );
}

const Titles: Readonly<Record<RegistryDeletionAction, (code: string) => string>> = {
  archive: (code) => t('registries.deletion.archiveTitle', { code }),
  restore: (code) => t('registries.deletion.restoreTitle', { code }),
  purge: (code) => t('registries.deletion.purgeTitle', { code }),
};

const ConfirmLabels: Readonly<Record<RegistryDeletionAction, () => string>> = {
  archive: () => t('registries.deletion.confirmArchive'),
  restore: () => t('registries.deletion.confirmRestore'),
  purge: () => t('registries.deletion.confirmPurge'),
};

/**
 * ✎ 29.11 (P-1129-REGDEL): діалог кроку «Архівувати» / «Повернути» / «Видалити остаточно» (право `Registry.Delete`).
 *
 * ⛔ Перед дією — свіжий перегляд: власні рядки (що зникне), посилання, що заважають (вид і місце), і ключ причини для
 * САМЕ цього кроку. Є причина — вона видима, кнопка недоступна (сервер однаково відмовить 409). Остаточне видалення —
 * лише архівованого довідника, з ТОЧНО набраним кодом і причиною; архів і повернення — з причиною.
 */
export function RegistryDeletionModal({
  code,
  action,
  opened,
  onClose,
  onDone,
}: {
  readonly code: string;
  readonly action: RegistryDeletionAction;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onDone: () => void;
}): JSX.Element {
  const preview = useRegistryDeletionPreview(code, opened);
  const mutation = useRegistryDeletionAction(code, action, onDone);
  const busy = usePendingLoading(mutation.isPending);
  const [typed, setTyped] = useState('');
  const [reason, setReason] = useState('');

  useEffect(() => {
    if (opened) {
      setTyped('');
      setReason('');
    }
  }, [opened]);

  useEffect(() => {
    if (mutation.error !== null) showApiError(mutation.error);
  }, [mutation.error]);

  const data = preview.data;
  const blocker =
    data === undefined
      ? undefined
      : action === 'archive'
        ? data.archiveBlocker
        : action === 'restore'
          ? data.restoreBlocker
          : data.purgeBlocker;
  const blocked = blocker !== null;
  const ready = !blocked && reason.trim().length > 0 && (action !== 'purge' || typed === code);
  const blockers: readonly RegistryDeletionBlocker[] = data?.blockers ?? [];

  return (
    <Modal opened={opened} onClose={onClose} title={Titles[action](code)} size="lg">
      <Stack gap="sm" data-registry-delete-dialog={action}>
        {action === 'purge' ? (
          <Alert color="statusError" variant="light" data-registry-delete-irreversible="">
            {t('registries.deletion.irreversible')}
          </Alert>
        ) : (
          <Text size="sm">
            {action === 'archive' ? t('registries.deletion.archiveExplain') : t('registries.deletion.restoreExplain')}
          </Text>
        )}

        {preview.isPending && (
          <Group gap="xs">
            <Loader size="xs" />
            <Text size="sm">{t('registries.deletion.loading')}</Text>
          </Group>
        )}
        {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}

        {data !== undefined && (
          <>
            {action === 'purge' && blocker === NotArchivedKey && (
              <Alert color="statusWarning" data-registry-delete-blocker="notArchived">
                {t('registries.deletion.notArchivedHint')}
              </Alert>
            )}

            {action !== 'restore' && blockers.length > 0 && (
              <Alert color="statusWarning" data-registry-delete-blocker="references">
                <Text size="sm" fw={500}>
                  {t('registries.deletion.blockers')}
                </Text>
                <List size="sm">
                  {blockers.map((b) => (
                    <List.Item key={`${b.kind}-${b.location}`}>
                      {t('registries.deletion.blocker', { kind: kindLabel(b.kind), location: b.location, count: b.count })}
                    </List.Item>
                  ))}
                </List>
              </Alert>
            )}

            {action === 'purge' && (data.reported ?? []).length > 0 && (
              <Alert color="gray" variant="light" data-registry-delete-blocker="reported">
                <Text size="sm" fw={500}>
                  {t('registries.deletion.reported')}
                </Text>
                <List size="sm">
                  {(data.reported ?? []).map((b) => (
                    <List.Item key={`${b.kind}-${b.location}`}>
                      {t('registries.deletion.blocker', { kind: kindLabel(b.kind), location: b.location, count: b.count })}
                    </List.Item>
                  ))}
                </List>
              </Alert>
            )}

            {action !== 'restore' && (
              <>
                <Text size="sm" data-registry-delete-counts="">
                  {t('registries.deletion.counts', {
                    entries: data.counts.entries,
                    values: data.counts.values,
                    keys: data.counts.entryKeys,
                    links: data.counts.entryLinks,
                    fields: data.counts.fields,
                    rules: data.counts.rules,
                    drafts: data.counts.drafts,
                    grants: data.counts.grants,
                  })}
                </Text>
                <Text size="sm" c="dimmed">
                  {t('registries.deletion.history', { history: data.counts.historyRows })}
                </Text>
              </>
            )}
          </>
        )}

        <Textarea
          label={t('registries.deletion.reason')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={MaxReasonLength}
          autosize
          minRows={2}
          required
          disabled={blocked}
        />
        {action === 'purge' && (
          <TextInput
            label={<CodeLabel text={t('registries.deletion.typeCode', { code: CodeMarker })} code={code} />}
            value={typed}
            onChange={(event) => setTyped(event.currentTarget.value)}
            autoComplete="off"
            spellCheck={false}
            styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
            disabled={blocked}
            data-autofocus
          />
        )}
      </Stack>
      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          {...(action === 'purge' ? { color: 'statusError' } : {})}
          disabled={!ready}
          loading={busy}
          onClick={() =>
            mutation.mutate(action === 'purge' ? { reason: reason.trim(), code: typed } : { reason: reason.trim() })
          }
        >
          {ConfirmLabels[action]()}
        </Button>
      </Group>
    </Modal>
  );
}
