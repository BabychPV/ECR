import { t } from '@/shared/i18n';

/**
 * ✎ AC-13: номер чернетки має хвіст-сентинел `9999` («1.1.1.9999») — технічне число «ще не опубліковано», а не
 * номер, який людина мала б читати. У переліках чернетка називається словом «Draft»; номер публікованих — як є.
 * ⚠ Лише для чернетки: опублікована версія з таким хвостом лишає номер (дані не чіпаємо).
 */
const DraftSentinel = /(?:^|\.)9999$/;

export function versionLabel(version: { readonly version: string; readonly status: string }): string {
  return version.status === 'Draft' && DraftSentinel.test(version.version) ? t('status.version.Draft') : version.version;
}
