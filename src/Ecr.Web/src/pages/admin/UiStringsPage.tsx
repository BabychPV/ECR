import { useCallback, useDeferredValue, useEffect, useMemo, useState, type JSX } from 'react';
import { Group, Select, Switch, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { SetUiStringRequest, UiStringCatalog, UiStringRevisionResponse } from '@/api/types';
import { UiStringsCsvPanel } from '@/features/localization/UiStringsCsvPanel';
import { UiStringsTable } from '@/features/localization/UiStringsTable';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { joinedError } from '@/shared/ui/failedRead';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FilterInline, FilterRow } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { showApiError, showDone } from '@/shared/ui/notify';
import { useUrlState } from '@/shared/ui/useUrlState';
import { DefaultLanguage, t } from '@/shared/i18n';

/**
 * UI strings editor (`FR-14.9`, `D-95`).
 *
 * ⛔ The `PUT /ui-strings/{lang}/{key}` action had no consumer in the client at all
 * (`A7-39`). This is not a trifle: the requirement says that **the interface's own strings
 * come from the server** precisely so that translation is the job of a
 * terminologist, not a developer. Without this screen the only way to fix
 * a label remained SQL against the production database.
 *
 * ⛔ Comparison with the default language is the main column here. A missing
 * translation is replaced by English and **looks like a translation**: otherwise it is impossible to see that
 * in Kazakh half of the interface is in English.
 *
 * ⚠ Any write raises the catalog `Revision`, i.e. the `ETag`. Clients
 * re-read the strings on the next open — not instantly, and this is intentional:
 * there is no point in broadcasting a label change to all open tabs.
 *
 * ⛔ F10 (`docs/build/UI-WALKTHROUGH.md`): the screen drew the **whole** catalog
 * in one table — 1340 rows, page height 50 730 px, and no
 * summary of how many there are at all. Now rows are drawn in CHUNKS on
 * scroll (`RowsPerChunk`), and the counter next to the filter says "this many out of
 * that many".
 *
 * ⚠ The technique is the same one that already works for document grids
 * (`features/grid/SheetTables.tsx`): an `IntersectionObserver` on a sentinel at the end of
 * the list, a new observer for each chunk (otherwise a sentinel that stays in the
 * visible area would no longer report itself), and full degradation to
 * "draw everything" where `IntersectionObserver` is absent.
 *
 * ⚠ There are NO pages (pagination) here, deliberately: the catalog arrives as ONE
 * document (`GET /ui-strings/{lang}` returns `strings` whole), so client-side pages
 * would reduce neither the request nor the memory — they would only add steps
 * for the person. What is expensive here is drawing, and that is exactly what is removed.
 */
/**
 * How many rows are drawn per scroll step.
 *
 * ⚠ A hundred, not twenty: a row here is three text cells and a button, and a chunk
 * smaller than the screen would mean the sentinel stays visible after each step
 * and the list "catches up" in a series of ticks instead of one.
 */
export const RowsPerChunk = 100;

/**
 * How much earlier than the sentinel appearing on screen to draw the next chunk.
 *
 * ⚠ The same number and the same reason as in `SheetTables.tsx`: a margin of about
 * a third of the screen, so that the person does not see the end of the list while it grows.
 */
const LoadAheadMargin = '200px 0px';

/** A stable empty value — so that `UiStringsTable` (`memo`) does not get a new `{}` on every render. */
const NoStrings: Record<string, string> = {};

type UiStringCoverageResponse = components['schemas']['UiStringCoverageResponse'];
type UiStringListResponse = components['schemas']['UiStringListResponse'];

export function UiStringsPage(): JSX.Element {
  const queryClient = useQueryClient();
  const languages = useLanguages();

  const [rawLang, setLang] = useUrlState('lang');
  const lang = rawLang ?? DefaultLanguage;
  const [filter, setFilter] = useState('');

  /*
   * ⛔ Live defect (2026-09-24, measured on the stand): "Filter by key" filtered and
   * redrew the table SYNCHRONOUSLY on every character — up to 227 ms per
   * character (dev). The input field updates immediately (`filter`), while the list and
   * table follow the DEFERRED value: React draws them in an interruptible render
   * after the frame with the new character, and `UiStringsTable` (`memo`) is not touched
   * at all in the urgent render. The filter result is the same — it only
   * catches up with the field, rather than blocking it.
   */
  const deferredFilter = useDeferredValue(filter);

  // Which key we are editing and what exactly was entered.
  const [editingKey, setEditingKey] = useState<string | null>(null);
  const [draft, setDraft] = useState('');

  /** Catalog of the selected language; the private scope contains everything visible after sign-in. */
  const catalog = useQuery({
    queryKey: ['ui-strings', lang],
    queryFn: () => apiFetch<UiStringCatalog>(`/api/v1/ui-strings/${lang}?scope=private`),
  });

  /**
   * Catalog of the default language — for comparison.
   *
   * ⚠ Always read, even when the selected language is the default: otherwise
   * the "as in the original" column would appear and disappear, and the table would change
   * width when switching languages.
   */
  const reference = useQuery({
    queryKey: ['ui-strings', DefaultLanguage],
    queryFn: () => apiFetch<UiStringCatalog>(`/api/v1/ui-strings/${DefaultLanguage}?scope=private`),
  });

  /**
   * Translation coverage by language (`BE-13`).
   *
   * ⚠ A failure here does NOT crash the page: the counters are a reference above the table, and
   * without them the editor stays functional. Hence the query is outside `AsyncBoundary`.
   */
  const coverage = useQuery({
    queryKey: ['ui-strings', 'coverage'],
    queryFn: () => apiFetch<UiStringCoverageResponse>('/api/v1/ui-strings/coverage'),
  });

  const [missingOnly, setMissingOnly] = useState(false);
  const isDefault = lang === DefaultLanguage;

  /**
   * The "raw" list of missing ones — WITHOUT substitution by the default language (`BE-13`).
   *
   * ⛔ The catalog above returns already-substituted values, and a missing translation in
   * it is invisible; the guess "the value matches the original" lies on
   * every "OK" and "ID". Here the server answers, and it sees the database.
   */
  const missing = useQuery({
    queryKey: ['ui-strings', 'missing', lang],
    queryFn: () =>
      apiFetch<UiStringListResponse>(
        `/api/v1/ui-strings?lang=${encodeURIComponent(lang)}&missingOnly=true`,
      ),
    enabled: missingOnly && !isDefault,
  });

  /**
   * ✎ C-01: language rows with the "changed" flag (`customized` — the translation was written by a person). Only for the translation language:
   * the default language has no base to restore from.
   */
  const raw = useQuery({
    queryKey: ['ui-strings', 'raw', lang],
    queryFn: () => apiFetch<UiStringListResponse>(`/api/v1/ui-strings?lang=${encodeURIComponent(lang)}`),
    enabled: !isDefault,
  });

  const customized = useMemo(
    () => new Set((raw.data?.items ?? []).filter((item) => item.customized === true).map((item) => item.key)),
    [raw.data],
  );

  const save = useMutation({
    mutationFn: (target: { key: string; value: string }) =>
      apiFetch<UiStringRevisionResponse>(
        `/api/v1/ui-strings/${lang}/${encodeURIComponent(target.key)}`,
        {
          method: 'PUT',
          body: JSON.stringify({
            value: target.value,

            // ⛔ Scope is VISIBILITY, not a category (`D-114`). The editor works
            // with the private one: everything visible only after sign-in. Public strings —
            // the sign-in page and authentication error texts — are edited
            // together with the delivery, since they are seen by someone who has not signed in yet.
            scope: 'Private',
          } satisfies SetUiStringRequest),
        },
      ),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: ['ui-strings'] });
      setEditingKey(null);
      showDone(t('uiStrings.saved', { revision: result.revision }));
    },
    onError: showApiError,
  });

  const strings = catalog.data?.strings ?? NoStrings;
  const original = reference.data?.strings ?? NoStrings;

  // ⚠ The key list is taken from the DEFAULT LANGUAGE, not the selected one: for
  // an untranslated language the server returns substituted values, and taking keys
  // from there would show exactly the same rows and never reveal
  // the missing ones.
  const onlyMissing = missingOnly && !isDefault;
  const missingItems = missing.data?.items;

  const keys = useMemo(() => {
    const needle = deferredFilter.toLowerCase();
    const missingKeys = new Set((missingItems ?? []).map((item) => item.key));

    return Object.keys(original)
      .filter((key) => key.toLowerCase().includes(needle))
      .filter((key) => !onlyMissing || missingKeys.has(key))
      .sort((a, b) => a.localeCompare(b));
  }, [original, deferredFilter, onlyMissing, missingItems]);

  /** How many rows are currently drawn. */
  const [shown, setShown] = useState(RowsPerChunk);

  /*
   * ⛔ The chunk is reset on filter or language change. Without this a person who
   * scrolled to the thousandth row and then entered a filter with five
   * matches would be left with the counter "1000 of 5": `shown` greater than
   * the list is not "shown more", it simply lies.
   */
  useEffect(() => {
    setShown(RowsPerChunk);
  }, [deferredFilter, lang, missingOnly]);

  const visible = useMemo(() => keys.slice(0, shown), [keys, shown]);

  const saveMutate = save.mutate;
  const startEdit = useCallback((key: string, initial: string) => {
    setEditingKey(key);
    setDraft(initial);
  }, []);
  const cancelEdit = useCallback(() => setEditingKey(null), []);
  const saveKey = useCallback(
    (key: string) => saveMutate({ key, value: draft }),
    [saveMutate, draft],
  );
  // ✎ C-01: "Restore default" — the same PUT of the COLUMN language with an empty value (on the server this is "remove the translation":
  // the row is taken from the default language again, `UiStringResolver.Compose`).
  const revertKey = useCallback((key: string) => saveMutate({ key, value: '' }), [saveMutate]);

  /** Sentinel at the end of the list; the observer catches its appearance. */
  const [sentinelNode, setSentinelNode] = useState<HTMLDivElement | null>(null);

  useEffect(() => {
    if (shown >= keys.length) return;

    /*
     * ⚠ No `IntersectionObserver` (a very old browser) — we draw everything, as
     * before this card. A deliberate degradation to the PREVIOUS, working behavior:
     * the page stays usable, just expensive.
     */
    if (typeof IntersectionObserver === 'undefined') {
      setShown(keys.length);

      return;
    }

    /*
     * ⛔ The sentinel is in STATE (callback ref), not in `useRef`: on a language change the catalog
     * is new, and while it loads `AsyncBoundary` draws a skeleton and there is no sentinel in the DOM;
     * `shown` and `keys.length` after the catalog arrives are the same (9605 for
     * each language), so an effect depending on them alone would not restart — and
     * the observer would never exist. The node appearing restarts the effect itself.
     */
    const node = sentinelNode;
    if (node === null) return;

    const observer = new IntersectionObserver(
      (entries) => {
        if (!entries.some((entry) => entry.isIntersecting)) return;

        setShown((previous) => previous + RowsPerChunk);
      },
      { rootMargin: LoadAheadMargin },
    );

    observer.observe(node);

    /*
     * ⚠ The observer is created ANEW for each chunk — and this is not
     * wasteful. The sentinel does not leave the DOM, it only moves lower;
     * an observer that has already reported its intersection stays silent about that
     * same element until it leaves the area and enters again. A new
     * observer reports the CURRENT intersection on its first tick — i.e.
     * it fetches the next chunk itself if the sentinel is still visible (a short page,
     * a large window).
     */
    return () => observer.disconnect();
  }, [shown, keys.length, sentinelNode]);

  return (
    <>
      <PageHeader
        title={t('uiStrings.title')}
        actions={
          <FilterRow>
            {/* ⛔ Directive D15 §0, rule L10: the language list was assembled via
                `?? []`, so a failure of `GET /api/v1/languages` gave an empty
                `Select` — "there are no languages in the system". On a screen where people TRANSLATE,
                this is the worst possible claim: a person cannot choose the target
                language and does not know why. An element without data is not drawn
                (`D15-06`), the reason is shown as a banner under the title. */}
            {languages.error === null && (
              <Select
                size="xs"
                miw={160}
                // ✎ C-01: the label says what exactly is selected — the language of the "Translation" column and of the write ("Edit"), not
                // "Language" (the CSV selector below is labeled the same way, and they were confused).
                label={t('uiStrings.translationLanguage')}
                // ⚠ While the list is in flight the field is unavailable, not empty.
                disabled={languages.isPending}
                data={(languages.data ?? []).map((language) => ({
                  value: language.code,
                  label: language.nameNative,
                }))}
                value={lang}
                onChange={(value) => setLang(value)}
                allowDeselect={false}
              />
            )}

            <TextInput
              size="xs"
              miw={220}
              label={t('uiStrings.filter')}
              value={filter}
              onChange={(event) => setFilter(event.currentTarget.value)}
            />

            {/* ⚠ For the default language the switch is disabled: it is itself
                the reference, and it has no "missing" ones by definition. */}
            <FilterInline>
              <Switch
                size="xs"
                label={t('uiStrings.missingOnly')}
                checked={onlyMissing}
                disabled={isDefault}
                onChange={(event) => setMissingOnly(event.currentTarget.checked)}
              />
            </FilterInline>

            {/* ⛔ F10: the "drawn of total" summary. No new catalog row
                is introduced here — the catalog lives in the DB seed, outside this package
                (`D-95`), — so the label is numeric and therefore the same in all languages.
                The number on the right is the answer to the question "how many are there at all",
                which was not on the screen at all. */}
            <FilterInline>
              <Text size="xs" c="dimmed" data-testid="ui-strings-count">
                {`${String(visible.length)} / ${String(keys.length)}`}
              </Text>
            </FilterInline>
          </FilterRow>
        }
      />

      {/* ⚠ The banner is here, not in the header: in `PageHeader.actions` it would have been squeezed
          into a narrow column next to the filter. The page remains
          functional for the language from the address — a list failure removes the language CHOICE, not
          the editor. */}
      {languages.error !== null && (
        <ErrorAlert error={languages.error} onRetry={() => void languages.refetch()} />
      )}

      {/* ⛔ `BE-13` part 2: exchanging translation via CSV. Editing one field
          at a time remains — it is for fixing a label; CSV exists for other work:
          handing a thousand rows to a terminologist and accepting them back. Without this
          screen both server actions were unreachable, and the guard
          `Every_server_action_has_a_UI_consumer` went red exactly on them. */}
      <UiStringsCsvPanel language={lang} />

      {/* ⚠ `Array.isArray`, not trust in the type: the type is a promise of the compiler, not
          of the network, and a response of another shape should leave the page without counters,
          not without the table. */}
      {/* ⛔ FV-14.22: a coverage failure was not drawn anywhere — the counters silently
          vanished, and the failure looked like "nothing to count". A banner, not a page
          crash: the editor below does not depend on coverage. */}
      {coverage.error !== null && (
        <ErrorAlert error={coverage.error} onRetry={() => void coverage.refetch()} />
      )}

      {/* ✎ C-11 (P-1206-FULL-UI-PASS): the coverage row arrives as a separate query and, on appearing, shifted the table down
          under the cursor. Now space for it (an `xs` row) is reserved while the query is in flight. */}
      {coverage.isPending && coverage.error === null && (
        <Group
          mih="calc(var(--mantine-line-height-xs) * var(--mantine-font-size-xs))"
          mb="xs"
          aria-hidden="true"
          data-testid="ui-strings-coverage-pending"
        />
      )}
      {coverage.data !== undefined && Array.isArray(coverage.data.languages) && (
        <Group gap="md" mb="xs" data-testid="ui-strings-coverage">
          {coverage.data.languages.map((row) => (
            <Text key={row.languageCode} size="xs" c="dimmed">
              {t('uiStrings.coverage', {
                language: row.languageCode,
                translated: row.translated,
                total: row.total,
                missing: row.missing,
              })}
            </Text>
          ))}
        </Group>
      )}

      <AsyncBoundary<UiStringCatalog>
        isPending={catalog.isPending || reference.isPending || (onlyMissing && missing.isPending)}
        error={joinedError(catalog, reference, ...(onlyMissing ? [missing] : []))}
        data={catalog.data}
        isEmpty={() => keys.length === 0}
        emptyTitle={t('uiStrings.empty')}
        emptyHint={t('uiStrings.emptyHint')}
        skeleton="table"
        onRetry={() => {
          void catalog.refetch();
          void reference.refetch();
          if (onlyMissing) void missing.refetch();
        }}
      >
        {() => (
          <UiStringsTable
            visible={visible}
            hasMore={shown < keys.length}
            sentinel={setSentinelNode}
            strings={strings}
            original={original}
            isDefault={isDefault}
            lang={lang}
            customized={customized}
            editingKey={editingKey}
            draft={draft}
            saving={save.isPending}
            onDraftChange={setDraft}
            onEdit={startEdit}
            onCancel={cancelEdit}
            onSave={saveKey}
            onRevert={revertKey}
          />
        )}
      </AsyncBoundary>
    </>
  );
}
