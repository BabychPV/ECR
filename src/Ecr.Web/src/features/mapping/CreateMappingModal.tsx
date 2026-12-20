import { useState, type JSX } from 'react';
import { Button, Modal, NumberInput, Select, Stack, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import type { AggregationKind, FieldTargetKind } from '@/api/types';
import { showApiError, showDone } from '@/shared/ui/notify';
import { createEntityFieldMap } from './api';
import { PiAfCatalogButton } from './PiAfCatalogPicker';
import { PiAfProbeAction } from './PiAfProbeAction';
import { t } from '@/shared/i18n';

/** Ways of collapsing a period's points (`D-118`), in the form's display order. */
const AggregationOptions: readonly Exclude<AggregationKind, null>[] = [
  'Sum',
  'Avg',
  'Min',
  'Max',
  'Last',
  'First',
];

/**
 * Form for creating a source field mapping (Gap 1 of the parity directive with the
 * old system).
 *
 * ⛔ Before this form `EntityFieldMap` was created only by two domain factories,
 * called exclusively from tests — there was no API path to creation, and
 * hence no path from the UI. The form is deliberately simple: the target row
 * and the collapse method are optional (a mapping without them leaves the points raw for
 * reconciliation, `D-118`), and integration-boundary units are not created here — that is
 * a full separate screen, which the parity directive does not ask for.
 *
 * ⚠ F1-02 (audit 9): without units from the form a mapping into a column with a unit does NOT remain
 * without them — the server (`CreateEntityFieldMapHandler.ApplyUnitsAsync`) sets the target and the
 * declared source to the column's unit, and the first collection compares it with the PI attribute's UOM and
 * pauses the mapping if it differs (FR-16.9, acceptance — `accept-unit-change`).
 */
export function CreateMappingModal({
  sourceEntityId,
  dataSourceId,
  initialSourceField,
  opened,
  onClose,
  onCreated,
}: {
  readonly sourceEntityId: number;

  /**
   * The connection that owns the entity — so that the path can be PICKED from
   * the source catalog rather than typed by hand (`FR-13.13`).
   *
   * ⚠ Optional: the form also lives where the connection is unknown (the entity
   * list has not arrived yet). Then the catalog button is simply absent, and the field
   * stays a text one — i.e. nothing breaks.
   */
  readonly dataSourceId?: number | undefined;

  readonly initialSourceField?: string;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onCreated: () => void;
}): JSX.Element {
  const [sourceField, setSourceField] = useState(initialSourceField ?? '');
  const [targetKind, setTargetKind] = useState<FieldTargetKind>('Column');
  const [targetId, setTargetId] = useState<number | ''>('');
  const [targetRowKey, setTargetRowKey] = useState('');
  const [aggregation, setAggregation] = useState<AggregationKind | null>(null);

  const create = useMutation({
    mutationFn: () =>
      createEntityFieldMap({
        sourceEntityId,
        sourceField: sourceField.trim(),
        targetKind,
        targetColumnDefId: targetKind === 'Column' ? Number(targetId) : null,
        targetRegistryFieldDefId: targetKind === 'RegistryField' ? Number(targetId) : null,
        sourceUnitId: null,
        targetUnitId: null,
        targetRowKey: targetRowKey.trim().length === 0 ? null : targetRowKey.trim(),
        aggregation,
      }),
    onSuccess: () => {
      showDone(t('mapping.created'));
      onCreated();
      onClose();
    },
    // ⛔ `X-08`: here stood `error.message` — the server's raw `detail`
    // (in Ukrainian without `messageKey`) or `TypeError: …` for the network. The same
    // parsing as everywhere (`problemText`): the detail is only the localized one.
    onError: showApiError,
  });

  const canSubmit = sourceField.trim().length > 0 && targetId !== '';

  return (
    <Modal opened={opened} onClose={onClose} title={t('mapping.createTitle')}>
      <Stack gap="sm">
        <TextInput
          label={t('mapping.createField')}
          value={sourceField}
          onChange={(event) => setSourceField(event.currentTarget.value)}
        />

        {/* ⛔ The catalog button sits BELOW the path field and next to it, not in
            the window header: it fills this field and no other. It checks
            permissions itself — the form does not know about them. */}
        {dataSourceId !== undefined && (
          <PiAfCatalogButton dataSourceId={dataSourceId} onPick={setSourceField} />
        )}

        {/* ⛔ "Verify" (`ФВ-13.17`) — BEFORE the first collection: tries the REAL
            source by the same path that was typed or substituted above, and
            shows whether it actually reads anything. It checks permissions itself, like
            the catalog button. */}
        {dataSourceId !== undefined && (
          <PiAfProbeAction dataSourceId={dataSourceId} path={sourceField} onPickSuggestion={setSourceField} />
        )}

        <Select
          label={t('mapping.createKind')}
          value={targetKind}
          allowDeselect={false}
          onChange={(value) => {
            setTargetKind((value as FieldTargetKind | null) ?? 'Column');

            // ⛔ Audit 2026-09-16 §10.4: the ID belongs to the target KIND, not to the form.
            // Without this reset an identifier `42` entered for `Column`
            // stayed in the field after switching to `RegistryField` — and
            // `canSubmit` (which looks only at `targetId !== ''`) allowed
            // sending it as `targetRegistryFieldDefId`. A number from a foreign
            // namespace is not checked against registry fields anywhere, and
            // a chance match with an unrelated entity would give a mapping that quietly
            // points the wrong way. The same technique as `setSheets([])` on a change of
            // the template version (`CreateDocumentModal.tsx`).
            setTargetId('');
          }}
          data={[
            { value: 'Column', label: t('mapping.createKindColumn') },
            { value: 'RegistryField', label: t('mapping.createKindRegistry') },
          ]}
        />

        <NumberInput
          label={t('mapping.createTargetId')}
          value={targetId}
          onChange={(value) => setTargetId(typeof value === 'number' ? value : '')}
        />

        <TextInput
          label={t('mapping.createRowKey')}
          description={t('mapping.createRowKeyHint')}
          value={targetRowKey}
          onChange={(event) => setTargetRowKey(event.currentTarget.value)}
        />

        <Select
          label={t('mapping.createAggregation')}
          value={aggregation}
          onChange={(value) => setAggregation((value as AggregationKind | null) ?? null)}
          clearable
          data={AggregationOptions.map((value) => ({ value, label: value }))}
        />

        <Button
          onClick={() => {
            // ⛔ B145b: a closing dialog (still ~200 ms in the DOM, fields with the same values) and a request
            // in flight do not create a second one — probe: the second click sent a second `POST` with the same body.
            if (!opened || create.isPending) return;

            create.mutate();
          }}
          loading={create.isPending}
          disabled={!canSubmit}
        >
          {t('mapping.createSubmit')}
        </Button>
      </Stack>
    </Modal>
  );
}
