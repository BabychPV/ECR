import { useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { showApiError } from '@/shared/ui/notify';
import { saveBlob } from '@/shared/download/saveBlob';
import { fallbackExportName } from './templateImportModel';
import { fetchTemplatePackage } from './templatePackageApi';

/**
 * "Export" of a template version: the file `<code>-<version>.ecr-template.json` (the `ecr-template-package` package).
 *
 * ⛔ There is no button without `Template.View` (the server would answer `403`). A server refusal (in particular `403`
 * `templateExportRegistries` — the template references registries that cannot be read) is shown by a toast with the localized
 * server text: a partial file is never returned.
 *
 * ⚠ The file name is given by the server (`Content-Disposition`); the fallback — from the template code and version.
 */
export function TemplateExportButton({
  templateVersionId,
  templateCode,
  version,
}: {
  readonly templateVersionId: number;
  readonly templateCode: string;
  readonly version: string;
}): JSX.Element | null {
  const session = useSession();
  const [busy, setBusy] = useState(false);

  if (!can(session.data, 'Template.View')) return null;

  const run = async (): Promise<void> => {
    if (busy) return;
    setBusy(true);

    try {
      const file = await fetchTemplatePackage(templateVersionId);
      saveBlob(file.blob, file.fileName ?? fallbackExportName(templateCode, version));
    } catch (error) {
      showApiError(error);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Button
      variant="subtle"
      size="xs"
      loading={busy}
      onClick={() => void run()}
      aria-label={t('templatePackage.exportVersionLabel', { version })}
      data-template-export={String(templateVersionId)}
    >
      {t('templatePackage.export')}
    </Button>
  );
}
