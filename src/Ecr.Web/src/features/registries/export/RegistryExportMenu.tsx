import { useState, type JSX } from 'react';
import { Alert, Button, Checkbox, Modal, Popover, Stack, Text } from '@mantine/core';
import { fetchRegistryExport, type RegistryExportFormat } from '@/features/registries/rows/api';
import { t } from '@/shared/i18n';
import { saveBlob } from '@/shared/download/saveBlob';
import { registryExportErrorText } from './exportError';

/**
 * Whether the server already supports `?includeChildren=true` (composition parts, ФВ-8.16).
 *
 * ⚠ `true`: the server `GET /registries/{code}/export?includeChildren=true` is at the tip of
 * `dev/integration` (`65f70ec0`, contract `98ae5eb8`). CSV with parts is a ZIP (`01-PARENT.csv`…),
 * XLSX — a sheet per registry; the file name — from `Content-Disposition`, the fallback for ZIP — `.zip`.
 */
export const IncludeChildrenAvailable = true;

export interface RegistryExportMenuProps {
  readonly registryCode: string;
  /** Business effective date `yyyy-MM-dd`; `null` — the server takes today (UTC). */
  readonly asOf: string | null;

  /**
   * Managed mode (REG-UI 3/3): `opened` is set — instead of a button with a popup, a dialog that
   * the page opens and closes (the "More" menu item). Without it — as it was.
   */
  readonly opened?: boolean;
  readonly onClose?: () => void;
}

/**
 * "Export" of a registry (RT-16): CSV (import accepts it back) or XLSX, entries valid at `asOf`.
 *
 * ⚠ `export default` is a `React.lazy()` requirement: the menu loads as a separate chunk, only the wrapper
 * gets into the page.
 *
 * ⛔ `fetch` → blob → download, not a link: the person sees a refusal (`403`, a `422` ceiling)
 * as a sentence right here, not as raw JSON in a new tab.
 */
export default function RegistryExportMenu({
  registryCode,
  asOf,
  opened: controlledOpened,
  onClose,
}: RegistryExportMenuProps): JSX.Element {
  const controlled = controlledOpened !== undefined;
  const [ownOpened, setOwnOpened] = useState(false);
  const opened = controlled ? controlledOpened : ownOpened;
  const setOpened = (next: boolean): void => {
    setOwnOpened(next);
    if (!next) onClose?.();
  };
  const [busy, setBusy] = useState<RegistryExportFormat | null>(null);
  const [includeChildren, setIncludeChildren] = useState(false);
  const [error, setError] = useState<unknown>(null);

  const run = async (format: RegistryExportFormat): Promise<void> => {
    if (busy !== null) return;
    setBusy(format);
    setError(null);

    try {
      const withChildren = IncludeChildrenAvailable && includeChildren;
      const file = await fetchRegistryExport(registryCode, format, asOf ?? undefined, withChildren);
      const extension = withChildren && format === 'csv' ? 'zip' : format;
      saveBlob(file.blob, file.fileName ?? `registry-${registryCode}.${extension}`);
      setOpened(false);
    } catch (e) {
      setError(e);
    } finally {
      setBusy(null);
    }
  };

  const shown = error === null ? null : registryExportErrorText(error);

  const body = (
    <Stack gap="xs">
      {asOf !== null && (
        <Text size="xs" c="dimmed">
          {t('registries.export.asOfHint', { date: asOf })}
        </Text>
      )}
      <Checkbox
        size="xs"
        label={t('registries.export.includeChildren')}
        description={IncludeChildrenAvailable ? undefined : t('registries.export.includeChildrenUnavailable')}
        disabled={!IncludeChildrenAvailable}
        checked={IncludeChildrenAvailable && includeChildren}
        onChange={(event) => setIncludeChildren(event.currentTarget.checked)}
      />
      <Button variant="default" loading={busy === 'csv'} disabled={busy !== null} onClick={() => void run('csv')}>
        {t('registries.export.csv')}
      </Button>
      <Button variant="default" loading={busy === 'xlsx'} disabled={busy !== null} onClick={() => void run('xlsx')}>
        {t('registries.export.xlsx')}
      </Button>
      {shown !== null && (
        <Alert color="statusError" title={shown.title} role="alert" data-testid="registry-export-error">
          <Text size="sm">{shown.detail}</Text>
          {shown.hint !== null && (
            <Text size="xs" c="dimmed" mt="xs">
              {shown.hint}
            </Text>
          )}
        </Alert>
      )}
    </Stack>
  );

  // Managed mode: a dialog without its own button (the "More" menu item on the page).
  if (controlled) {
    return (
      <Modal opened={opened} onClose={() => setOpened(false)} title={t('registries.export.button')} size="sm">
        {body}
      </Modal>
    );
  }

  return (
    <Popover opened={opened} onChange={setOpened} position="bottom-end" width={320} withinPortal trapFocus>
      <Popover.Target>
        <Button variant="default" onClick={() => setOpened(!opened)} aria-expanded={opened}>
          {t('registries.export.button')}
        </Button>
      </Popover.Target>
      <Popover.Dropdown>{body}</Popover.Dropdown>
    </Popover>
  );
}

