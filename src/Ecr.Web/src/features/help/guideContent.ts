import { isAdminAudience } from './markdown';
import type { HelpLanguage } from './helpLanguage';

/**
 * User help content — `docs/user/guide/{ru,en,kz}/*.md` and the screenshots `img/**\/*.webp`.
 *
 * ⚠ Taken straight from `docs/` at build time (`import.meta.glob`), not as a copy in
 * `public/`: one source of truth, maintained per `docs/user/guide/README.md`.
 * Each section is a separate lazy chunk (`?raw` text), screenshots — files in
 * `dist/assets` with a hash in the name; `tools/build-msi.ps1` puts `dist` into `wwwroot`,
 * so the help gets into the installation without a separate step.
 *
 * ⛔ Screenshots are NOT eager base64 strings: 294 files (~19 MB) would bloat the page chunk.
 * `?url` gives only the address; the browser fetches the file itself when a section shows the screenshot.
 */
const sources = import.meta.glob<string>('../../../../../docs/user/guide/*/*.md', {
  query: '?raw',
  import: 'default',
});

const images = import.meta.glob<string>('../../../../../docs/user/guide/*/img/**/*.webp', {
  query: '?url',
  import: 'default',
  eager: true,
});

const Prefix = '../../../../../docs/user/guide/';

function keyOf(path: string): { lang: string; rest: string } | undefined {
  if (!path.startsWith(Prefix)) return undefined;
  const rest = path.slice(Prefix.length);
  const slash = rest.indexOf('/');
  return slash < 0 ? undefined : { lang: rest.slice(0, slash), rest: rest.slice(slash + 1) };
}

/** Sections of a language in file-name order (`index` first, then `01…09`, `a01…a08`). */
export function helpSectionIds(lang: HelpLanguage): string[] {
  return Object.keys(sources)
    .map(keyOf)
    .filter((key): key is { lang: string; rest: string } => key?.lang === lang)
    .map((key) => key.rest.replace(/\.md$/u, ''))
    .sort((a, b) => (a === 'index' ? -1 : b === 'index' ? 1 : a.localeCompare(b, 'en')));
}

export interface HelpSection {
  id: string;
  source: string;
  adminOnly: boolean;
}

/** All sections of a language (each its own lazy chunk, loaded in parallel). */
export async function loadHelpSections(lang: HelpLanguage): Promise<HelpSection[]> {
  const ids = helpSectionIds(lang);
  return Promise.all(
    ids.map(async (id) => {
      const load = sources[`${Prefix}${lang}/${id}.md`];
      const source = load === undefined ? '' : await load();
      return { id, source, adminOnly: isAdminAudience(source) };
    }),
  );
}

/** A screenshot URL by the relative path from Markdown (`img/user/document.webp`). */
export function helpImageUrl(lang: HelpLanguage, src: string): string | undefined {
  return images[`${Prefix}${lang}/${src.replace(/^\.\//u, '')}`];
}
