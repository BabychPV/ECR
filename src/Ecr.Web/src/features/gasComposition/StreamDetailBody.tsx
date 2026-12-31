import { useEffect, useState, type JSX } from 'react';
import { Badge, Button, Group, Modal, Stack, Table, Text, TextInput, Title, Tooltip, VisuallyHidden } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showApiError } from '@/shared/ui/notify';
import {
  deleteVersion,
  deviates,
  lastMonthOf,
  monthOf,
  renameCase,
  streamNumber,
  type GasCase,
  type GasChangeResult,
  type GasComponent,
  type GasStreamDetail,
  type GasSumCheck,
  type GasVersion,
} from './api';
import { isChangedMeanwhile, useRereadIfGone, useRereadStream } from './changedMeanwhile';
import { GoneMeanwhile } from './GoneMeanwhile';
import { rounded, sumText } from './sumText';
import { VersionEditorModal, type VersionEditorTarget } from './VersionEditorModal';

interface Props {
  readonly stream: GasStreamDetail;
  readonly components: readonly GasComponent[];
  /** How Σ is compared with 100 %; `null` — not known. */
  readonly sumCheck: GasSumCheck | null;
  readonly onChanged: (result: GasChangeResult) => void;
  /** The stream in which a form with typed values is open, `undefined` — none: the page keeps the drawer while it is. */
  readonly onTyping?: (streamId: number | undefined) => void;
}

const yesNo = (value: boolean): string => (value ? t('gasComposition.yes') : t('gasComposition.no'));

/** What happens after a version is deleted — in words, without "to no end" dates. */
function deleteText(deleting: { version: GasVersion; previous: GasVersion | undefined } | null): string {
  if (deleting === null) return '';
  const { version, previous } = deleting;
  if (previous !== undefined && previous.validTo === version.validFrom) {
    return version.validTo === null || version.validTo === undefined
      ? t('gasComposition.deleteVersionExtendsOpen', { from: monthOf(previous.validFrom) })
      : t('gasComposition.deleteVersionExtends', { to: lastMonthOf(version.validTo) });
  }
  return version.validTo === null || version.validTo === undefined
    ? t('gasComposition.deleteVersionLast')
    : t('gasComposition.deleteVersionGap', { to: lastMonthOf(version.validTo) });
}

/**
 * Stream drawer (D-610): attributes and cases, each — a version scale "from → to" (current, closed, Σ). Actions: new version
 * (a copy of the previous), open/change, delete (the previous one is extended), new case, rename case.
 */
export default function StreamDetailBody({ stream, components, sumCheck, onChanged, onTyping }: Props): JSX.Element {
  const [editor, setEditor] = useState<VersionEditorTarget | null>(null);
  const [deleting, setDeleting] = useState<{ version: GasVersion; previous: GasVersion | undefined } | null>(null);
  const [renaming, setRenaming] = useState<GasCase | null>(null);
  const [newName, setNewName] = useState('');
  // By name: an answer that comes after its dialog was closed says nothing about the case whose dialog is open now.
  const [goneCase, setGoneCase] = useState<string | null>(null);
  const caseGone = renaming !== null && renaming.name === goneCase;

  const typingIn = editor !== null || renaming !== null ? stream.id : undefined;
  useEffect(() => {
    onTyping?.(typingIn);
    return () => onTyping?.(undefined);
  }, [onTyping, typingIn]);

  const reread = useRereadStream();
  const rereadIfGone = useRereadIfGone();

  const remove = useMutation({
    mutationFn: (version: GasVersion) => deleteVersion(version.id, version.version),
    onSuccess: (result) => {
      setDeleting(null);
      onChanged(result);
    },
    onError: async (error) => {
      showApiError(error);
      const gone = rereadIfGone(error);
      if (!gone && !isChangedMeanwhile(error)) return;
      // Deleting is asked again from the values stored now.
      setDeleting(null);
      if (gone) return;
      await reread(stream.id);
    },
  });

  const rename = useMutation({
    mutationFn: ({ from, to }: { from: GasCase; to: string }) => renameCase(stream.id, from.name, to, from.version),
    onSuccess: (result, { from }) => {
      setRenaming((shown) => (shown?.name === from.name ? null : shown));
      onChanged(result);
    },
    onError: async (error, { from }) => {
      showApiError(error);
      if (rereadIfGone(error)) {
        setGoneCase(from.name);
        return;
      }
      if (!isChangedMeanwhile(error)) return;
      // The new name stays; the case it belongs to is the one stored now.
      const read = await reread(stream.id);
      if (read === null) return;
      const now = read.cases.find((c) => c.name === from.name);
      if (now === undefined) setGoneCase(from.name);
      else setRenaming((shown) => (shown?.name === from.name ? now : shown));
    },
  });
  const renameLoading = usePendingLoading(rename.isPending);

  return (
    <Stack gap="md" data-testid="gas-stream-detail">
      <KeyValue
        items={[
          { label: t('gasComposition.detail.streamId'), value: String(stream.streamId), mono: true },
          { label: t('gasComposition.col.number'), value: streamNumber(stream.number) ?? '—' },
          {
            label: t('gasComposition.location'),
            value: stream.isOnshore ? t('gasComposition.onshore') : t('gasComposition.offshore'),
          },
          { label: t('gasComposition.sour'), value: yesNo(stream.isSour) },
          { label: t('gasComposition.detail.hmb'), value: yesNo(stream.isHmb) },
          { label: t('gasComposition.detail.hmbDoc'), value: stream.hmbDoc ?? '—' },
          { label: t('gasComposition.detail.group'), value: stream.group === null || stream.group === undefined ? '—' : String(stream.group) },
          { label: t('gasComposition.detail.hidden'), value: yesNo(stream.hidden) },
        ]}
      />

      <Group justify="space-between" align="center">
        <Title order={3} size="h5">
          {t('gasComposition.cases')}
        </Title>
        {stream.canEdit && (
          <Button size="xs" variant="default" onClick={() => setEditor({ kind: 'newCase' })} data-testid="gas-new-case">
            {t('gasComposition.newCase')}
          </Button>
        )}
      </Group>

      {stream.cases.length === 0 && (
        <Text size="sm" c="dimmed">
          {t('gasComposition.noCases')}
        </Text>
      )}

      {stream.cases.map((item) => {
        const last = item.versions[item.versions.length - 1];
        const caseLocked = item.versions.some((v) => v.locks.length > 0);
        return (
          <Stack key={item.name} gap="xs" data-testid="gas-case" data-case={item.name}>
            <Group justify="space-between" align="center" wrap="wrap" gap="xs">
              <Text fw={600}>{item.name}</Text>
              {stream.canEdit && (
                <Group gap="xs">
                  {!caseLocked && (
                    <Button
                      size="xs"
                      variant="subtle"
                      onClick={() => {
                        setNewName(item.name);
                        setGoneCase(null);
                        setRenaming(item);
                      }}
                    >
                      {t('gasComposition.renameCase')}
                    </Button>
                  )}
                  <Button
                    size="xs"
                    variant="light"
                    data-testid="gas-add-version"
                    onClick={() => setEditor({ kind: 'new', caseName: item.name, copyFrom: last })}
                  >
                    {t('gasComposition.addVersion')}
                  </Button>
                </Group>
              )}
            </Group>
            <Table withTableBorder verticalSpacing={4} aria-label={t('gasComposition.caseName') + ': ' + item.name}>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th scope="col">{t('gasComposition.from')}</Table.Th>
                  <Table.Th scope="col">{t('gasComposition.to')}</Table.Th>
                  <Table.Th scope="col" ta="end">
                    {t('gasComposition.sum')}
                  </Table.Th>
                  <Table.Th scope="col">
                    <VisuallyHidden>{t('common.actions')}</VisuallyHidden>
                  </Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {[...item.versions].reverse().map((version) => {
                  const index = item.versions.indexOf(version);
                  const previous = index > 0 ? item.versions[index - 1] : undefined;
                  const locked = version.locks.length > 0;
                  const off = deviates(Number(version.sum), sumCheck);
                  const readOnly = !stream.canEdit || locked;
                  return (
                    <Table.Tr key={version.id} data-testid="gas-version-row" data-from={version.validFrom}>
                      <Table.Td>
                        <Text size="sm" span>
                          {monthOf(version.validFrom)}
                        </Text>
                      </Table.Td>
                      <Table.Td>
                        {version.validTo === null || version.validTo === undefined ? (
                          <Badge size="sm" variant="light" color="statusSuccess">
                            {t('gasComposition.current')}
                          </Badge>
                        ) : (
                          <Text size="sm" span>
                            {lastMonthOf(version.validTo)}
                          </Text>
                        )}
                      </Table.Td>
                      <Table.Td ta="end">
                        {version.noComposition ? (
                          <Tooltip label={sumText(0, sumCheck)} multiline w={320}>
                            <Badge size="sm" variant="light" color="statusWarning">
                              {t('gasComposition.noComposition')}
                            </Badge>
                          </Tooltip>
                        ) : (
                          <>
                            <Text size="sm" span {...(off ? { c: 'statusWarning', fw: 600 } : {})}>
                              {rounded(Number(version.sum))}
                            </Text>
                            {off && (
                              <Tooltip label={sumText(Number(version.sum), sumCheck)} multiline w={320}>
                                <Badge size="sm" variant="light" color="statusWarning" ml="xs" data-testid="gas-version-off">
                                  {t('gasComposition.statDeviating')}
                                </Badge>
                              </Tooltip>
                            )}
                          </>
                        )}
                        {locked && (
                          <Tooltip label={t('gasComposition.lockedHint')} multiline w={260}>
                            <Badge size="sm" variant="outline" color="gray" ml="xs" data-testid="gas-version-lock">
                              {t('gasComposition.locked', { periods: version.locks.map((l) => l.period).join(', ') })}
                            </Badge>
                          </Tooltip>
                        )}
                      </Table.Td>
                      <Table.Td>
                        <Group gap="xs" justify="flex-end" wrap="nowrap">
                          <Button
                            size="xs"
                            variant="subtle"
                            onClick={() =>
                              setEditor({ kind: 'edit', caseName: item.name, version, previous, readOnly })
                            }
                          >
                            {readOnly ? t('gasComposition.view') : t('gasComposition.edit')}
                          </Button>
                          {!readOnly && (
                            <Button
                              size="xs"
                              variant="subtle"
                              color="statusError"
                              onClick={() => {
                                remove.reset();
                                setDeleting({ version, previous });
                              }}
                            >
                              {t('gasComposition.deleteVersion')}
                            </Button>
                          )}
                        </Group>
                      </Table.Td>
                    </Table.Tr>
                  );
                })}
              </Table.Tbody>
            </Table>
          </Stack>
        );
      })}

      <VersionEditorModal
        streamId={stream.id}
        target={editor}
        components={components}
        sumCheck={sumCheck}
        onClose={() => setEditor(null)}
        onSaved={(result) => {
          setEditor(null);
          onChanged(result);
        }}
      />

      <ConfirmModal
        opened={deleting !== null}
        title={t('gasComposition.deleteVersionTitle', { from: deleting === null ? '' : monthOf(deleting.version.validFrom) })}
        verb={t('common.delete')}
        isPending={remove.isPending}
        onConfirm={() => {
          if (deleting !== null) remove.mutate(deleting.version);
        }}
        onClose={() => setDeleting(null)}
      >
        <Text size="sm">
          {deleteText(deleting)}
        </Text>
      </ConfirmModal>

      <Modal
        opened={renaming !== null}
        onClose={() => setRenaming(null)}
        title={t('gasComposition.renameCaseTitle', { case: renaming?.name ?? '' })}
      >
        <Stack gap="sm">
          <TextInput
            label={t('gasComposition.caseName')}
            value={newName}
            maxLength={100}
            data-autofocus
            onChange={(event) => setNewName(event.currentTarget.value)}
          />
          <GoneMeanwhile shown={caseGone} />
          <Group justify="flex-end">
            <Button variant="default" onClick={() => setRenaming(null)}>
              {t('common.cancel')}
            </Button>
            <Button
              disabled={caseGone || newName.trim().length === 0 || rename.isPending}
              loading={renameLoading}
              onClick={() => {
                if (caseGone || renaming === null || rename.isPending) return;
                rename.mutate({ from: renaming, to: newName.trim() });
              }}
            >
              {t('gasComposition.editor.save')}
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Stack>
  );
}
