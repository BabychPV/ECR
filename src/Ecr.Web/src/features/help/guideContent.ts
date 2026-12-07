import { isAdminAudience } from './markdown';
import type { HelpLanguage } from './helpLanguage';

/**
 * Вміст довідки користувача — `docs/user/guide/{ru,en,kz}/*.md` і знімки `img/**\/*.webp`.
 *
 * ⚠ Береться прямо з `docs/` при збірці (`import.meta.glob`), а не копією в
 * `public/`: одне джерело правди, яке супроводжують за `docs/user/guide/README.md`.
 * Кожен розділ — окремий лінивий чанк (текст `?raw`), знімки — файли в
 * `dist/assets` з хешем у назві; `tools/build-msi.ps1` кладе `dist` у `wwwroot`,
 * тож довідка потрапляє в інсталяцію без окремого кроку.
 *
 * ⛔ Знімки НЕ eager-рядками base64: 294 файли (~19 МБ) роздули б чанк сторінки.
 * `?url` дає лише адресу; сам файл браузер бере, коли розділ показує знімок.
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

/** Розділи мови в порядку імен файлів (`index` першим, далі `01…09`, `a01…a08`). */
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

/** Усі розділи мови (кожен — свій лінивий чанк, вантажаться паралельно). */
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

/** Адреса знімка за відносним шляхом із Markdown (`img/user/document.webp`). */
export function helpImageUrl(lang: HelpLanguage, src: string): string | undefined {
  return images[`${Prefix}${lang}/${src.replace(/^\.\//u, '')}`];
}
