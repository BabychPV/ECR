import { useEffect, useRef, useState } from 'react';
import { useMantineColorScheme, type MantineColorScheme } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { loadCatalog, onLanguageChosen, setLanguage, storedLanguage } from '@/shared/i18n';
import {
  applyDensity,
  onDensityChosen,
  setDensity,
  storedDensity,
} from '@/shared/theme/preferences';
import {
  applyTextSize,
  isTextSize,
  onTextSizeChosen,
  setTextSize,
  storedTextSize,
  TextSizePreferenceKey,
} from '@/shared/theme/textSize';
import {
  NavbarCollapsedPreferenceKey,
  onNavbarCollapsedChosen,
  setNavbarCollapsed,
  storedNavbarCollapsed,
} from '@/shared/theme/navbarCollapse';
import { getPreferences } from './api';
import { PreferenceSync, reportFailure, type PreferenceBinding } from './sync';

/** Settings query key. */
export const PreferencesQueryKey = ['me', 'preferences'] as const;

/**
 * Key under which Mantine keeps the theme in `localStorage`
 * (`localStorageColorSchemeManager` by default).
 */
const ColorSchemeStorageKey = 'mantine-color-scheme-value';

const Schemes: readonly MantineColorScheme[] = ['light', 'dark', 'auto'];

function isScheme(value: unknown): value is MantineColorScheme {
  return Schemes.includes(value as MantineColorScheme);
}

function storedScheme(): MantineColorScheme | undefined {
  try {
    const raw = globalThis.localStorage?.getItem(ColorSchemeStorageKey);
    return isScheme(raw) ? raw : undefined;
  } catch {
    return undefined;
  }
}

/** Language code from the registry: `en`, `kz`, … An arbitrary string does not go into `setLanguage`. */
const LanguagePattern = /^[a-z]{2,3}$/;

/**
 * Synchronises density, language, theme and the collapsed menu with the server (`BE-20`).
 *
 * ⛔ `enabled` — only after sign-in. An anonymous user on the sign-in page works locally and
 * makes no request.
 *
 * ⚠ localStorage remains the first-render cache (no flash); the server
 * value arrives later and wins. A `GET`/`PUT` failure is silent.
 *
 * `loginLanguage` (A3, A4-01) — the language chosen on the sign-in screen (even if it coincides with the profile: the value saved in
 * settings may differ from the profile); `null` — there was no choice.
 *
 * `onSettled` — called once when the server values are applied or could not be read: from then on the language is the one of the
 * person (fx-first-request-language).
 *
 * @returns Generation number: grows when a server value is applied that
 * a component with its own state (the density switch) must re-read.
 */
export function usePreferenceSync(enabled: boolean, loginLanguage: string | null = null, onSettled?: () => void): number {
  const { colorScheme, setColorScheme } = useMantineColorScheme();
  const setSchemeRef = useRef(setColorScheme);
  const [generation, setGeneration] = useState(0);

  useEffect(() => {
    setSchemeRef.current = setColorScheme;
  }, [setColorScheme]);

  const [sync] = useState(() => {
    const bindings: PreferenceBinding[] = [
      {
        key: 'density',
        stored: () => storedDensity() ?? undefined,
        apply: (value) => {
          if (value !== 'compact' && value !== 'comfortable') return false;
          setDensity(value);
          applyDensity(value);
          return true;
        },
      },
      {
        key: TextSizePreferenceKey,
        stored: () => storedTextSize() ?? undefined,
        apply: (value) => {
          if (!isTextSize(value)) return false;
          setTextSize(value);
          applyTextSize(value);
          return true;
        },
      },
      {
        key: 'language',
        stored: () => storedLanguage() ?? undefined,
        apply: (value) => {
          if (typeof value !== 'string' || !LanguagePattern.test(value)) return false;
          setLanguage(value);
          void loadCatalog(value, 'private', true);
          return true;
        },
      },
      {
        key: 'theme',
        stored: storedScheme,
        apply: (value) => {
          if (!isScheme(value)) return false;
          setSchemeRef.current(value);
          return true;
        },
      },
      {
        key: NavbarCollapsedPreferenceKey,
        stored: storedNavbarCollapsed,
        apply: (value) => {
          if (typeof value !== 'boolean') return false;
          setNavbarCollapsed(value);
          return true;
        },
      },
    ];

    return new PreferenceSync(bindings);
  });

  const query = useQuery({
    queryKey: PreferencesQueryKey,
    queryFn: getPreferences,
    enabled,
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });

  // Person's choice → server. Only while the user is signed in.
  useEffect(() => {
    if (!enabled) return undefined;

    const offDensity = onDensityChosen((value) => {
      sync.changed('density', value);
    });
    const offTextSize = onTextSizeChosen((value) => {
      sync.changed(TextSizePreferenceKey, value);
    });
    const offLanguage = onLanguageChosen((value) => {
      sync.changed('language', value);
    });
    const offNavbar = onNavbarCollapsedChosen((value) => {
      sync.changed(NavbarCollapsedPreferenceKey, value);
    });

    return () => {
      offDensity();
      offTextSize();
      offLanguage();
      offNavbar();
    };
  }, [enabled, sync]);

  // A3: the language chosen on the sign-in screen (before the server response) is a person's choice: it is written to the server and
  // marks the key «changed», so the profile value from the DB does not override it (`reconcile` skips such keys).
  useEffect(() => {
    if (!enabled || loginLanguage === null || !LanguagePattern.test(loginLanguage)) return;

    sync.changed('language', loginLanguage);
  }, [enabled, loginLanguage, sync]);

  // The theme lives in Mantine: the change is visible only as a new `colorScheme`.
  // ⚠ The first value is the first-render cache, not a choice: we do not write it.
  const lastScheme = useRef(colorScheme);
  useEffect(() => {
    if (lastScheme.current === colorScheme) return;
    lastScheme.current = colorScheme;
    if (enabled) sync.changed('theme', colorScheme);
  }, [colorScheme, enabled, sync]);

  // The server response is applied exactly once per session.
  const reconciled = useRef(false);
  useEffect(() => {
    if (!enabled || reconciled.current || query.data === undefined) return;
    reconciled.current = true;

    const applied = sync.reconcile(query.data);
    if (applied.includes('density')) setGeneration((value) => value + 1);
    onSettled?.();
  }, [enabled, query.data, sync, onSettled]);

  useEffect(() => {
    if (query.error === null) return;
    reportFailure('GET', query.error);
    onSettled?.();
  }, [query.error, onSettled]);

  return generation;
}
