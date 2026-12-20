import { useState, type JSX } from 'react';
import { Button, Group, Stack } from '@mantine/core';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { saveBlob } from '@/shared/download/saveBlob';

/** Downloaded CSV: the body and the name suggested by the server (or `null`). */
export interface AuditExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * The window is valid for a request: both dates are set and the start is not later than the end.
 *
 * ⚠ The window width (92 days) is deliberately NOT checked by the client: the server knows the limit, and its refusal `auditWindowTooWide`
 * is shown as a banner with its own text.
 */
function isExportWindowValid(from: string, to: string): boolean {
  return from.length > 0 && to.length > 0 && from <= to;
}

/**
 * «Export CSV» of any audit journal tab (cells, structure, security, approvals).
 *
 * ⛔ Filters and order are the same as the person sees: `load` builds the request from the same sources (page address) as
 * the table; a separate copy would drift apart, and the file would not contain what is on screen. The export is a server stream (not
 * client-side page fetching): `fetch` → blob, because via a link the browser would show a refusal (`422`, `403`)
 * as raw JSON; here it becomes `EcrApiError` and is shown by `ErrorAlert` with the server's text.
 *
 * ⛔ Without `Security.ViewAudit` there is NO button — the server would answer `403`.
 */
export function AuditExportButton({
  from,
  to,
  fallbackName,
  load,
  tab,
}: {
  readonly from: string;
  readonly to: string;
  readonly fallbackName: string;
  readonly load: () => Promise<AuditExportFile>;
  /** Tab marker for tests/e2e (`data-audit-export`). */
  readonly tab: string;
}): JSX.Element | null {
  const session = useSession();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  if (!can(session.data, 'Security.ViewAudit')) return null;

  const run = async (): Promise<void> => {
    if (busy) return;
    setBusy(true);
    setError(null);

    try {
      const file = await load();
      saveBlob(file.blob, file.fileName ?? fallbackName);
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Stack gap="xs" mb="md">
      <Group justify="flex-end">
        <Button
          variant="default"
          loading={busy}
          disabled={!isExportWindowValid(from, to)}
          data-audit-export={tab}
          onClick={() => void run()}
        >
          {t('audit.exportCsv')}
        </Button>
      </Group>
      {error !== null && <ErrorAlert error={error} />}
    </Stack>
  );
}

