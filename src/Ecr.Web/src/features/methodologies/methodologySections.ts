/**
 * Memory of "section collapsed/expanded" on the methodology version page.
 *
 * ⚠ The key is PER USER (`…sections.u<userId>`), not one per browser: on a
 * shared workstation the methodologist and the reviewer see the page differently, and
 * one person's choice must not collapse sections for the other. Without a known user —
 * a shared key, like `ecr.calcResults.collapsed`.
 *
 * ⚠ Storage unavailable (private window, blocked site data) — the choice simply
 * is not remembered; the page works with defaults and does not crash.
 */
const Prefix = 'ecr.methodology.sections';

/** Storage key for a user. */
export function sectionsStorageKey(userId: number | null | undefined): string {
  return userId === null || userId === undefined ? Prefix : `${Prefix}.u${String(userId)}`;
}

/** Remembered choice: `sectionId → expanded`. A corrupted record — an empty choice. */
export function readSectionChoices(userId: number | null | undefined): Record<string, boolean> {
  try {
    const raw = window.localStorage.getItem(sectionsStorageKey(userId));
    if (raw === null) return {};

    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return {};

    const choices: Record<string, boolean> = {};
    for (const [key, value] of Object.entries(parsed as Record<string, unknown>)) {
      if (typeof value === 'boolean') choices[key] = value;
    }

    return choices;
  } catch {
    return {};
  }
}

/** Writes the choice of one section without touching the rest. */
export function writeSectionChoice(
  userId: number | null | undefined,
  sectionId: string,
  expanded: boolean,
): void {
  try {
    const next = { ...readSectionChoices(userId), [sectionId]: expanded };
    window.localStorage.setItem(sectionsStorageKey(userId), JSON.stringify(next));
  } catch {
    // Storage unavailable — the choice simply will not be remembered.
  }
}
