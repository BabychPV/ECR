import type { ColumnDto, RegistryEntryDto, UnitRef } from '@/api/types';

/**
 * Unit or registry entry code from the buffer → identifier (`R-01`).
 *
 * ⛔ In an Excel sheet the unit column holds `kg`, and the registry column holds
 * `KZ` or "Kazakhstan", not the internal numbers the person does not know. Without this
 * every such paste would get `422` "expects the identifier". The match is
 * EXACT only; otherwise the text goes as is and is rejected with an explanation.
 */
export function pastedIdentifier(
  text: string,
  column: ColumnDto | undefined,
  units: readonly UnitRef[],
  entriesByRegistryId: ReadonlyMap<number, readonly RegistryEntryDto[]>,
): string {
  if (column === undefined || text.trim().length === 0 || Number.isFinite(Number(text.trim()))) return text;

  if (column.dataType === 'Unit') {
    const id = unitIdOfCode(text, units);

    return id === null ? text : String(id);
  }

  if (column.dataType === 'Lookup' && column.lookupRegistryDefId !== null) {
    const id = lookupIdOfText(text, entriesByRegistryId.get(column.lookupRegistryDefId) ?? []);

    return id === null ? text : String(id);
  }

  return text;
}

/**
 * Unit identifier by its code, for paste from Excel, where the cell
 * holds `kg`, not a number (`R-01`).
 *
 * @returns `null` means there is no such unit; then the value goes as is and the
 * server decides (`422`).
 */
export function unitIdOfCode(text: string, units: readonly UnitRef[]): number | null {
  const wanted = text.trim().toLowerCase();
  if (wanted.length === 0) return null;

  // ⛔ C1-03: an index over the unit array, not `find` for every pasted cell. The first match wins, as before.
  return idByCodeIndexOf(units).get(wanted) ?? null;
}

const idByCodeCache = new WeakMap<readonly UnitRef[], ReadonlyMap<string, number>>();

function idByCodeIndexOf(units: readonly UnitRef[]): ReadonlyMap<string, number> {
  const known = idByCodeCache.get(units);
  if (known !== undefined) return known;

  const index = new Map<string, number>();
  for (const unit of units) {
    const code = unit.code.toLowerCase();
    if (!index.has(code)) index.set(code, unit.id);
  }
  idByCodeCache.set(units, index);

  return index;
}

/**
 * Entry identifier by code or name — for pasting from Excel, where the cell
 * holds `KZ` or "Kazakhstan" rather than the entry number.
 *
 * ⚠ Only an EXACT match (case-insensitive): guessing a "similar" entry on
 * paste would silently substitute another one. No match — `null`, and the
 * value goes as is: the server answers `422`, the cell stays marked.
 */
export function lookupIdOfText(text: string, entries: readonly RegistryEntryDto[]): number | null {
  const wanted = text.trim().toLowerCase();
  if (wanted.length === 0) return null;

  // ⛔ C1-03: two `entries.find(...)` per EVERY pasted cell — a reference of thousands of entries × a paste of
  // thousands of cells gave tens of millions of comparisons in a synchronous `onPaste`. Now the index is built once
  // per entries array (like `displayIndexOf`); the rule is the same: code before name, the first entry wins.
  const index = textIndexOf(entries);

  const exact = index.byCode.get(wanted) ?? index.byDisplay.get(wanted);
  if (exact !== undefined) return exact;

  // Display "143 — Aluminium oxide": Excel has only `143`. The part before " — " counts only if the match is unique.
  const lead = index.byLead.get(wanted);
  return lead !== undefined && lead !== AMBIGUOUS ? lead : null;
}

const AMBIGUOUS = -1;

const LEAD_SEPARATOR = ' — ';

interface TextIndex {
  readonly byCode: ReadonlyMap<string, number>;
  readonly byDisplay: ReadonlyMap<string, number>;
  /** The display part before " — " → id; `AMBIGUOUS` if there are several such entries. */
  readonly byLead: ReadonlyMap<string, number>;
}

const textCache = new WeakMap<readonly RegistryEntryDto[], TextIndex>();

function textIndexOf(entries: readonly RegistryEntryDto[]): TextIndex {
  const known = textCache.get(entries);
  if (known !== undefined) return known;

  const byCode = new Map<string, number>();
  const byDisplay = new Map<string, number>();
  const byLead = new Map<string, number>();
  for (const entry of entries) {
    const code = entry.code.toLowerCase();
    if (!byCode.has(code)) byCode.set(code, entry.id);

    const display = entry.display.toLowerCase();
    if (!byDisplay.has(display)) byDisplay.set(display, entry.id);

    const cut = display.indexOf(LEAD_SEPARATOR);
    if (cut > 0) {
      const lead = display.slice(0, cut).trim();
      if (lead.length > 0) byLead.set(lead, byLead.has(lead) && byLead.get(lead) !== entry.id ? AMBIGUOUS : entry.id);
    }
  }

  const built = { byCode, byDisplay, byLead };
  textCache.set(entries, built);

  return built;
}
