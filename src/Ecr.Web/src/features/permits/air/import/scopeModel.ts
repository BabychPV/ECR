import type { AirScopeCodes, AirScopeEntry, AirScopeField, AirScopeFields, AirSource } from '../airTypes';
import { NoArea } from './importModel';

/*
 * Scope of the parameter import (AIR-ON-AIR, human 02.11: "the parameter table belongs to the permit of the location and region"):
 * REGION and AREA are regular AIR_SOURCES columns of type AIR, each of one of three kinds (`GET /air-limits/scope-fields`):
 * Registry — a record of a shared reference list (field value = record id), List — a type value (value = choice text),
 * Text — free text. A pure model, without React.
 */

export const ScopeKind = { Text: 'Text', Registry: 'Registry', List: 'List' } as const;

/** Picker value for an option: Registry — record id, List — choice text. */
export function optionValue(field: AirScopeField, option: AirScopeEntry): string {
  return field.kind === ScopeKind.Registry && option.entryId !== null ? String(option.entryId) : option.code;
}

/** The option chosen in the field; for Text — `undefined`. */
export function chosenOption(field: AirScopeField, value: string): AirScopeEntry | undefined {
  if (field.kind === ScopeKind.Text || value === '') return undefined;

  return field.options.find((option) => optionValue(field, option) === value);
}

export interface AreaChoice {
  /** Show the Area field: only when the region has areas (or the region is free text and this cannot be known). */
  readonly show: boolean;
  /** Area options for the chosen region (Registry/List); for Text — empty. */
  readonly options: readonly AirScopeEntry[];
}

/**
 * Area by the chosen Region: the region is mapped to the NAE tree (`naeRegion`), and in the tree it has real areas —
 * we show only those Area values that are mapped (`naeArea`) to the areas of EXACTLY this region. A region without areas or outside the
 * tree — there is no Area field. Text region: the mapping is unknown — Area is shown without a filter.
 */
export function areaChoice(fields: AirScopeFields, codes: AirScopeCodes, region: string): AreaChoice {
  const all = fields.area.kind === ScopeKind.Text ? [] : fields.area.options;
  if (fields.region.kind === ScopeKind.Text) return { show: region.trim() !== '', options: all };

  const naeRegion = chosenOption(fields.region, region)?.naeRegion ?? null;
  if (naeRegion === null) return { show: false, options: [] };
  const areas = (codes.regions.find((item) => item.code === naeRegion)?.areas ?? [])
    .map((item) => item.code)
    .filter((code) => code !== NoArea);
  if (areas.length === 0) return { show: false, options: [] };

  return { show: true, options: all.filter((option) => option.naeArea !== null && areas.includes(option.naeArea)) };
}

/** What is missing to proceed: the required Region is empty, or Area is required and shown but empty. */
export function scopeProblem(fields: AirScopeFields, codes: AirScopeCodes, region: string, area: string): 'region' | 'area' | null {
  if (fields.region.required && region.trim() === '') return 'region';
  if (fields.area.required && areaChoice(fields, codes, region).show && area.trim() === '') return 'area';

  return null;
}

/** The chosen region is known but outside the NAE tree: NAE codes will be mapped without an area (a warning, not a block). */
export function regionOutsideTree(fields: AirScopeFields, region: string): boolean {
  const option = chosenOption(fields.region, region);

  return option !== undefined && option.naeRegion === null;
}

/**
 * `preview`/`apply` form fields (contract 1fa4642cc): Registry — `regionEntryId`/`areaEntryId`, Text/List —
 * `region`/`area`. A hidden or empty Area is not passed.
 */
export function scopeFormFields(
  fields: AirScopeFields,
  codes: AirScopeCodes,
  region: string,
  area: string,
): Readonly<Record<string, string>> {
  const out: Record<string, string> = {};
  const put = (field: AirScopeField, value: string, entryName: string, textName: string): void => {
    const trimmed = value.trim();
    if (trimmed === '') return;
    out[field.kind === ScopeKind.Registry ? entryName : textName] = trimmed;
  };

  put(fields.region, region, 'regionEntryId', 'region');
  if (areaChoice(fields, codes, region).show) put(fields.area, area, 'areaEntryId', 'area');

  return out;
}

/**
 * The scope the permit already has rows for, as the draft values of the scope step: when ALL its sources sit under one region
 * and one area (Registry — entry ids, List/Text — the stored text; an area `-` or empty is «no area»), the re-import starts from
 * it. Several scopes, a row without a region or a value the pickers no longer offer — `null` (the user chooses as for a new permit).
 */
export function priorScope(sources: readonly Pick<AirSource, 'region' | 'regionEntryId' | 'area' | 'areaEntryId'>[], fields: AirScopeFields): { region: string; area: string } | null {
  const valueOf = (field: AirScopeField, entryId: number | null | undefined, text: string | null | undefined): string => {
    if (field.kind === ScopeKind.Registry) return entryId === null || entryId === undefined ? '' : String(entryId);
    const trimmed = (text ?? '').trim();

    return trimmed === NoArea ? '' : trimmed;
  };
  const scopes = new Set(sources.map((source) => JSON.stringify([valueOf(fields.region, source.regionEntryId, source.region), valueOf(fields.area, source.areaEntryId, source.area)])));
  if (scopes.size !== 1) return null;
  const [region, area] = JSON.parse([...scopes][0] ?? '[]') as [string, string];
  if (region === '') return null;
  if (fields.region.kind !== ScopeKind.Text && chosenOption(fields.region, region) === undefined) return null;
  if (area !== '' && fields.area.kind !== ScopeKind.Text && chosenOption(fields.area, area) === undefined) return { region, area: '' };

  return { region, area };
}
