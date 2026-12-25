import { useState, type JSX } from 'react';
import { Button, Group, Modal, Select, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { lookupLabel, LookupWholePage, useLookupOptions } from '@/features/registries/rc812/data';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { AreaSelect } from './AreaSelect';
import { createNaeRoot, type CreateNaeRootRequest, type NaeRootResult } from './naeManualApi';


export interface AddRegionModalProps {
  readonly opened: boolean;
  readonly onClose: () => void;
  /** The node worth selecting in the tree: the deepest of the created ones (the district, if one was requested). */
  readonly onAdded: (nodeId: number, result: NaeRootResult) => void;
}

/**
 * ⚠ The server accepts in regionCode the ENGLISH NAME of the region (`Atyrau`; it builds the upper case and the node code `R_ATYRAU`
 * itself), not the code of the reference record: we read the name from the record card, not from `display` (that is the user's language).
 */
async function englishName(regionRegistry: string, rowId: number, fallback: string): Promise<string> {
  if (rowId === 0) return fallback;
  const entry = await apiFetch<components['schemas']['RegistryEntryDetailDto']>(
    `/api/v1/registries/${encodeURIComponent(regionRegistry)}/entries/${String(rowId)}`,
  );

  return entry.displayL10n?.values?.['en'] ?? fallback;
}

const orNull = (value: string): string | null => (value.trim() === '' ? null : value.trim());

/**
 * "Add region" (NAE structure without AF): a region from the region reference list (role `air.region`, code — from the server), optionally a district and names of the deepest node.
 * ⚠ The page pulls the dialog through `lazy()` (route chunk budget, `D-132`).
 */
export function AddRegionModal({ opened, onClose, onAdded }: AddRegionModalProps): JSX.Element {
  const queryClient = useQueryClient();
  // ✎ no-hardcode-templates PR9: the region reference list — by role (the code is given by the server), not by a code in the code.
  const systemCodes = useSystemRegistryCodes();
  const regionRegistry = systemRegistryCode(systemCodes.data, SystemRegistryRole.AirRegion);
  const regions = useLookupOptions(regionRegistry, '', null, LookupWholePage);
  const [regionCode, setRegionCode] = useState('');
  const [areaCode, setAreaCode] = useState('');
  const [nameEn, setNameEn] = useState('');
  const [nameRu, setNameRu] = useState('');
  const [nameKz, setNameKz] = useState('');
  const [error, setError] = useState<string | null>(null);

  const options = (regions.data?.items ?? []).map((row) => ({ value: row.code, label: lookupLabel(row) }));
  const chosen = regionCode === '' ? (options[0]?.value ?? '') : regionCode;

  const create = useMutation({
    mutationFn: async (args: { readonly rowId: number; readonly fallback: string; readonly body: Omit<CreateNaeRootRequest, 'regionCode'> }) =>
      createNaeRoot({ ...args.body, regionCode: await englishName(regionRegistry ?? '', args.rowId, args.fallback) }),
    onSuccess: async (result) => {
      showDone(result.created ? t('permits.nae.manual.added') : t('permits.nae.manual.existed'));
      // The reference list may have appeared: definition, levels and tree are read anew.
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() });
      onAdded(result.areaEntryId ?? result.regionEntryId, result);
    },
    onError: (failure: unknown) => showApiError(failure),
  });
  const busy = usePendingLoading(create.isPending);

  const submit = (): void => {
    // ⛔ B145b: one POST per opening. Probe: a dialog that closed but stayed in the tree (its own `Modal` is still ~200 ms in the
    // DOM, region selected, button active) sent a second `POST /nae-tree/roots` with the same body. The single owner
    // (`NaeStructurePage`) removes the dialog from the tree at once — this is a second layer so the protection does not depend on the owner.
    // ✎ PR9a review: without the region reference list code (the codes are still coming) the request would go to `/registries//entries/N`.
    if (!opened || create.isPending || regionRegistry === null) return;

    if (chosen === '') {
      setError(t('permits.nae.manual.regionRequired'));

      return;
    }
    setError(null);
    const row = (regions.data?.items ?? []).find((item) => item.code === chosen);
    create.mutate({
      rowId: row?.id ?? 0,
      fallback: row?.display ?? chosen,
      body: {
      areaCode: orNull(areaCode),
      nameEn: orNull(nameEn),
      nameRu: orNull(nameRu),
      nameKz: orNull(nameKz),
      },
    });
  };

  return (
    <Modal opened={opened} onClose={onClose} title={t('permits.nae.manual.addRegion')} size="md">
      <Stack gap="sm" data-nae-add-region="">
        {regions.error !== null && regions.error !== undefined ? (
          <ErrorAlert error={regions.error} onRetry={() => void regions.refetch()} />
        ) : (
          <Select
            allowDeselect={false}
            label={t('permits.nae.manual.region')}
            value={chosen}
            data={[...options, ...truncatedOption(regions.data)]}
            onChange={(next) => { if (next !== null) setRegionCode(next); }}
            disabled={regions.isPending}
            required
            data-nae-region=""
          />
        )}
        <AreaSelect
          label={t('permits.nae.manual.area')}
          description={t('permits.nae.manual.areaHint')}
          value={areaCode}
          onChange={setAreaCode}
          data-nae-area=""
        />
        <Text size="sm" c="dimmed">
          {t('permits.nae.manual.namesHint')}
        </Text>
        <TextInput label={t('permits.nae.manual.nameEn')} value={nameEn} onChange={(event) => setNameEn(event.currentTarget.value)} />
        <TextInput label={t('permits.nae.manual.nameRu')} value={nameRu} onChange={(event) => setNameRu(event.currentTarget.value)} />
        <TextInput label={t('permits.nae.manual.nameKz')} value={nameKz} onChange={(event) => setNameKz(event.currentTarget.value)} />
        {error !== null && (
          <Text size="sm" c="statusError" role="alert">
            {error}
          </Text>
        )}
        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button onClick={submit} loading={busy} disabled={create.isPending || regionRegistry === null} data-nae-add-region-submit="">
            {t('permits.nae.manual.addRegionSubmit')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
