import { Suspense, useRef, useState, type JSX } from 'react';
import { Alert, Button, Checkbox, Group, Modal, MultiSelect, Paper, Radio, Select, Stack, Text, TextInput } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { getStandInCandidates, getStandInDocuments, MinPersonQuery, useSaveStandIn, type StandIn } from './api';
import { dayBefore, documentsText, MaxStandInDocuments, overlapping, standInDay } from './model';

const DateOnlyInput = lazyPart(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}), PanelNotLoaded);

/** One owner in one project, for whom the reader may set somebody. */
export interface StandInFor {
  readonly projectId: number;
  readonly projectCode: string;
  readonly ownerUserId: number;
  /** `null` - the reader. */
  readonly ownerName: string | null;
  readonly today: string;
  readonly documentCount: number;
  readonly canAllowApproval: boolean;
}

interface Person {
  readonly userId: number;
  readonly displayName: string;
}

interface Doc {
  readonly id: number;
  readonly businessKey: string;
}

/**
 * Sets a person who works some days in place of an owner, or changes the days, the documents and the approval of such an entry.
 *
 * The client only helps: it warns of another person on the same days and says why the approval cannot be allowed. The server decides, and its
 * refusal is shown here.
 */
export function StandInDialog({
  choices,
  entries,
  entry = null,
  ownerGetsLetter = false,
  onClose,
}: {
  readonly choices: readonly StandInFor[];
  /** Entries the reader sees, for the warning. */
  readonly entries: readonly StandIn[];
  /** The entry to change; `null` - a new one. */
  readonly entry?: StandIn | null | undefined;
  readonly ownerGetsLetter?: boolean | undefined;
  readonly onClose: () => void;
}): JSX.Element {
  const keyOf = (choice: StandInFor): string => `${String(choice.projectId)}:${String(choice.ownerUserId)}`;
  const [chosen, setChosen] = useState<string | null>(() => {
    if (entry !== null) return `${String(entry.projectId)}:${String(entry.ownerUserId)}`;
    const only = choices.length === 1 ? choices[0] : undefined;

    return only === undefined ? null : keyOf(only);
  });
  const owner = choices.find((choice) => keyOf(choice) === chosen) ?? null;
  const [person, setPerson] = useState<Person | null>(
    entry === null ? null : { userId: entry.standInUserId, displayName: entry.standInDisplayName },
  );
  const [firstDay, setFirstDay] = useState(entry?.firstDay ?? owner?.today ?? '');
  const [lastDay, setLastDay] = useState(entry?.lastDay ?? '');
  const [badDay, setBadDay] = useState(false);
  const [all, setAll] = useState(entry?.allDocuments ?? true);
  const [documents, setDocuments] = useState<readonly Doc[]>(entry?.documents ?? []);
  const [mayApprove, setMayApprove] = useState(entry?.mayApprove ?? false);
  const save = useSaveStandIn();
  const loading = usePendingLoading(save.isPending);
  const lastDayBox = useRef<HTMLDivElement>(null);

  const mine = owner?.ownerName == null;
  const ownerName = owner?.ownerName ?? t('standIn.you');
  const wrongDays = firstDay !== '' && lastDay !== '' && lastDay < firstDay;
  const passed = lastDay !== '' && owner !== null && lastDay < owner.today;
  const daysFit = firstDay !== '' && lastDay !== '' && !badDay && !wrongDays && !passed;
  const other =
    owner !== null && daysFit
      ? overlapping(entries, owner, { firstDay, lastDay, documentIds: all ? null : documents.map((d) => d.id) }, entry?.id ?? null)
      : null;
  const suggested = other !== null && other.firstDay > firstDay ? dayBefore(other.firstDay) : null;
  // A tick that is there may stay where the reader could not set it: the server refuses only what gives more than before.
  const approvalAllowed = owner?.canAllowApproval === true || entry?.mayApprove === true;
  const ready = owner !== null && person !== null && daysFit && other === null && (all || documents.length > 0);

  function choose(value: string | null): void {
    setChosen(value);
    setPerson(null);
    setDocuments([]);
    setMayApprove(false);
    const next = choices.find((choice) => keyOf(choice) === value);
    if (next !== undefined && firstDay === '') setFirstDay(next.today);
  }

  function submit(): void {
    if (save.isPending || !ready || owner === null || person === null) return;
    const terms = { firstDay, lastDay, documentIds: all ? null : documents.map((d) => d.id), mayApprove };
    save.mutate(
      entry === null
        ? { projectId: owner.projectId, set: { ownerUserId: owner.ownerUserId, standInUserId: person.userId, ...terms } }
        : { id: entry.id, change: { ...terms, baseVersion: entry.version } },
      { onSuccess: onClose },
    );
  }

  return (
    <Modal opened onClose={onClose} title={entry === null ? t('standIn.dialog.title') : t('standIn.dialog.changeTitle')} size="lg">
      <Stack gap="sm" data-testid="stand-in-dialog">
        <Select
          label={mine ? t('standIn.dialog.project') : t('standIn.dialog.owner')}
          description={
            owner === null
              ? undefined
              : mine
                ? t('standIn.dialog.projectHint', { n: owner.documentCount })
                : t('standIn.dialog.ownerHint', { n: owner.documentCount, project: owner.projectCode })
          }
          data={choices.map((choice) => ({ value: keyOf(choice), label: choice.ownerName ?? choice.projectCode }))}
          value={chosen}
          onChange={choose}
          disabled={entry !== null}
          allowDeselect={false}
          searchable={choices.length > 8}
          required
          data-testid="stand-in-owner"
        />
        {owner === null ? null : (
          <PersonField
            key={chosen}
            owner={owner}
            person={person}
            fixed={entry !== null}
            onPick={setPerson}
            nextFocus={() => lastDayBox.current?.querySelector('input') ?? null}
          />
        )}
        <Suspense fallback={null}>
          <Group align="flex-start" gap="sm" grow>
            <DateOnlyInput label={t('standIn.dialog.firstDay')} value={firstDay} onChange={setFirstDay} clearable={false} onInvalidChange={setBadDay} />
            <div ref={lastDayBox}>
              <DateOnlyInput label={t('standIn.dialog.lastDay')} value={lastDay} onChange={setLastDay} clearable={false} onInvalidChange={setBadDay} />
            </div>
          </Group>
        </Suspense>
        <Text size="xs" c="dimmed">
          {t('standIn.dialog.daysHint')}
        </Text>
        {wrongDays || passed ? (
          <Text size="sm" c="statusError" role="alert">
            {wrongDays ? t('standIn.dialog.daysWrong') : t('standIn.dialog.daysPassed')}
          </Text>
        ) : null}
        <Radio.Group
          label={t('standIn.dialog.documents')}
          value={all ? 'all' : 'some'}
          onChange={(value) => setAll(value === 'all')}
        >
          <Group gap="md" mt="xs">
            <Radio value="all" label={t('standIn.documents.allCount', { n: owner?.documentCount ?? 0 })} />
            <Radio value="some" label={t('standIn.dialog.documentsSome')} data-testid="stand-in-some" />
          </Group>
        </Radio.Group>
        {all || owner === null ? null : <DocumentsField owner={owner} chosen={documents} onChange={setDocuments} />}
        <Checkbox
          checked={mayApprove}
          onChange={(event) => setMayApprove(event.currentTarget.checked)}
          disabled={!approvalAllowed}
          label={t('standIn.dialog.mayApprove')}
          description={
            approvalAllowed || owner === null
              ? t('standIn.dialog.mayApproveHint')
              : t('standIn.dialog.mayApproveClosed', { owner: ownerName })
          }
          data-testid="stand-in-may-approve"
        />
        {other !== null ? (
          <Alert color="statusWarning" variant="light" title={t('standIn.overlap.title', { name: other.standInDisplayName })} data-testid="stand-in-overlap">
            <Stack gap="xs" align="flex-start">
              <Text size="sm">
                {t('standIn.overlap.text', {
                  first: standInDay(other.firstDay),
                  last: standInDay(other.lastDay),
                  documents: documentsText(other),
                })}
              </Text>
              {suggested === null ? null : (
                <Button size="xs" variant="default" onClick={() => setLastDay(suggested)}>
                  {t('standIn.overlap.useDay', { day: standInDay(suggested) })}
                </Button>
              )}
            </Stack>
          </Alert>
        ) : ready ? (
          <Paper withBorder p="md" bg="var(--mantine-color-brand-light)" role="status" data-testid="stand-in-summary">
            <Stack gap="xs">
              <Text size="sm">
                {t('standIn.summary.days', {
                  name: person.displayName,
                  owner: ownerName,
                  project: owner.projectCode,
                  documents: all ? t('standIn.documents.allCount', { n: owner.documentCount }) : documents.map((d) => d.businessKey).join(', '),
                  first: standInDay(firstDay),
                  last: standInDay(lastDay),
                })}
              </Text>
              <Text size="sm">{mayApprove ? t('standIn.summary.approve') : t('standIn.summary.fill')}</Text>
              <Text size="sm">{all ? t('standIn.summary.newIncluded') : t('standIn.summary.othersClosed')}</Text>
              <Text size="sm">{t('standIn.summary.end', { owner: ownerName })}</Text>
              {ownerGetsLetter && !mine ? <Text size="sm">{t('standIn.summary.letter', { owner: ownerName })}</Text> : null}
            </Stack>
          </Paper>
        ) : null}
        {save.error === null ? null : <ErrorAlert error={save.error} />}
        <Group justify="flex-end" gap="sm">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button disabled={!ready} loading={loading} onClick={submit} data-testid="stand-in-save">
            {entry === null ? t('standIn.dialog.set') : t('standIn.dialog.change')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

function PersonField({
  owner,
  person,
  fixed,
  onPick,
  nextFocus,
}: {
  readonly owner: StandInFor;
  readonly person: Person | null;
  /** The person of an entry is not changed: it is ended, and another one is set. */
  readonly fixed: boolean;
  readonly onPick: (person: Person | null) => void;
  readonly nextFocus: () => HTMLElement | null;
}): JSX.Element {
  const [query, setQuery] = useState('');
  const [debounced] = useDebouncedValue(query.trim(), 250);
  const input = useRef<HTMLInputElement>(null);
  const long = debounced.length >= MinPersonQuery;
  const search = useQuery({
    queryKey: queryKeys.standIns.people(owner.projectId, owner.ownerUserId, debounced),
    queryFn: () => getStandInCandidates(owner.projectId, owner.ownerUserId, debounced),
    enabled: long && person === null,
  });

  // The button that was pressed goes away with the list, so the focus is put on the next field, or back to the search.
  function pick(next: Person | null): void {
    onPick(next);
    window.setTimeout(() => (next === null ? input.current : nextFocus())?.focus(), 0);
  }

  if (person !== null) {
    return (
      <Group gap="xs" data-testid="stand-in-person">
        <Text size="sm">{t('standIn.dialog.person')}:</Text>
        <Text size="sm" fw={600}>
          {person.displayName}
        </Text>
        {fixed ? null : (
          <Button size="xs" variant="subtle" onClick={() => pick(null)}>
            {t('standIn.dialog.personOther')}
          </Button>
        )}
      </Group>
    );
  }

  const found = search.data?.items ?? [];

  return (
    <Stack gap="xs">
      <TextInput
        ref={input}
        label={t('standIn.dialog.person')}
        description={t('standIn.dialog.personHint')}
        value={query}
        onChange={(event) => setQuery(event.currentTarget.value)}
        required
        data-autofocus
      />
      {long && found.length > 0 ? (
        <Group gap="xs" role="group" aria-label={t('standIn.dialog.personFound')}>
          {found.map((item) => (
            <Button key={item.userId} size="xs" variant="default" onClick={() => pick(item)}>
              {item.displayName}
            </Button>
          ))}
        </Group>
      ) : null}
      {long && search.isSuccess && found.length === 0 ? (
        <Text size="sm" c="dimmed" role="status">
          {t('standIn.dialog.personNone')}
        </Text>
      ) : null}
      {search.error === null ? null : <ErrorAlert error={search.error} />}
      {long ? <ListPartNote part={search.data?.part} narrow /> : null}
    </Stack>
  );
}

function DocumentsField({
  owner,
  chosen,
  onChange,
}: {
  readonly owner: StandInFor;
  readonly chosen: readonly Doc[];
  readonly onChange: (documents: readonly Doc[]) => void;
}): JSX.Element {
  const [query, setQuery] = useState('');
  const [debounced] = useDebouncedValue(query.trim(), 250);
  const search = useQuery({
    queryKey: queryKeys.standIns.documents(owner.projectId, owner.ownerUserId, debounced),
    queryFn: () => getStandInDocuments(owner.projectId, owner.ownerUserId, debounced),
  });
  // What is chosen stays in the list while something else is searched for.
  const known = new Map([...chosen, ...(search.data?.items ?? [])].map((d) => [String(d.id), d]));

  return (
    <Stack gap="xs">
      <MultiSelect
        label={t('standIn.dialog.documentsSome')}
        description={t('standIn.dialog.documentsHint', { max: MaxStandInDocuments })}
        data={[...known].map(([value, d]) => ({ value, label: d.businessKey }))}
        value={chosen.map((d) => String(d.id))}
        onChange={(values) => onChange(values.flatMap((value) => known.get(value) ?? []))}
        searchable
        searchValue={query}
        onSearchChange={setQuery}
        maxValues={MaxStandInDocuments}
        nothingFoundMessage={search.isSuccess ? t('standIn.dialog.documentsNone') : undefined}
        data-testid="stand-in-documents"
      />
      {search.error === null ? null : <ErrorAlert error={search.error} />}
      <ListPartNote
        part={search.data?.nextCursor == null ? null : { shown: search.data.items.length, total: search.data.totalCount }}
        narrow
      />
    </Stack>
  );
}
