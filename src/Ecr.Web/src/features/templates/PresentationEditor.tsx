import { useState, type JSX } from 'react';
import { Button, Group, Modal, NumberInput, Select, Switch, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { PresentationRevisionResponse, TemplateColumnDto, TemplateHeaderGroupDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { draftsOf, flatten } from './headerGroupTree';
import { LocalizedInput, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import { hasTotal } from '@/features/grid/totalTypes';
import { t } from '@/shared/i18n';

/** One change of the presentation layer, as the server accepts it. */
interface PresentationChange {
  entityType: string;
  entityId: number;
  field: string;
  value: string | null;
}

/**
 * Editing the presentation layer of a **published** version (`FR-7.2`).
 *
 * ⛔ This is the only change allowed after publication: labels, order, format,
 * visibility. The structure is frozen, and an attempt to change the type or precision
 * is rejected with `ECR-TMPL-0409` with a list of fields — that is why only
 * presentation fields are shown here, and the data type is visible but not edited.
 *
 * ⚠ The heading is edited in **all languages at once**: in the database it is one JSON, and
 * writing only the English value would erase the Russian and Kazakh ones. So the
 * structure returns `headerL10n` whole, not a ready string.
 *
 * ⛔ Only **changed** fields are sent. A patch with all fields in a row
 * would write changes that did not happen into the audit, and every dialog opening
 * would look like an edit in the history.
 */
export function PresentationEditor({
  templateVersionId,
  column,
  headerGroups,
  onClose,
}: {
  templateVersionId: number;
  column: TemplateColumnDto | null;
  /** The column's table groups (for choosing the heading group). */
  headerGroups?: readonly TemplateHeaderGroupDto[] | undefined;
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const [header, setHeader] = useState<LocalizedValue>({});
  const [format, setFormat] = useState('');
  const [ordinal, setOrdinal] = useState(0);
  const [hidden, setHidden] = useState(false);
  const [showTotal, setShowTotal] = useState(true);
  // D-234: the default width, px; '' — the default for the data type.
  const [width, setWidth] = useState<number | ''>('');
  // Heading groups: the column group id; `''` — no group.
  const [groupId, setGroupId] = useState('');
  const [loadedFor, setLoadedFor] = useState<number | null>(null);

  // ⚠ The state is filled when the column changes, not in `useEffect`: an effect here would give
  // an extra render with empty fields, and the dialog would flash empty every time.
  if (column !== null && loadedFor !== column.id) {
    setLoadedFor(column.id);
    setHeader({ ...(column.headerL10n.values ?? {}) });
    setFormat(column.displayFormat ?? '');
    setOrdinal(column.ordinal);
    setHidden(column.isHidden);
    setShowTotal(column.showTotal !== false);
    setWidth(column.widthPx ?? '');
    setGroupId(column.headerGroupId == null ? '' : String(column.headerGroupId));
  }

  /**
   * ⛔ X-24: closing RESETS `loadedFor`. Without this "Cancel" and a repeated
   * opening of the same column saw `loadedFor === column.id`, the fill
   * condition above did not fire, and the dialog showed the UNSAVED input
   * of the previous attempt as if it were already in the structure. The same form as in
   * `RegistryEntryEditor.handleClose`. All closing paths go through it.
   */
  const handleClose = (): void => {
    setLoadedFor(null);
    onClose();
  };

  const patch = useMutation({
    mutationFn: (changes: PresentationChange[]) =>
      apiFetch<PresentationRevisionResponse>(
        `/api/v1/template-versions/${templateVersionId}/presentation`,
        { method: 'PATCH', body: JSON.stringify(changes) },
      ),
    onSuccess: async (result) => {
      // ⚠ A new revision is a new cache key `v{id}:r{rev}`. We re-read the
      // structure: without this the screen would show the old one while the server returned the new one.
      await queryClient.invalidateQueries({
        queryKey: queryKeys.templates.version(templateVersionId),
      });

      handleClose();
      showDone(t('version.patched', { revision: result.presentationRevision }));
    },
    onError: showApiError,
  });

  /** What actually changed. */
  const changes = (): PresentationChange[] => {
    if (column === null) return [];

    const result: PresentationChange[] = [];
    const before = column.headerL10n.values ?? {};

    const entity = { entityType: 'ColumnDef', entityId: column.id };

    if (JSON.stringify(header) !== JSON.stringify(before)) {
      result.push({ ...entity, field: 'HeaderL10n', value: JSON.stringify(header) });
    }

    if (format !== (column.displayFormat ?? '')) {
      result.push({ ...entity, field: 'DisplayFormat', value: format.length === 0 ? null : format });
    }

    if (ordinal !== column.ordinal) {
      result.push({ ...entity, field: 'Ordinal', value: String(ordinal) });
    }

    if (hidden !== column.isHidden) {
      result.push({ ...entity, field: 'IsHidden', value: hidden ? '1' : '0' });
    }

    if (showTotal !== (column.showTotal !== false)) {
      result.push({ ...entity, field: 'ShowTotal', value: showTotal ? '1' : '0' });
    }

    if (width !== (column.widthPx ?? '')) {
      result.push({ ...entity, field: 'WidthPx', value: width === '' ? null : String(width) });
    }

    if (groupId !== (column.headerGroupId == null ? '' : String(column.headerGroupId))) {
      result.push({ ...entity, field: 'HeaderGroupId', value: groupId === '' ? null : groupId });
    }

    return result;
  };

  const pending = changes();
  const groupOptions = flatten(draftsOf(headerGroups)).map(({ group, depth }) => ({
    value: String(headerGroups?.find((item) => item.code === group.code)?.id ?? ''),
    label: `${'— '.repeat(depth - 1)}${localized({ values: group.label }) || group.code}`,
  }));

  return (
    <Modal
      opened={column !== null}
      onClose={handleClose}
      title={column === null ? '' : `${t('version.presentation')} · ${column.code}`}
    >
      <LocalizedInput
        label={t('version.column')}
        description={t('version.headerHint')}
        value={header}
        onChange={setHeader}
      />

      <TextInput
        mt="sm"
        label={t('version.displayFormat')}
        description={t('version.displayFormatHint')}
        value={format}
        onChange={(event) => setFormat(event.currentTarget.value)}
      />

      <NumberInput
        mt="sm"
        label={t('version.ordinal')}
        description={t('version.ordinalHint')}
        value={ordinal}
        onChange={(value) => setOrdinal(typeof value === 'number' ? value : ordinal)}
      />

      <NumberInput
        mt="sm"
        label={t('columns.width')}
        description={t('columns.widthHint')}
        min={40}
        max={800}
        allowDecimal={false}
        allowNegative={false}
        value={width}
        onChange={(value) => setWidth(typeof value === 'number' ? value : '')}
      />

      {groupOptions.length > 0 && (
        <Select
          mt="sm"
          label={t('colgroups.field')}
          description={t('colgroups.fieldHint')}
          placeholder={t('colgroups.none')}
          clearable
          allowDeselect
          data={groupOptions}
          value={groupId === '' ? null : groupId}
          onChange={(value) => setGroupId(value ?? '')}
        />
      )}

      <Switch
        mt="sm"
        label={t('version.hidden')}
        description={t('version.hiddenHint')}
        checked={hidden}
        onChange={(event) => setHidden(event.currentTarget.checked)}
      />

      {column !== null && hasTotal(column.dataType) && (
        <Switch
          mt="sm"
          label={t('columns.showTotal')}
          description={t('columns.showTotalHint')}
          checked={showTotal}
          onChange={(event) => setShowTotal(event.currentTarget.checked)}
        />
      )}

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={handleClose}>
          {t('common.cancel')}
        </Button>

        {/* ⛔ Disabled while nothing has changed: the server rejects an empty patch
            with `ECR-TMPL-0422` ("nothing to change"), and a button that
            is guaranteed to give a refusal is the same false promise. */}
        <Button
          disabled={pending.length === 0}
          loading={patch.isPending}
          onClick={() => {
            // B149 (KIT §6.9): the second layer — a dialog that has closed (`column = null`), or a request in flight — does not send
            // the patch a second time, even if `disabled` someday stops preventing this.
            if (column === null || patch.isPending || pending.length === 0) return;
            patch.mutate(pending);
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Modal>
  );
}
