import { useState, type JSX } from 'react';
import { Alert, Button, Checkbox, Group, Modal, SegmentedControl, Stack, Text, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { isChangedMeanwhile, mergeTyped, useRereadIfGone, useRereadStream } from './changedMeanwhile';
import { GoneMeanwhile } from './GoneMeanwhile';
import { createStream, streamNumber, updateStream, type GasChangeResult, type GasStreamDetail } from './api';

interface Props {
  /** `null` — closed; `'new'` — a new stream; a stream — editing. */
  readonly target: GasStreamDetail | 'new' | null;
  readonly onClose: () => void;
  readonly onSaved: (result: GasChangeResult) => void;
}

/** The attributes as the form holds them. */
const fieldsOf = (stream: GasStreamDetail): Record<string, string> => ({
  name: stream.name,
  number: streamNumber(stream.number) ?? '',
  onshore: String(stream.isOnshore),
  sour: String(stream.isSour),
  hmb: String(stream.isHmb),
  hmbDoc: stream.hmbDoc ?? '',
  group: stream.group === null || stream.group === undefined ? '' : String(stream.group),
  hidden: String(stream.hidden),
});

/** A field with its value, for "stored now". */
function fieldText(key: string, value: string): string {
  const yesNo = value === 'true' ? t('gasComposition.yes') : t('gasComposition.no');
  const text = value.length === 0 ? '—' : value;
  switch (key) {
    case 'name':
      return `${t('gasComposition.stream.name')}: ${text}`;
    case 'number':
      return `${t('gasComposition.stream.number')}: ${text}`;
    case 'onshore':
      return `${t('gasComposition.location')}: ${value === 'true' ? t('gasComposition.onshore') : t('gasComposition.offshore')}`;
    case 'sour':
      return `${t('gasComposition.sour')}: ${yesNo}`;
    case 'hmb':
      return `${t('gasComposition.detail.hmb')}: ${yesNo}`;
    case 'hmbDoc':
      return `${t('gasComposition.detail.hmbDoc')}: ${text}`;
    case 'group':
      return `${t('gasComposition.detail.group')}: ${text}`;
    default:
      return `${t('gasComposition.detail.hidden')}: ${yesNo}`;
  }
}

/**
 * Stream form: name (unique together with "land/sea", as in FLERT), number, location, sour, HMB, HMB document, group,
 * "hidden in lists". The Id is not entered — the server gives the next free one (PI events refer to it).
 */
export function StreamFormModal({ target, onClose, onSaved }: Props): JSX.Element | null {
  if (target === null) return null;
  return <Form key={target === 'new' ? 'new' : String(target.id)} target={target} onClose={onClose} onSaved={onSaved} />;
}

function Form({ target, onClose, onSaved }: Props & { readonly target: GasStreamDetail | 'new' }): JSX.Element {
  // What the typed values are compared with; after a refusal it is the stream as it is stored now.
  const [existing, setExisting] = useState(target === 'new' ? undefined : target);
  const [storedNow, setStoredNow] = useState<readonly string[]>([]);
  const reread = useRereadStream();
  const rereadIfGone = useRereadIfGone();
  const [gone, setGone] = useState(false);
  const [name, setName] = useState(existing?.name ?? '');
  const [number, setNumber] = useState(streamNumber(existing?.number) ?? '');
  const [onshore, setOnshore] = useState(existing?.isOnshore ?? true);
  const [sour, setSour] = useState(existing?.isSour ?? false);
  const [hmb, setHmb] = useState(existing?.isHmb ?? false);
  const [hmbDoc, setHmbDoc] = useState(existing?.hmbDoc ?? '');
  const [group, setGroup] = useState(existing?.group === null || existing?.group === undefined ? '' : String(existing.group));
  const [hidden, setHidden] = useState(existing?.hidden ?? false);
  const groupValue = group.trim().length === 0 ? null : Number(group);
  const groupInvalid = groupValue !== null && !Number.isInteger(groupValue);

  const save = useMutation({
    mutationFn: () => {
      const body = {
        name: name.trim(),
        number: number.trim().length === 0 ? null : number.trim(),
        isOnshore: onshore,
        isSour: sour,
        isHmb: hmb,
        hmbDoc: hmbDoc.trim().length === 0 ? null : hmbDoc.trim(),
        group: groupValue,
        hidden,
      };
      return existing === undefined ? createStream(body) : updateStream(existing.id, { ...body, baseVersion: existing.version ?? null });
    },
    onSuccess: onSaved,
    onError: async (error) => {
      showApiError(error);
      if (rereadIfGone(error)) {
        setGone(true);
        return;
      }
      const now = existing !== undefined && isChangedMeanwhile(error) ? await reread(existing.id) : null;
      if (existing === undefined || now === null) return;
      const theirs = fieldsOf(now);
      const typed = { name, number, onshore: String(onshore), sour: String(sour), hmb: String(hmb), hmbDoc, group, hidden: String(hidden) };
      const { values, both } = mergeTyped(fieldsOf(existing), typed, theirs);
      setName(values['name'] ?? '');
      setNumber(values['number'] ?? '');
      setOnshore(values['onshore'] === 'true');
      setSour(values['sour'] === 'true');
      setHmb(values['hmb'] === 'true');
      setHmbDoc(values['hmbDoc'] ?? '');
      setGroup(values['group'] ?? '');
      setHidden(values['hidden'] === 'true');
      setStoredNow(both.map((key) => fieldText(key, theirs[key] ?? '')));
      setExisting(now);
    },
  });

  const canSave = !gone && name.trim().length > 0 && !groupInvalid && !save.isPending;
  const saveLoading = usePendingLoading(save.isPending);

  return (
    <Modal
      opened
      onClose={onClose}
      title={existing === undefined ? t('gasComposition.stream.newTitle') : t('gasComposition.stream.editTitle', { name: existing.name })}
      data-testid="gas-stream-form"
    >
      <Stack gap="sm">
        {existing === undefined ? (
          <Text size="xs" c="dimmed">
            {t('gasComposition.stream.idHint')}
          </Text>
        ) : (
          <Text size="sm">
            {t('gasComposition.detail.streamId')}: <b>{existing.streamId}</b>
          </Text>
        )}
        <TextInput
          label={t('gasComposition.stream.name')}
          value={name}
          maxLength={200}
          required
          data-autofocus
          onChange={(event) => setName(event.currentTarget.value)}
        />
        <TextInput
          label={t('gasComposition.stream.number')}
          value={number}
          maxLength={100}
          onChange={(event) => setNumber(event.currentTarget.value)}
        />
        <Stack gap="xs">
          <Text size="sm" fw={500} id="gas-stream-location">
            {t('gasComposition.location')}
          </Text>
          <SegmentedControl
            aria-labelledby="gas-stream-location"
            value={onshore ? 'onshore' : 'offshore'}
            onChange={(value) => setOnshore(value === 'onshore')}
            data={[
              { value: 'onshore', label: t('gasComposition.onshore') },
              { value: 'offshore', label: t('gasComposition.offshore') },
            ]}
          />
        </Stack>
        <Group gap="lg">
          <Checkbox label={t('gasComposition.sour')} checked={sour} onChange={(event) => setSour(event.currentTarget.checked)} />
          <Checkbox label={t('gasComposition.detail.hmb')} checked={hmb} onChange={(event) => setHmb(event.currentTarget.checked)} />
          <Checkbox label={t('gasComposition.detail.hidden')} checked={hidden} onChange={(event) => setHidden(event.currentTarget.checked)} />
        </Group>
        <TextInput
          label={t('gasComposition.detail.hmbDoc')}
          value={hmbDoc}
          maxLength={255}
          onChange={(event) => setHmbDoc(event.currentTarget.value)}
        />
        <TextInput
          label={t('gasComposition.detail.group')}
          inputMode="numeric"
          value={group}
          error={groupInvalid ? t('gasComposition.editor.invalidNumber') : undefined}
          onChange={(event) => setGroup(event.currentTarget.value)}
        />
        {existing !== undefined && (
          <Text size="xs" c="dimmed">
            {t('gasComposition.stream.calcFieldsHint')}
          </Text>
        )}
        {storedNow.length > 0 && (
          <Alert color="statusWarning" data-testid="gas-changed-meanwhile">
            {t('gasComposition.changedMeanwhile', { values: storedNow.join('; ') })}
          </Alert>
        )}
        <GoneMeanwhile shown={gone} />
        <Group justify="flex-end" mt="sm">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!canSave}
            loading={saveLoading}
            onClick={() => {
              if (!canSave) return;
              save.mutate();
            }}
          >
            {t('gasComposition.editor.save')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
