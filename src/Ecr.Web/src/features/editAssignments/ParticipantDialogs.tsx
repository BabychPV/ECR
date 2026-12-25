import { useRef, useState, type JSX } from 'react';
import { Button, Group, Modal, Radio, Select, Stack, Text, TextInput } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { MinCandidateQuery, getCandidates } from './api';
import { levelLabel } from './model';
import { AssignmentLevels, type AssignmentLevel, type Candidate } from './types';

type LocalizedText = components['schemas']['LocalizedText'];

/** Document sheet with its tables (for choosing the participant's scope). */
export interface ParticipantSheet {
  readonly code: string;
  readonly name: string;
  readonly tables?: readonly { readonly tableCode: string; readonly tableNameL10n?: LocalizedText | null }[];
}

/** What is chosen in the participant dialog. */
export interface ParticipantChoice {
  readonly user: Candidate;
  readonly level: AssignmentLevel;
  readonly sheetCode: string | null;
  readonly tableCode: string | null;
}

/** Search for one user among the document's candidates (≥ 2 characters; the server returns ≤ 20, without email/SID). */
function UserPicker({
  documentId,
  picked,
  onPick,
  nextFocus,
}: {
  readonly documentId: number;
  readonly picked: Candidate | null;
  readonly onPick: (user: Candidate | null) => void;
  /** Where to go after choosing a person (the found person's button disappears together with the list). */
  readonly nextFocus: () => HTMLElement | null;
}): JSX.Element {
  const [query, setQuery] = useState('');
  const input = useRef<HTMLInputElement>(null);
  const change = useRef<HTMLButtonElement>(null);
  // PB2-P2-3: the chosen person's button is removed from the tree - without this focus fell on BODY. After the choice - the next
  // form step (level / confirmation), after «Change» - the search field again.
  const pick = (user: Candidate | null): void => {
    onPick(user);
    window.setTimeout(() => {
      if (user === null) input.current?.focus();
      else (nextFocus() ?? change.current)?.focus();
    }, 0);
  };
  const [debounced] = useDebouncedValue(query.trim(), 250);
  const search = useQuery({
    queryKey: queryKeys.editAssignments.candidates(documentId, debounced),
    queryFn: () => getCandidates(documentId, debounced),
    enabled: debounced.length >= MinCandidateQuery,
  });

  if (picked !== null) {
    return (
      <Group gap="xs" data-testid="participant-picked">
        <Text size="sm" fw={500}>
          {picked.displayName}
        </Text>
        <Button size="xs" variant="subtle" ref={change} onClick={() => pick(null)}>
          {t('editAssign.participant.change')}
        </Button>
      </Group>
    );
  }

  return (
    <Stack gap="xs">
      <TextInput
        label={t('editAssign.participant.who')}
        description={t('editAssign.wizard.searchHint')}
        value={query}
        onChange={(event) => setQuery(event.currentTarget.value)}
        ref={input}
        data-autofocus
      />
      {debounced.length >= MinCandidateQuery && (search.data?.items ?? []).length > 0 ? (
        <Group gap="xs" role="group" aria-label={t('editAssign.wizard.found')}>
          {(search.data?.items ?? []).map((c) => (
            <Button key={c.userId} size="xs" variant="default" onClick={() => pick(c)}>
              {c.displayName}
            </Button>
          ))}
        </Group>
      ) : null}
      {debounced.length >= MinCandidateQuery ? <ListPartNote part={search.data?.part} narrow /> : null}
    </Stack>
  );
}

/**
 * D-443: «Add participant» — user, level (`Read`/`Write`/`Submit`/`Approve`) and scope (document, sheet,
 * table). The client does not decide rights: «not above one's own level» and role prohibitions are checked by the server (403/422 — in
 * the dialog as server text).
 */
export function ParticipantModal({
  opened,
  documentId,
  sheets,
  isPending,
  error,
  onSubmit,
  onClose,
}: {
  readonly opened: boolean;
  readonly documentId: number;
  readonly sheets: readonly ParticipantSheet[];
  readonly isPending: boolean;
  readonly error: unknown;
  readonly onSubmit: (choice: ParticipantChoice) => void;
  readonly onClose: () => void;
}): JSX.Element {
  const [user, setUser] = useState<Candidate | null>(null);
  const [level, setLevel] = useState<AssignmentLevel>('Read');
  const [sheetCode, setSheetCode] = useState<string | null>(null);
  const [tableCode, setTableCode] = useState<string | null>(null);
  const loading = usePendingLoading(isPending);

  const tables = sheets.find((s) => s.code === sheetCode)?.tables ?? [];
  const levelBox = useRef<HTMLDivElement>(null);

  return (
    <Modal opened={opened} onClose={onClose} title={t('editAssign.participant.title')}>
      <Stack gap="sm" data-testid="participant-modal">
        <Text size="sm" c="dimmed">
          {t('editAssign.participant.hint')}
        </Text>
        <UserPicker
          documentId={documentId}
          picked={user}
          onPick={setUser}
          nextFocus={() => levelBox.current?.querySelector<HTMLElement>('input:checked') ?? null}
        />
        {/* P2 10.11: levels — a vertical list of radios, not a SegmentedControl. Segments divide the dialog width into
            four equal parts and cut long labels («Заполнение, подача и согласование» read as
            «Заполнение» — a duplicate of Write). Arrows inside the group and Tab — native radios (KIT.md §6.3). */}
        <Radio.Group
          ref={levelBox}
          label={t('editAssign.participant.level')}
          value={level}
          onChange={(value) => setLevel(value as AssignmentLevel)}
          data-testid="participant-levels"
        >
          <Stack gap="xs" mt="xs">
            {AssignmentLevels.map((value) => (
              <Radio key={value} value={value} label={levelLabel(value)} data-testid={`participant-level-${value}`} />
            ))}
          </Stack>
        </Radio.Group>
        <Select
          label={t('editAssign.participant.sheet')}
          placeholder={t('editAssign.participant.sheetAll')}
          data={sheets.map((s) => ({ value: s.code, label: `${s.name} (${s.code})` }))}
          value={sheetCode}
          onChange={(value) => {
            setSheetCode(value);
            setTableCode(null);
          }}
          clearable
        />
        {sheetCode !== null && tables.length > 0 ? (
          <Select
            label={t('editAssign.participant.table')}
            placeholder={t('editAssign.participant.tableAll')}
            data={tables.map((table) => ({
              value: table.tableCode,
              label: `${localized(table.tableNameL10n) || table.tableCode} (${table.tableCode})`,
            }))}
            value={tableCode}
            onChange={setTableCode}
            clearable
          />
        ) : null}
        {error === null || error === undefined ? null : <ErrorAlert error={error} />}
        <Group justify="flex-end" gap="sm">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={user === null}
            loading={loading}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the spinner turns on only after 100 ms — the second click sent a second POST.
              if (!opened || isPending || user === null) return;
              onSubmit({ user, level, sheetCode, tableCode });
            }}
          >
            {t('editAssign.participant.grant')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/** D-443: «Transfer ownership» — the new owner (the server requires write rights in the project from them). */
export function OwnerTransferModal({
  opened,
  documentId,
  isPending,
  error,
  onSubmit,
  onClose,
}: {
  readonly opened: boolean;
  readonly documentId: number;
  readonly isPending: boolean;
  readonly error: unknown;
  readonly onSubmit: (user: Candidate) => void;
  readonly onClose: () => void;
}): JSX.Element {
  const [user, setUser] = useState<Candidate | null>(null);
  const loading = usePendingLoading(isPending);
  const confirm = useRef<HTMLButtonElement>(null);

  return (
    <Modal opened={opened} onClose={onClose} title={t('editAssign.owner.title')}>
      <Stack gap="sm" data-testid="owner-transfer-modal">
        <Text size="sm" c="dimmed">
          {t('editAssign.owner.text')}
        </Text>
        <UserPicker documentId={documentId} picked={user} onPick={setUser} nextFocus={() => confirm.current} />
        {error === null || error === undefined ? null : <ErrorAlert error={error} />}
        <Group justify="flex-end" gap="sm">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            ref={confirm}
            disabled={user === null}
            loading={loading}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the same protection as in «Add participant».
              if (!opened || isPending || user === null) return;
              onSubmit(user);
            }}
          >
            {t('editAssign.owner.confirm')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
