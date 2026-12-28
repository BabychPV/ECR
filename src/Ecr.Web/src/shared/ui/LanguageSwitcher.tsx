import { useEffect, useMemo, useState, type JSX } from 'react';
import { SegmentedControl, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { LanguageDto, UiStringCatalog } from '@/api/types';
import { language, loadCatalog, setLanguage, t, type Scope } from '@/shared/i18n';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { closeNotificationButtonProps } from './a11yLabels';
import { flushUnsaved, hasUnsavedChanges } from './unsavedSources';

/**
 * Languages that have at least one own translation (`R-16`).
 *
 * ⛔ The registry offered `ru`/`kz`, but the catalog has zero strings for them: the server
 * substitutes the missing translation with English (`UiStringResolver.Compose`), so
 * a person chose «Russian» and got the same English interface, just
 * with a different label in the switcher. A choice that changes nothing is not a choice.
 *
 * ⚠ Coverage comes from the CATALOG, not from `GET /ui-strings/coverage`: that requires
 * `System.ManageLocalization`, while the switcher is seen by everyone. A language is considered
 * translated if its slice has at least one string that differs from the default
 * language - i.e. exactly what the person will see on screen.
 *
 * ⚠ Degradation is toward SHOWING: the slice failed to load - the language stays (as it
 * was before this change), because hiding a language over a network failure is worse than
 * offering an untranslated one. The current language always stays: otherwise
 * the switcher would show something other than what is chosen.
 *
 * ⚠ Cached for long (like the registry itself): translations appear once in
 * weeks, not between two openings of the menu.
 *
 * ✎ AN-40 / L9-13: for the private area the flag is computed by the server -
 * `hasTranslations` in `GET /api/v1/languages`. When it is present for EVERY language,
 * the catalogs are not fetched at all (before - the full private catalog of every language,
 * ~1 MB on the first menu open, and while they were loading, languages were hidden).
 * The public area (login page) computes, as before, from its own small slice:
 * the anonymous `bootstrap` does not return the flag.
 */
export function useTranslatedLanguages(
  languages: readonly LanguageDto[] | undefined,
  scope: Scope,
): LanguageDto[] {
  const all = useMemo(() => languages ?? [], [languages]);
  const fallback = all.find((item) => item.isDefault);
  const flagged = scope === 'private' && all.length > 0 && all.every((item) => typeof item.hasTranslations === 'boolean');

  // Slices by language code: `undefined` - still loading, `null` - refusal.
  const [catalogs, setCatalogs] = useState<Record<string, Strings | null>>({});

  useEffect(() => {
    if (fallback === undefined || flagged) return;

    let live = true;

    for (const item of all) {
      void catalogOf(item.code, scope).then((strings) => {
        if (live) setCatalogs((previous) => ({ ...previous, [item.code]: strings }));
      });
    }

    return () => {
      live = false;
    };
  }, [all, fallback, flagged, scope]);

  if (fallback === undefined) return [...all];

  const current = language();

  if (flagged) return all.filter((item) => item.isDefault || item.code === current || item.hasTranslations === true);

  const reference = catalogs[fallback.code];

  return all.filter((item) => {
    if (item.isDefault || item.code === current) return true;

    const own = catalogs[item.code];

    // A refusal of either of the two slices - we do not know, and we do not hide.
    if (own === null || reference === null) return true;

    // Still loading - we do not show yet: otherwise the item would appear and vanish a moment later.
    if (own === undefined || reference === undefined) return false;

    return Object.entries(own).some(([key, value]) => reference[key] !== value);
  });
}

type Strings = UiStringCatalog['strings'];

/**
 * The language catalog slice - one request per tab session.
 *
 * ⚠ Own memory, not React Query: the hook is also needed by the login page, which
 * renders outside `QueryClientProvider` (see `usePublicBootstrap`).
 * A refusal is not cached - the next menu opening will try again.
 */
const catalogCache = new Map<string, Promise<Strings | null>>();

function catalogOf(code: string, scope: Scope): Promise<Strings | null> {
  const key = `${code}:${scope}`;
  const hit = catalogCache.get(key);
  if (hit !== undefined) return hit;

  const made = apiFetch<UiStringCatalog>(
    `/api/v1/ui-strings/${encodeURIComponent(code)}?scope=${scope}`,
  ).then(
    (catalog) => (catalog !== null && typeof catalog === 'object' && typeof catalog.strings === 'object' ? catalog.strings : null),
    () => null,
  );

  void made.then((strings) => {
    if (strings === null) catalogCache.delete(key);
  });

  catalogCache.set(key, made);

  return made;
}

/** Resets the slice memory - for tests. */
export function resetLanguageCoverage(): void {
  catalogCache.clear();
}

/**
 * UI language switcher (T9 of directive №11, `FR-14.9`).
 *
 * ⛔ The language list comes from the registry (`useLanguages`, `GET /api/v1/languages`), not a
 * constant `['en', 'ru', 'kz']` in the bundle: exactly this is forbidden by the requirement
 * «adding a language is a registry entry, not a client build» (`shared/i18n/index.ts`).
 *
 * ✎ `R-16`: and only those from the registry that have a translation (`useTranslatedLanguages`
 * above). With no language other than one, the switcher hides - a choice of one
 * item is not a choice (the same approach as on the login page).
 */
export function LanguageSwitcher(): JSX.Element | null {
  // Redraws the label of the chosen language after `setLanguage`/`loadCatalog`
  // (both eventually call `bumpCatalog`, `D-138`).
  useCatalog();

  const languages = useLanguages();
  const queryClient = useQueryClient();
  // ⚠ The scope is `private`: the switcher lives in the user menu, i.e. after
  // login, and the person sees the translation of the private slice.
  const offered = useTranslatedLanguages(languages.data, 'private');
  const data = offered.map((item) => ({
    value: item.code,
    label: item.nameNative,
  }));

  // ⚠ It hides rather than drawing an empty list: the language registry being unavailable is a
  // rare network failure, not a reason to show a switcher without a single
  // choice item. One item is not a choice either (`R-16`).
  if (data.length <= 1) return null;

  const change = (value: string): void => {
    if (value === language()) return;

    // ⛔ T4-05: with a page with unsaved input (a server-rejected edit, «Retry
    // save») the switcher showed the new language, the shell was translated, and the page stayed in the
    // old language without any explanation: the remount in `AppLayout` (T3-02) deliberately waits for
    // saving so as not to destroy input. Now we save first (as on leaving the
    // page); if that failed - we do NOT change the language (the switcher stays on the current one, i.e.
    // shows the truth) and say what to do. A clean state - as before, immediately.
    if (!hasUnsavedChanges()) {
      applyLanguage(value, queryClient);
      return;
    }

    // ⚠ A failure of the saving itself (a rejected promise) - the same as «not saved»: we do not
    // change the language and say why, rather than leave an unhandled refusal with no trace on screen.
    void flushUnsaved()
      .catch(() => false)
      .then((saved) => {
        if (saved) {
          applyLanguage(value, queryClient);
          return;
        }

        notifications.show({
          color: 'statusWarning',
          message: t('profile.languageUnsavedBlocked'),
          closeButtonProps: closeNotificationButtonProps,
        });
      });
  };

  return (
    <div>
      <Text size="xs" c="dimmed" mb="xs" id="ecr-language-label">
        {t('profile.language')}
      </Text>

      {/* ✎ C-13 (P-1206-FULL-UI-PASS): the native `<select>` was the only one in the menu among the theme, density
          and text size `SegmentedControl`s - now the same switcher. ⚠ Not Mantine `Select`: the user menu is in the entry chunk, and
          `Select` would pull the Combobox core onto every route (+4.6 KB gzip, `DocumentPage` beyond the D-132 limit). There are
          three languages in the registry; the switcher fits more too - the segments just get narrower. */}
      <SegmentedControl
        fullWidth
        size="xs"
        aria-labelledby="ecr-language-label"
        data={data}
        value={language()}
        onChange={change}
      />
    </div>
  );
}

/** Prefixes of query keys whose responses contain localized server text (CL-29). */
const LOCALIZED_QUERY_KEYS: readonly (readonly string[])[] = [
  ['health'], ['jobs'], ['jobs-summary'], ['job'],
  // The structure of a template version: the symbols of the units of its columns.
  ['templates', 'version'],
];

/** Applies the chosen language: remembers the choice and fetches the catalog (`D-134`). */
function applyLanguage(value: string, queryClient: QueryClient): void {
  setLanguage(value);

  // ✎ CL-29: these server responses carry LOCALIZED text (Accept-Language), while the
  // cache keys do not contain the language: without invalidation after switching, responses in the old
  // language would remain (staleTime 30 s, refetchInterval 60 s). Invalidation, not language in the key: the keys
  // `['job', id]` are shared by ~15 consumers (poll, followImportJob, useCellPatch), changing
  // them would affect other people's screens; invalidation only re-requests active ones and marks
  // inactive ones stale - the cache of the other screens and unsaved data are not touched.
  for (const key of LOCALIZED_QUERY_KEYS) void queryClient.invalidateQueries({ queryKey: key });

  // ⛔ Without this call the switcher only remembers the choice in
  // `localStorage`: `t()` still reads the catalog loaded for the
  // OLD language (`loaded` in `shared/i18n/index.ts` is filled only with
  // what was explicitly requested), and the visible text will not change until the
  // next page open.
  //
  // ⚠ The scope is `private`: the switcher sits in `UserMenu`, and that is
  // a part of the app shown only after login; the private slice
  // contains everything, including shared keys (`common.*`, `app.*`).
  void loadCatalog(value, 'private');
}
