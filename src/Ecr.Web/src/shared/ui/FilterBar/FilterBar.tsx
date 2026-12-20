import { useEffect, useMemo, useRef, type JSX, type ReactNode } from 'react';
import { Button, Select, TextInput } from '@mantine/core';
import { useSearchParams } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { useFieldDraft } from '../useFieldDraft';
import { useUrlParamsSetter, useUrlState } from '../useUrlState';
import { FilterInline, FilterRow } from './FilterRow';

/**
 * Filter row of the kit (`KIT.md` §6.3, directive No. 15 §2, Layer 3).
 *
 * ⛔ **Values live in the ADDRESS, not in `useState`** (`FV-14.29`). This is not
 * a preference: a filtered list is exactly what a person sends to a colleague
 * ("look at this") and returns to tomorrow. With local state
 * the link opens as an empty screen asking to choose everything anew.
 * The mechanism already exists — `useUrlState`; a second one next to it would diverge from the first
 * on `replace: true` (a filter change does NOT add a history entry) and would bring back
 * a "Back" that rolls the filter back ten times instead of leaving the
 * page.
 *
 * ⛔ **Each field calls `useUrlState` ITSELF, as a separate component.** Hooks are not
 * called in a loop over a prop: the list of filters in `ListPage` depends on
 * permissions and on the tab, so its length changes between renders — and the order of
 * hooks would shift.
 */

/** A filter value option. */
export interface FilterOption {
  /** The value that goes into the address. */
  readonly value: string;

  /** Option label — a ready UI string, not a catalog key. */
  readonly label: string;
}

/** One list filter. */
export interface FilterSpec {
  /** Identifier — also the NAME OF THE ADDRESS PARAMETER. */
  readonly id: string;

  /**
   * Field label.
   *
   * ⚠ Specifically a label, not a `placeholder` (`FV-14.20`): a placeholder disappears on
   * selection, and a person who looked away for a second no longer knows what exactly
   * is being narrowed. The linter requires it as a separate rule.
   */
  readonly label: string;

  /** Hint in an empty field ("All kinds") — an ADDITION to the label: without a selection the field does not look unfilled. */
  readonly placeholder?: string | undefined;

  /** Options. */
  readonly options: readonly FilterOption[];
}

/** Free-text search field. */
interface FilterBarSearch {
  /** Field label. */
  readonly label: string;

  /** Address parameter name; default — `q`. */
  readonly param?: string | undefined;

  /** Hint inside the field — an ADDITION to the label, not a replacement. */
  readonly placeholder?: string | undefined;
}

interface FilterBarProps {
  /** Free-text search field; without it there is no field at all (`D15-06`). */
  readonly search?: FilterBarSearch | undefined;

  /** List filters. */
  readonly filters?: readonly FilterSpec[] | undefined;

  /** What to put on the right (view switch, export). */
  readonly right?: ReactNode;

  /** Reset button label; see `ClearGlyph`. */
  readonly clearLabel?: string | undefined;

  /** The values changed. Called also on reading from the address at open. */
  readonly onChange?: ((values: Readonly<Record<string, string>>) => void) | undefined;
}

/** Default search parameter name. */
const DefaultSearchParam = 'q';

/**
 * Default reset button label.
 *
 * ⛔ A symbol, not an English word: there is no key for "Clear filters" in the catalog
 * (`09-seed.sql`), and this PR cannot add one — the seed is a shared
 * resource of the parallel phase. `t()` on a nonexistent key would show the screen reader
 * `⟦filters.clear⟧` (`D-138`), and a hardcoded English literal would stay
 * English in the Kazakh interface too. The glyph is the same in all three languages
 * of the product.
 *
 * ⚠ A named gap, not a permanent decision: the caller passes `clearLabel` as
 * soon as the key appears, and not a single line of this file changes.
 */
const ClearGlyph = '×';

export function FilterBar({
  search,
  filters,
  right,
  clearLabel = ClearGlyph,
  onChange,
}: FilterBarProps): JSX.Element | null {
  const [params] = useSearchParams();
  const setParams = useUrlParamsSetter();

  const searchParam = search?.param ?? DefaultSearchParam;

  /*
   * ⚠ The list of NAMES owned by this filter row. Reset clears exactly
   * those, not the whole address: `?panel=`, `?tab=` and `?periodKey=` belong to the screen, and
   * a "Clear filters" that sweeps away the open drawer along with the filter is not what
   * the user asked for.
   */
  const names = useMemo(() => {
    const list = filters === undefined ? [] : filters.map((filter) => filter.id);

    return search === undefined ? list : [searchParam, ...list];
  }, [filters, search, searchParam]);

  const values = useMemo<Readonly<Record<string, string>>>(() => {
    const entries: [string, string][] = [];

    for (const name of names) {
      const value = params.get(name);
      if (value !== null && value.length > 0) entries.push([name, value]);
    }

    return Object.fromEntries(entries);
  }, [names, params]);

  /*
   * ⛔ The button appears BY ITSELF — and that is why it is bound to the address contents,
   * not to a flag from the screen. One would have to remember to flip the flag in
   * each of the four places where a value changes (field, list, address
   * from outside, "Back"), and the first forgotten place would leave a button that clears
   * nothing, or hide a needed one.
   */
  const hasValues = Object.keys(values).length > 0;

  /*
   * ⚠ `onChange` is called from an EFFECT, not from the field handler: the value can
   * change bypassing the filter row too — by a `StatStrip` button, a link from
   * a neighboring screen, "Back". The field handler does not know about these paths, and
   * the page would get a notification for only half of the changes.
   */
  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;

  const valuesRef = useRef(values);
  valuesRef.current = values;

  // ⚠ The dependency is a STRING, not an object: `values` is rebuilt on each
  // render, and comparing by reference would call the handler endlessly.
  const signature = JSON.stringify(values);

  useEffect(() => {
    onChangeRef.current?.(valuesRef.current);
  }, [signature]);

  // `D15-06`: an empty filter row is not drawn — it would eat up spacing.
  if (search === undefined && (filters === undefined || filters.length === 0) && right == null) {
    return null;
  }

  return (
    // ⚠ Fields here have no `size` — that is, `sm`; the row must know this so that the reset
    // button sits at the center of the field, not on its lower edge (`FilterRow`).
    <FilterRow size="sm" gap="sm" mb="md" data-filter-bar="true">
      {search !== undefined && (
        <SearchField param={searchParam} label={search.label} placeholder={search.placeholder} />
      )}

      {filters?.map((filter) => (
        <SelectField key={filter.id} spec={filter} clearLabel={clearLabel} />
      ))}

      {hasValues && (
        <FilterInline>
          <Button
            variant="default"
            data-filter-clear="true"
            onClick={() => {
              /*
               * ⛔ ONE transition for all parameters (`useUrlParamsSetter`), not
               * a setter for each: two `setSearchParams` calls synchronously in
               * one handler lost BOTH changes, not just the second
               * (`useUrlState.ts`, UI audit lane 3). Resetting three filters
               * with three calls would reset none.
               */
              setParams(Object.fromEntries(names.map((name) => [name, null])));
            }}
          >
            {clearLabel}
          </Button>
        </FilterInline>
      )}

      {right}
    </FilterRow>
  );
}

/** Free-text search field: the value is in the address. */
function SearchField({
  param,
  label,
  placeholder,
}: {
  readonly param: string;
  readonly label: string;
  readonly placeholder?: string | undefined;
}): JSX.Element {
  const [value, setValue] = useUrlState(param);
  // ⛔ The field shows its OWN value, not the address (`useFieldDraft`): controlled
  // by the address, it lost characters on slow render — the address is updated by a
  // transition and lags (live stand, "Row key"/"Rule", 2026-09-24).
  // "Clear filters" and navigation are accepted when the field is not focused.
  const field = useFieldDraft(value ?? '');

  return (
    <TextInput
      label={label}
      placeholder={placeholder}
      value={field.value}
      onFocus={field.onFocus}
      onBlur={field.onBlur}
      onChange={(event) => {
        field.setValue(event.currentTarget.value);
        setValue(event.currentTarget.value);
      }}
    />
  );
}

/** List filter: the value is in the address. */
function SelectField({
  spec,
  clearLabel,
}: {
  readonly spec: FilterSpec;
  readonly clearLabel: string;
}): JSX.Element {
  const [value, setValue] = useUrlState(spec.id);

  return (
    <Select
      label={spec.label}
      // ✎ DOCUX (UI review 27.11): an empty filter field looked unfilled — the page's "All …", otherwise the generic "All"
      // (like "All projects / All states" in Documents).
      placeholder={spec.placeholder ?? t('filters.all')}
      data={[...spec.options]}
      value={value}
      onChange={(next) => {
        setValue(next);
      }}
      /*
       * ⚠ `clearable` instead of a separate "All" option: an option would need
       * its own UI string, which is not in the catalog, while the Mantine cross
       * gets its name from the same `clearLabel` this filter
       * row already has. A button without a name would fail `button-name` in the `a11y` gate.
       */
      clearable
      clearButtonProps={{ 'aria-label': clearLabel }}
    />
  );
}
