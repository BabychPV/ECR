import { t } from '@/shared/i18n';

/**
 * ✎ AC-13: a draft number has a sentinel tail `9999` ("1.1.1.9999") — a technical number "not published yet", not a
 * number a person should read. In lists a draft is called by the word "Draft"; published numbers — as is.
 * ⚠ Only for a draft: a published version with such a tail keeps its number (we do not touch the data).
 */
const DraftSentinel = /(?:^|\.)9999$/;

export function versionLabel(version: { readonly version: string; readonly status: string }): string {
  return version.status === 'Draft' && DraftSentinel.test(version.version) ? t('status.version.Draft') : version.version;
}
