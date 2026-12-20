import { t } from '@/shared/i18n';

/**
 * ✎ DOCUX (UI review 27.11): methodology version modes in words. The methodology list showed raw enum values
 * ("LEGACY · ERRORSONLY" — the Badge also converted them to upper case); now — "Legacy numbers · trace: errors only" and
 * an explanation of each in the hint. An unknown value (a new server mode) — as is, not blank.
 *
 * ⚠ Keys are LITERALS (the catalogue guard parses only that way).
 */
export function numericModeLabel(mode: string): string {
  switch (mode) {
    case 'Legacy':
      return t('methodologies.mode.numeric.Legacy');
    case 'Strict':
      return t('methodologies.mode.numeric.Strict');
    default:
      return mode;
  }
}

export function numericModeHint(mode: string): string | null {
  switch (mode) {
    case 'Legacy':
      return t('methodologies.mode.numeric.LegacyHint');
    case 'Strict':
      return t('methodologies.mode.numeric.StrictHint');
    default:
      return null;
  }
}

export function traceLevelLabel(level: string): string {
  switch (level) {
    case 'Off':
      return t('methodologies.mode.trace.Off');
    case 'ErrorsOnly':
      return t('methodologies.mode.trace.ErrorsOnly');
    case 'Full':
      return t('methodologies.mode.trace.Full');
    default:
      return level;
  }
}

export function traceLevelHint(level: string): string | null {
  switch (level) {
    case 'Off':
      return t('methodologies.mode.trace.OffHint');
    case 'ErrorsOnly':
      return t('methodologies.mode.trace.ErrorsOnlyHint');
    case 'Full':
      return t('methodologies.mode.trace.FullHint');
    default:
      return null;
  }
}

export function calendarModeLabel(mode: string): string {
  switch (mode) {
    case 'Actual':
      return t('methodologies.mode.calendar.Actual');
    case 'Fixed365':
      return t('methodologies.mode.calendar.Fixed365');
    case 'Fixed360':
      return t('methodologies.mode.calendar.Fixed360');
    default:
      return mode;
  }
}

/** "Legacy numbers · trace: errors only" and an explanation of both (hint); `calendar` — only where it is shown. */
export function versionModes(version: { readonly numericMode: string; readonly traceLevel: string; readonly calendarMode?: string }): {
  readonly label: string;
  readonly hint: string;
} {
  const parts = [numericModeLabel(version.numericMode)];
  if (version.calendarMode !== undefined) parts.push(calendarModeLabel(version.calendarMode));
  parts.push(traceLevelLabel(version.traceLevel));
  const hints = [numericModeHint(version.numericMode), traceLevelHint(version.traceLevel)].filter((hint): hint is string => hint !== null);

  return { label: parts.join(' · '), hint: hints.join(' ') };
}

/**
 * B-16: a short mode name for the methodology list ("Same as the old system"); the full "Legacy numbers · trace: errors only"
 * and the explanation are in the hint. An unknown mode — as is.
 */
export function versionBadge(version: { readonly numericMode: string; readonly traceLevel: string }): {
  readonly label: string;
  readonly hint: string;
} {
  const full = versionModes(version);
  const label =
    version.numericMode === 'Legacy'
      ? t('methodologies.mode.badge.Legacy')
      : version.numericMode === 'Strict'
        ? t('methodologies.mode.badge.Strict')
        : numericModeLabel(version.numericMode);

  return { label, hint: full.hint.length === 0 ? full.label : `${full.label}. ${full.hint}` };
}

/** The methodology name in the list: "Name (CODE)", and when the name is the code itself (or empty; case does not matter: "Common" = "COMMON"), the code once. */
export function methodologyTitle(name: string, code: string): { readonly name: string; readonly code: string | null } {
  const trimmed = name.trim();
  return trimmed.length === 0 || trimmed.toLocaleLowerCase() === code.toLocaleLowerCase() ? { name: code, code: null } : { name: trimmed, code };
}

/** Whether a methodology fits the search (code or name, case-insensitive). */
export function methodologyMatches(query: string, name: string, code: string): boolean {
  const needle = query.trim().toLocaleLowerCase();
  return needle.length === 0 || code.toLocaleLowerCase().includes(needle) || name.toLocaleLowerCase().includes(needle);
}
