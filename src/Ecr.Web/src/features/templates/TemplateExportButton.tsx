import { useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { showApiError } from '@/shared/ui/notify';
import { saveBlob } from '@/features/piData/saveBlob';
import { fallbackExportName } from './templateImportModel';
import { fetchTemplatePackage } from './templatePackageApi';

/**
 * «Експорт» версії шаблону: файл `<код>-<версія>.ecr-template.json` (пакет `ecr-template-package`).
 *
 * ⛔ Кнопки немає без `Template.View` (сервер відповів би `403`). Відмову сервера (зокрема `403`
 * `templateExportRegistries` — шаблон посилається на довідники, яких не можна читати) показує тост із локалізованим
 * текстом сервера: часткового файлу ніколи не віддається.
 *
 * ⚠ Ім'я файлу називає сервер (`Content-Disposition`); запасне — з коду шаблону й версії.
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
      size="compact-xs"
      loading={busy}
      onClick={() => void run()}
      aria-label={t('templatePackage.exportVersionLabel', { version })}
      data-template-export={String(templateVersionId)}
    >
      {t('templatePackage.export')}
    </Button>
  );
}
