import { useEffect, useMemo, type JSX } from 'react';
import { Group, Stack } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link, Navigate, useLocation, useParams, useSearchParams } from 'react-router-dom';
import { helpHref, helpHrefFor } from '@/app/helpSections';
import { helpImageUrl, loadHelpSections, type HelpSection } from '@/features/help/guideContent';
import { HelpLanguages, helpLanguage, isHelpAdmin, type HelpLanguage } from '@/features/help/helpLanguage';
import { HelpMarkdown, type HelpLinkResolver } from '@/features/help/HelpMarkdown';
import { documentTitle, parseMarkdown, withoutHiddenLinks } from '@/features/help/markdown';
import { useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { t } from '@/shared/i18n';
import '@/features/help/help.css';

/** Назви мов — їхніми ж мовами: перемикач читає той, хто шукає СВОЮ мову. */
const LanguageNames: Record<HelpLanguage, string> = { ru: 'Русский', en: 'English', kz: 'Қазақша' };

/**
 * Сторінка довідки користувача: `/help/<мова>/<розділ>#<якір>`.
 *
 * Зміст ліворуч — назви розділів (перший `#` файла); розділи `a01`–`a08`
 * (`<!-- audience: admin -->`) бачить лише адміністратор (`isHelpAdmin`). Прямий
 * перехід неадміна на такий розділ відкриває зміст. ⛔ Це не захист: довідка не
 * містить даних, приховування робить лише зміст чистим.
 */
export function HelpPage(): JSX.Element {
  const params = useParams();
  const [search] = useSearchParams();
  const location = useLocation();
  const me = useSession().data;
  const admin = isHelpAdmin(me);

  const lang = helpLanguage(params.lang);
  const requested = params.section ?? 'index';

  const sections = useQuery({
    queryKey: ['help-guide', lang],
    queryFn: () => loadHelpSections(lang),
    staleTime: Number.POSITIVE_INFINITY,
  });

  const visible = useMemo(
    () => (sections.data ?? []).filter((section) => admin || !section.adminOnly),
    [sections.data, admin],
  );
  // Назви розділів для змісту — один розбір на завантаження, не на кожен рендер.
  const titles = useMemo(
    () => new Map((sections.data ?? []).map((section) => [section.id, documentTitle(parseMarkdown(section.source)) ?? section.id])),
    [sections.data],
  );
  const current: HelpSection | undefined = visible.find((section) => section.id === requested);

  const resolve: HelpLinkResolver = useMemo(
    () => ({
      internal: (href) => {
        const match = /^(?:\.\/)?([\w-]+)\.md(?:#([\w-]+))?$/u.exec(href);
        if (match?.[1] === undefined) return undefined;
        return helpHref(lang, { section: match[1], ...(match[2] ? { anchor: match[2] } : {}) });
      },
      image: (src) => helpImageUrl(lang, src),
    }),
    [lang],
  );

  const blocks = useMemo(() => {
    if (current === undefined) return [];
    const hidden = (href: string): boolean =>
      (sections.data ?? []).some((section) => section.adminOnly && !admin && href.replace(/#.*$/u, '') === `${section.id}.md`);
    return withoutHiddenLinks(parseMarkdown(current.source), hidden);
  }, [current, sections.data, admin]);

  // Прокрутка до якоря після того, як розділ намальовано (`#s4-13`).
  // ⚠ Знімки над якорем мають висоту лише після завантаження й зсувають його вниз
  // (виміряно: `#s7-2` на 1600 px опинявся посеред екрана). Тому доки вони
  // довантажуються, якір повертається вгору — але лише поки людина сама не гортала.
  useEffect(() => {
    if (blocks.length === 0) return;
    const id = decodeURIComponent(location.hash.replace(/^#/u, ''));
    if (id === '') {
      window.scrollTo({ top: 0 });
      return;
    }
    const target = document.getElementById(id);
    if (target === null) return;
    target.scrollIntoView({ block: 'start' });
    target.focus({ preventScroll: true });

    const images = [...document.querySelectorAll<HTMLImageElement>('.ecr-help-article img')].filter(
      (image) => !image.complete,
    );
    const realign = (): void => target.scrollIntoView({ block: 'start' });
    const stop = (): void => {
      for (const image of images) image.removeEventListener('load', realign);
      for (const name of ['wheel', 'touchstart', 'keydown', 'mousedown'] as const) window.removeEventListener(name, stop);
    };
    for (const image of images) image.addEventListener('load', realign);
    for (const name of ['wheel', 'touchstart', 'keydown', 'mousedown'] as const) window.addEventListener(name, stop, { passive: true });
    return stop;
  }, [blocks, location.hash]);

  // Кнопка в шапці (`HelpButton`) передає лише шлях екрана: розділ — за мапою й правами.
  const from = search.get('from');
  if (from !== null) {
    return <Navigate replace to={helpHrefFor(lang, from, me)} />;
  }

  // Невідома мова в адресі → та сама сторінка потрібною мовою.
  if (params.lang !== lang) {
    return <Navigate replace to={`${helpHref(lang, { section: requested })}${location.hash}`} />;
  }

  return (
    <>
      <PageHeader title={t('help.title')} />
      <Group gap="xs" mb="md" component="nav" aria-label={t('profile.language')}>
        {HelpLanguages.map((code) => (
          <Link
            key={code}
            to={helpHref(code, { section: current?.id ?? 'index' })}
            lang={code === 'kz' ? 'kk' : code}
            aria-current={code === lang ? 'true' : undefined}
            className="ecr-help-lang"
          >
            {LanguageNames[code]}
          </Link>
        ))}
      </Group>
      <AsyncBoundary<HelpSection[]>
        isPending={sections.isPending}
        error={sections.error}
        data={sections.data}
        skeleton="form"
        onRetry={() => void sections.refetch()}
      >
        {() => (
          <div className="ecr-help" lang={lang === 'kz' ? 'kk' : lang}>
            <nav className="ecr-help-toc" aria-label={t('help.title')}>
              <Stack gap="xs">
                {visible.map((section) => {
                  const title = titles.get(section.id) ?? section.id;
                  return (
                    <Link
                      key={section.id}
                      to={helpHref(lang, { section: section.id })}
                      aria-current={section.id === current?.id ? 'page' : undefined}
                      data-help-section={section.id}
                    >
                      {title}
                    </Link>
                  );
                })}
              </Stack>
            </nav>
            <article className="ecr-help-article" data-help-section={current?.id}>
              {current === undefined ? (
                <Navigate replace to={helpHref(lang, { section: 'index' })} />
              ) : (
                <HelpMarkdown blocks={blocks} resolve={resolve} />
              )}
            </article>
          </div>
        )}
      </AsyncBoundary>
    </>
  );
}
