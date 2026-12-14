import { useEffect, useMemo, useRef, type JSX } from 'react';
import { Badge, Button, Drawer, Stack } from '@mantine/core';
import { useDisclosure, useMediaQuery } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { Link, Navigate, useLocation, useParams, useSearchParams } from 'react-router-dom';
import { helpHref, helpHrefFor } from '@/app/helpSections';
import { helpImageUrl, loadHelpSections, type HelpSection } from '@/features/help/guideContent';
import { HelpAdminGroups, HelpLanguages, HelpTitles, helpLanguage, isHelpAdmin, type HelpLanguage } from '@/features/help/helpLanguage';
import { HelpMarkdown, type HelpLinkResolver } from '@/features/help/HelpMarkdown';
import { documentTitle, parseMarkdown, withoutHiddenLinks } from '@/features/help/markdown';
import { useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { language, t } from '@/shared/i18n';
import { useCatalog } from '@/shared/i18n/useCatalog';
import '@/features/help/help.css';

/** Ширина, з якої зміст іде в шухляду (`help.css`, та сама межа). */
const NarrowQuery = '(max-width: 62em)';

interface HelpTocProps {
  lang: HelpLanguage;
  sections: readonly HelpSection[];
  titles: ReadonlyMap<string, string>;
  currentId: string | undefined;
  onNavigate?: () => void;
}

/** Зміст: звичайні розділи, під роздільником — група «Для администраторов» (лише адміну). */
function HelpToc({ lang, sections, titles, currentId, onNavigate }: HelpTocProps): JSX.Element {
  const adminGroup = lang === helpLanguage(language()) ? t('help.adminGroup') : HelpAdminGroups[lang];
  const link = (section: HelpSection): JSX.Element => (
    <Link
      key={section.id}
      to={helpHref(lang, { section: section.id })}
      aria-current={section.id === currentId ? 'page' : undefined}
      data-help-section={section.id}
      onClick={onNavigate}
    >
      {titles.get(section.id) ?? section.id}
    </Link>
  );
  const common = sections.filter((section) => !section.adminOnly);
  const admin = sections.filter((section) => section.adminOnly);
  return (
    <Stack gap="xs">
      {common.map(link)}
      {admin.length > 0 && (
        <div role="group" aria-labelledby="ecr-help-admin-group" className="ecr-help-toc-group" data-help-group="admin">
          <div id="ecr-help-admin-group" className="ecr-help-toc-group-title">
            {adminGroup}
          </div>
          <Stack gap="xs">{admin.map(link)}</Stack>
        </div>
      )}
    </Stack>
  );
}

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

  // Мова довідки — мова інтерфейсу людини (меню користувача): зміна мови в меню перемальовує
  // каталог, і сторінка переходить на ту саму тему потрібною мовою.
  // ⚠ Але мова, названа в адресі явно (`/help/ru/index`, `/help/kz/…`), діє, доки мова
  // інтерфейсу не змінилась: раніше будь-яка адреса з мовою ≠ мові інтерфейсу мовчки
  // перенаправлялась на англійську, і ru/kz довідку не можна було відкрити за посиланням
  // (b60: «/help/ru/index показує англійський індекс»).
  useCatalog();
  const uiLanguage = helpLanguage(language());
  const uiRef = useRef(uiLanguage);
  const pinned = useRef<HelpLanguage | undefined>(
    (HelpLanguages as readonly string[]).includes(params.lang ?? '') ? (params.lang as HelpLanguage) : undefined,
  );
  if (uiRef.current !== uiLanguage) {
    uiRef.current = uiLanguage;
    pinned.current = undefined;
  }
  const lang = pinned.current ?? uiLanguage;
  const adminGroup = lang === uiLanguage ? t('help.adminGroup') : HelpAdminGroups[lang];
  const narrow = useMediaQuery(NarrowQuery, false, { getInitialValueInEffect: false }) === true;
  const [tocOpened, toc] = useDisclosure(false);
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

  // Мови немає в каталозі (`/help/fr/…`) або змінилась мова інтерфейсу → та сама тема мовою людини.
  if (params.lang !== lang) {
    return <Navigate replace to={`${helpHref(lang, { section: requested })}${location.hash}`} />;
  }

  const tocProps = { lang, sections: visible, titles, currentId: current?.id };

  return (
    <>
      <PageHeader title={lang === uiLanguage ? t('help.title') : HelpTitles[lang]} />
      <AsyncBoundary<HelpSection[]>
        isPending={sections.isPending}
        error={sections.error}
        data={sections.data}
        skeleton="form"
        onRetry={() => void sections.refetch()}
      >
        {() => (
          <div className="ecr-help" lang={lang === 'kz' ? 'kk' : lang}>
            {narrow ? (
              <>
                <Button variant="default" mb="md" onClick={toc.open} aria-haspopup="dialog">
                  {t('help.contents')}
                </Button>
                <Drawer opened={tocOpened} onClose={toc.close} title={t('help.contents')} size="xs">
                  <nav className="ecr-help-toc ecr-help-toc--drawer" aria-label={t('help.contents')}>
                    <HelpToc {...tocProps} onNavigate={toc.close} />
                  </nav>
                </Drawer>
              </>
            ) : (
              <nav className="ecr-help-toc" aria-label={t('help.contents')}>
                <HelpToc {...tocProps} />
              </nav>
            )}
            <article className="ecr-help-article" data-help-section={current?.id}>
              {current === undefined ? (
                <Navigate replace to={helpHref(lang, { section: 'index' })} />
              ) : (
                <>
                  {current.adminOnly && (
                    <Badge variant="light" mb="sm" data-help-group="admin">
                      {adminGroup}
                    </Badge>
                  )}
                  <HelpMarkdown blocks={blocks} resolve={resolve} />
                </>
              )}
            </article>
          </div>
        )}
      </AsyncBoundary>
    </>
  );
}
