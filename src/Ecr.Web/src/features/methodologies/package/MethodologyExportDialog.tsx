import { useMemo, useRef, useState, type JSX } from 'react';
import { Alert, Badge, Button, Checkbox, Group, List, Modal, NativeSelect, ScrollArea, Stack, Table, Text, TextInput } from '@mantine/core';
import type { MethodologyDto } from '@/api/types';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/shared/download/saveBlob';
import { methodologyMatches, methodologyTitle } from '@/features/methodologies/versionModeLabels';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { fetchMethodologyPackage, type MethodologyPackageIssue } from './methodologyPackageApi';
import {
  MaxMethodologies,
  defaultExportVersion,
  exportableVersions,
  fallbackExportName,
  issueText,
  summarizeExport,
} from './methodologyPackageModel';

/**
 * "Export methodologies" (`Calculation.View`): multiple selection of methodologies from a list → one package file.
 *
 * ⛔ Nothing is checked in advance; a methodology without a script version cannot be selected (the reason is next to it). The version is the one in force
 * today, otherwise the newest; another is chosen in the row. The libraries imported by the selected scripts are added by the server itself
 * (the flag is on): a package without them would not compile on another installation.
 *
 * ⚠ If the server could not add a library (it does not exist or is not a script), the dialog does not close but shows this.
 */
export function MethodologyExportDialog({
  methodologies,
  onClose,
}: {
  readonly methodologies: readonly MethodologyDto[];
  readonly onClose: () => void;
}): JSX.Element {
  useReturnFocusOnUnmount();

  const [query, setQuery] = useState('');
  // Choice: methodology → version. Insertion order does not matter - the server orders by itself.
  const [selected, setSelected] = useState<ReadonlyMap<number, number>>(new Map());
  const [includeLibraries, setIncludeLibraries] = useState(true);
  const [busy, setBusy] = useState(false);
  // ⛔ Lock: `busy` updates only with the next render, and a second click arrives earlier.
  const running = useRef(false);
  const [error, setError] = useState<unknown>(null);
  const [notes, setNotes] = useState<readonly MethodologyPackageIssue[] | null>(null);

  const rows = useMemo(
    () =>
      methodologies.map((methodology) => ({
        methodology,
        title: methodologyTitle(localized(methodology.nameL10n), methodology.code),
        versions: exportableVersions(methodology),
        preferred: defaultExportVersion(methodology),
      })),
    [methodologies],
  );

  const shown = rows.filter((row) => methodologyMatches(query, localized(row.methodology.nameL10n), row.methodology.code));
  const pickable = shown.filter((row) => row.versions.length > 0);
  const pickedShown = pickable.filter((row) => selected.has(row.methodology.id)).length;
  const tooMany = selected.size > MaxMethodologies;
  const loading = usePendingLoading(busy);

  const toggle = (row: (typeof rows)[number]): void => {
    const version = row.preferred ?? row.versions[0];
    if (version === undefined) return;

    const next = new Map(selected);
    if (next.has(row.methodology.id)) next.delete(row.methodology.id);
    else next.set(row.methodology.id, version.id);
    setSelected(next);
  };

  const toggleAll = (): void => {
    const next = new Map(selected);
    if (pickedShown === pickable.length) {
      for (const row of pickable) next.delete(row.methodology.id);
    } else {
      for (const row of pickable) {
        const version = row.preferred ?? row.versions[0];
        if (version !== undefined && !next.has(row.methodology.id)) next.set(row.methodology.id, version.id);
      }
    }
    setSelected(next);
  };

  const pickVersion = (methodologyId: number, versionId: number): void => {
    const next = new Map(selected);
    next.set(methodologyId, versionId);
    setSelected(next);
  };

  const run = async (): Promise<void> => {
    if (running.current || selected.size === 0 || tooMany) return;
    running.current = true;
    setBusy(true);
    setError(null);

    try {
      const file = await fetchMethodologyPackage([...selected.values()], includeLibraries);
      saveBlob(file.blob, file.fileName ?? fallbackExportName());

      const summary = await summarizeExport(file.blob);
      showDone(t('methodologyPackage.exportDone', { count: summary.count }));
      if (summary.warnings.length > 0) setNotes(summary.warnings);
      else onClose();
    } catch (failure) {
      setError(failure);
    } finally {
      running.current = false;
      setBusy(false);
    }
  };

  return (
    <Modal opened onClose={onClose} title={t('methodologyPackage.exportTitle')} size="xl" closeOnClickOutside={!busy} closeOnEscape={!busy} data-mpkg-export-dialog="">
      <Stack gap="md">
        <Text size="sm" c="dimmed">
          {t('methodologyPackage.exportHint')}
        </Text>

        <TextInput
          label={t('methodologies.search')}
          placeholder={t('methodologies.searchPlaceholder')}
          value={query}
          onChange={(event) => setQuery(event.currentTarget.value)}
          data-autofocus
          data-mpkg-export-search=""
        />

        <ScrollArea.Autosize mah={360} type="auto">
          <Table striped withRowBorders data-mpkg-export-table="">
            <Table.Thead>
              <Table.Tr>
                <Table.Th w={40}>
                  <Checkbox
                    aria-label={t('methodologyPackage.selectAllShown')}
                    checked={pickable.length > 0 && pickedShown === pickable.length}
                    indeterminate={pickedShown > 0 && pickedShown < pickable.length}
                    disabled={pickable.length === 0 || busy}
                    onChange={toggleAll}
                    data-mpkg-export-all=""
                  />
                </Table.Th>
                <Table.Th>{t('methodologyPackage.colMethodology')}</Table.Th>
                <Table.Th>{t('methodologyPackage.colVersion')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {shown.map((row) => {
                const id = row.methodology.id;
                const picked = selected.get(id);
                const exportable = row.versions.length > 0;

                return (
                  <Table.Tr key={id} data-mpkg-export-row={row.methodology.code}>
                    <Table.Td>
                      <Checkbox
                        aria-label={t('methodologyPackage.selectRow', { code: row.methodology.code })}
                        checked={picked !== undefined}
                        disabled={!exportable || busy}
                        onChange={() => toggle(row)}
                      />
                    </Table.Td>
                    <Table.Td>
                      {row.title.name}
                      {row.title.code !== null && (
                        <>
                          {' '}
                          <Text span c="dimmed">
                            ({row.title.code})
                          </Text>
                        </>
                      )}
                    </Table.Td>
                    <Table.Td>
                      {!exportable ? (
                        <Text size="sm" c="dimmed">
                          {t('methodologyPackage.noScriptVersion')}
                        </Text>
                      ) : row.versions.length === 1 || picked === undefined ? (
                        <Badge variant="light">{(row.versions.find((version) => version.id === picked) ?? row.preferred ?? row.versions[0])?.versionNumber}</Badge>
                      ) : (
                        <NativeSelect
                          size="xs"
                          w={140}
                          aria-label={t('methodologyPackage.versionOf', { code: row.methodology.code })}
                          value={String(picked)}
                          disabled={busy}
                          onChange={(event) => pickVersion(id, Number(event.currentTarget.value))}
                          data={row.versions.map((version) => ({ value: String(version.id), label: version.versionNumber }))}
                        />
                      )}
                    </Table.Td>
                  </Table.Tr>
                );
              })}
            </Table.Tbody>
          </Table>
          {shown.length === 0 && (
            <Text c="dimmed" size="sm" p="sm">
              {t('methodologies.searchNoMatches')}
            </Text>
          )}
        </ScrollArea.Autosize>

        <Checkbox
          label={t('methodologyPackage.includeLibraries')}
          description={t('methodologyPackage.includeLibrariesHint')}
          checked={includeLibraries}
          disabled={busy}
          onChange={(event) => setIncludeLibraries(event.currentTarget.checked)}
          data-mpkg-export-libraries=""
        />

        {tooMany && (
          <Alert color="statusWarning" variant="light" role="alert">
            {t('methodologyPackage.tooMany', { max: MaxMethodologies })}
          </Alert>
        )}

        {error !== null && <ErrorAlert error={error} />}

        {notes !== null && (
          <Alert color="statusWarning" variant="light" title={t('methodologyPackage.exportNotesTitle')} role="alert" data-mpkg-export-notes="">
            <List size="sm">
              {notes.map((note, index) => (
                <List.Item key={`${note.code}:${String(index)}`}>{issueText(note)}</List.Item>
              ))}
            </List>
          </Alert>
        )}

        <Group justify="space-between">
          <Text size="sm" role="status" aria-live="polite" data-mpkg-export-count="">
            {t('methodologyPackage.selectedCount', { count: selected.size })}
          </Text>
          <Group gap="xs">
            <Button variant="default" onClick={onClose} disabled={busy}>
              {notes === null ? t('common.cancel') : t('common.close')}
            </Button>
            <Button disabled={selected.size === 0 || tooMany} loading={loading} onClick={() => void run()} data-mpkg-export-run="">
              {t('methodologyPackage.exportRun')}
            </Button>
          </Group>
        </Group>
      </Stack>
    </Modal>
  );
}
