import { defineConfig, searchForWorkspaceRoot, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';
import path from 'node:path';
import { readFileSync } from 'node:fs';
import {
  ForbiddenScaleVars,
  ScaleComponents,
  UnusedMantineComponents,
  declaredVars,
  findPrunedClassesInUse,
  mantineClassesIn,
  pruneCss,
  pruneScaleVars,
} from './src/app/mantineCssPrune';
import { requireInstalledPackages } from './scripts/check-installed-packages.mjs';
import { dropDeepLookup, dropUnusedGridPlugins, RevoGridHelpersModule, RevoGridPluginsModule } from './scripts/drop-unused-grid-plugins.mjs';
import { MantineUseTransitionModule, patchMantineUseTransition } from './scripts/patch-mantine-transition.mjs';

/**
 * Відсікає з `@mantine/core/styles.css` стилі компонентів, яких у збірці
 * немає (`src/app/mantineCssPrune.ts` — чому і як; `D-132`).
 *
 * ⚠ Лише `build`: у `vite dev` і у vitest стилі лишаються повними — там
 * бюджету немає, а зайвий компонент без стилів у розробці був би пасткою.
 *
 * ⛔ Відсікання — у `transform`, ДО збирання, а не правкою готового CSS у
 * `generateBundle`: хеш імені файла рахується від вмісту, і правка після
 * хешування дала б той самий `index-<хеш>.css` із різним вмістом у різних
 * збірках — отруєний кеш у браузері.
 *
 * ⛔ Після збирання — перевірка, що жоден JS-чанк не вживає класу
 * відсіченого компонента. Інакше перший `<Slider>` у коді мовчки малювався б
 * без стилів; так — `npm run build` червоний і каже, який рядок прибрати.
 */
function pruneUnusedMantineCss(): Plugin {
  const stylesDir = path.resolve(__dirname, 'node_modules/@mantine/core/styles');
  const owner = new Map<string, string>();

  for (const component of UnusedMantineComponents) {
    const css = readFileSync(path.join(stylesDir, `${component}.css`), 'utf8');
    for (const cls of mantineClassesIn(css)) owner.set(cls, component);
  }

  const dead = new Set(owner.keys());
  let applied = false;

  // Корінь компонента — перший клас його файла (`.m_77c9d27d` у `Button.css`).
  const scaleOwners = new Set(
    ScaleComponents.map((component) => {
      const first = [...mantineClassesIn(readFileSync(path.join(stylesDir, `${component}.css`), 'utf8'))][0];
      if (first === undefined) throw new Error(`Немає класу в @mantine/core/styles/${component}.css`);
      return first;
    }),
  );
  const scaleVars = new Set([
    ...ForbiddenScaleVars,
    ...declaredVars(readFileSync(path.resolve(__dirname, 'src/shared/theme/controls.css'), 'utf8')),
  ]);

  return {
    name: 'ecr:prune-unused-mantine-css',
    apply: 'build',
    enforce: 'pre',
    transform(code, id) {
      if (!/[\\/]@mantine[\\/]core[\\/]styles\.css(\?.*)?$/.test(id)) return null;

      applied = true;
      return { code: pruneScaleVars(pruneCss(code, dead), scaleOwners, scaleVars), map: null };
    },
    generateBundle(_options, bundle) {
      if (!applied) {
        this.error('`@mantine/core/styles.css` не пройшов через відсікання — перевір шлях імпорту.');
      }

      const code = Object.values(bundle).flatMap((item) =>
        item.type === 'chunk' ? [item.code] : [],
      );
      const inUse = findPrunedClassesInUse(code, dead);
      if (inUse.size === 0) return;

      const components = [...new Set([...inUse].map((cls) => owner.get(cls)))].join(', ');
      this.error(
        `Ужито компонент(и) Mantine, чиї стилі відсічені: ${components}. ` +
          'Прибери їх з `UnusedMantineComponents` у `src/app/mantineCssPrune.ts`.',
      );
    },
  };
}

/**
 * Латає `Transition/use-transition.mjs` Mantine: повторне відкриття діалогу одразу після закриття
 * перемонтовувало його вміст посеред вводу (`scripts/patch-mantine-transition.mjs` — чому і як).
 *
 * ⚠ `postinstall` уже латає `node_modules` (для `vite dev` і vitest); тут — та сама латка ще раз
 * у збірці, щоб продукт був залатаним і після `npm ci --ignore-scripts`. Повторно — без змін.
 */
function patchMantineTransition(): Plugin {
  return {
    name: 'ecr:mantine-transition-reopen',
    apply: 'build',
    enforce: 'pre',
    transform(code, id) {
      if (!MantineUseTransitionModule.test(id.split('?')[0] ?? id)) return null;

      return { code: patchMantineUseTransition(code), map: null };
    },
  };
}

/** RevoGrid without the plugins no grid here turns on (`scripts/drop-unused-grid-plugins.mjs` says which and why). */
function dropRevoGridPlugins(): Plugin {
  let applied = false;
  let lookups = false;
  return {
    name: 'ecr:drop-unused-grid-plugins',
    apply: 'build',
    enforce: 'pre',
    transform(code, id) {
      const file = id.split('?')[0] ?? id;
      if (RevoGridHelpersModule.test(file)) {
        lookups = true;
        return { code: dropDeepLookup(code), map: null };
      }
      if (!RevoGridPluginsModule.test(file)) return null;
      applied = true;
      return { code: dropUnusedGridPlugins(code), map: null };
    },
    generateBundle() {
      if (!applied || !lookups) this.error('The RevoGrid plugin module or its helpers were not met in the build: check the path in scripts/drop-unused-grid-plugins.mjs.');
    },
  };
}

/**
 * Preload lists without what the host chunk has already loaded.
 *
 * Vite writes into every chunk with `import()` a table of ALL files the lazy chunk needs, also those the host itself imports
 * statically. They are in the browser by then (a module runs only after its static imports), so preloading them does nothing,
 * while their hashed names are the part of a chunk gzip cannot compress: 64 of 119 names in the grid chunk, 1.4 KB gzip.
 * CSS stays in the lists as Vite puts it there.
 */
function trimPreloadLists(): {
  readonly plugin: Plugin;
  readonly resolveDependencies: (target: string, deps: string[], context: { hostId: string }) => string[];
} {
  const importsOf = new Map<string, readonly string[]>();
  const closures = new Map<string, ReadonlySet<string>>();
  const closureOf = (host: string): ReadonlySet<string> => {
    const known = closures.get(host);
    if (known !== undefined) return known;
    const seen = new Set<string>();
    const queue = [host];
    for (let file = queue.pop(); file !== undefined; file = queue.pop()) {
      if (seen.has(file)) continue;
      seen.add(file);
      queue.push(...(importsOf.get(file) ?? []));
    }
    closures.set(host, seen);
    return seen;
  };

  return {
    plugin: {
      name: 'ecr:trim-preload-lists',
      apply: 'build',
      enforce: 'pre',
      generateBundle: {
        // Before `vite:build-import-analysis` writes the lists.
        order: 'pre',
        handler(_options, bundle) {
          importsOf.clear();
          closures.clear();
          for (const item of Object.values(bundle)) if (item.type === 'chunk') importsOf.set(item.fileName, item.imports);
        },
      },
    },
    resolveDependencies: (target, deps, { hostId }) => {
      const loaded = closureOf(hostId);
      const rest = deps.filter((dep) => !loaded.has(dep));
      // Only the lazy chunk itself is left: `import()` reads it anyway.
      return rest.length === 1 && rest[0] === target ? [] : rest;
    },
  };
}

const preloadLists = trimPreloadLists();

/*
 * ⛔ Директива паралельного аудиту (2026-09-11, Wave 0 / PR-0.2): кілька
 * ліній роботи піднімають dotnet+vite одночасно, і фіксовані 5173/5080
 * означали б, що друга лінія падає на "порт зайнятий" замість того, щоб
 * просто працювати поруч. Схема: лінія k → API `508k`, Vite `517(2+k)`
 * (лінія 1 → 5081/5173, лінія 2 → 5082/5174, ...). Порт 5080/5173
 * лишається дефолтом — це оркестраторова власна, непараметризована лінія.
 */
const vitePort = Number(process.env.ECR_VITE_PORT ?? 5173);
const apiUrl = process.env.ECR_API_URL ?? 'http://localhost:5080';

// Only for vitest: `vite dev` and `vite build` load this file too.
if (process.env.VITEST) requireInstalledPackages(__dirname);

export default defineConfig({
  /*
   * ⛔ Кеш оптимізованих залежностей — у каталозі проєкту, а не в `node_modules/.vite`.
   * Робочі дерева git ділять `node_modules` через junction; спільний кеш дозволяв
   * одному дереву переоптимізувати залежності під ногами іншого (дубль React —
   * «Invalid hook call» у чужому dev-сервері).
   */
  cacheDir: '.vite-cache',
  plugins: [react(), pruneUnusedMantineCss(), patchMantineTransition(), dropRevoGridPlugins(), preloadLists.plugin],
  resolve: {
    alias: {
      '@': path.resolve(__dirname, './src'),
      // ✎ Бюджет D-132: контейнер тостів — ледачим чанком (`App.tsx`). Пакет експортує лише свій `index`, а його вже
      // статично бере `notifications.show` по всьому застосунку, тож `import('@mantine/notifications')` лишив би
      // контейнер (з `react-transition-group`) у вхідному чанку. Файл компонента — напряму; оновлення Mantine, що
      // його перенесе, зламає збірку голосно, а не мовчки.
      '@ecr/notifications-container': path.resolve(__dirname, 'node_modules/@mantine/notifications/esm/Notifications.mjs'),
    },
  },
  build: {
    /*
     * ⛔ Маніфест потрібен НЕ для розгортання, а для гейту бюджету (`D-132`).
     * Бюджет каже «чанк маршруту ≤ 250 КБ gzip», і щоб порахувати, скільки
     * важить маршрут, треба знати, які чанки тягне його чанк — а це є лише
     * тут. Без маніфесту перевірка вміла б зважити окремі файли і не вміла б
     * відповісти на єдине питання, яке має значення: скільки чекає людина,
     * що відкриває цю адресу.
     */
    manifest: true,
    modulePreload: { resolveDependencies: preloadLists.resolveDependencies },

    /*
     * ⚠ Ціль — ES2022, як і в `tsconfig.json`, а не дефолт Vite `modules`
     * (es2020 / chrome87). Дефолт змушував esbuild переписувати приватні поля
     * класів (`#x`) на `WeakMap`-помічники — переважно в `@tanstack/query-core`,
     * що лежить у вхідному чанку, тобто в КОЖНОМУ маршруті. Замір 2026-10-06:
     * `PipelinePage` 248.2 → 244.3 КБ gzip лише від цього рядка.
     * Підтримувані браузери — актуальні Chrome/Edge (`TESTER-GUIDE.md` §2.5);
     * ES2022 вони мають із версії 94 (2021).
     */
    target: 'es2022',

    /*
     * ⚠ `terser` замість дефолтного esbuild-мініфікатора: той самий вхід,
     * дефолтні (безпечні) налаштування стиску, −6.6 КБ gzip на кожному
     * маршруті (замір 2026-10-06: `PipelinePage` 244.3 → 237.7). Ціна —
     * повільніша `vite build` і dev-залежність `terser` (Vite не постачає її
     * сам). `passes: 2` міряли окремо — +0.1 КБ, тобто нічого, тому дефолт.
     */
    minify: 'terser',
    // Vite asks terser for Safari 10 workarounds by default; the target here is ES2022 (above), which Safari 10 cannot run anyway.
    terserOptions: { safari10: false },

    /*
     * ⚠ Хеш у назвах чанків — 7 символів замість типових 8 (`[hash:7]`; Rollup не дозволяє менше для такої кількості чанків). Назва кожного чанка повторюється у вхідному
     * чанку (таблиця `__vite__mapDeps` передзавантаження — по одному рядку на чанк і CSS) і в `import`-ах усіх, хто
     * його тягне статично, а хеш — найменш стискуваний байт у gzip. Тож це найдешевший спосіб повернути бюджет
     * маршруту (`D-132`), коли нова ліниво завантажена сторінка додає до вхідного чанка свої рядки: 7 символів
     * base64url — це 36 біт, колізії між ~250 чанками неможливі на практиці (Rollup і так розводить однакові назви
     * суфіксом). Кеш-бастінг не змінюється: хеш лишається хешем вмісту.
     */
    rollupOptions: {
      output: {
        entryFileNames: 'assets/[name]-[hash:7].js',
        chunkFileNames: 'assets/[name]-[hash:7].js',
        assetFileNames: 'assets/[name]-[hash:7][extname]',
      },
    },

    /*
     * ⚠ 2026-12-24, Rolldown: one group (`codeSplitting.groups`) for the grid's small shared modules was measured too: the grid chunk
     * 175.5 -> 180.5 KB, the sign-in page's chunk +59 KB, chunks importing each other. Not used.
     *
     * ⛔ `rollupOptions.output.manualChunks` тут НЕМАЄ свідомо (замір 2026-10-24). Окремий чанк
     * `OptionsDropdown-*.js` (ядро Combobox, +0.4…0.5 КБ gzip файлової ціни на ~25 маршрутах із `Select`) —
     * наслідок того, що лінивий `UserAccessEditor` бере `MultiSelect` без `Select`. Склеїти ядро з `Select`
     * ручним чанком пробували двома способами, обидва гірші:
     *   • `manualChunks` → 'Select': Rollup дотягує в ручний чанк УСІ статичні залежності (Popover, Input,
     *     React), вхідний чанк починає імпортувати `Select` — +2…9 КБ на КОЖНОМУ маршруті;
     *   • те саме з `onlyExplicitManualChunks: true`: ручний чанк Rollup рахує окремим статичним входом, і
     *     спільне ядро Mantine виїжджає з вхідного чанка в третій файл (~35 КБ) — +2 КБ на кожному маршруті.
     * `experimentalMinChunkSize` (1/4/20 КБ) — +4…34 КБ на 39–45 маршрутах. Лікується лише графом імпортів.
     *
     * ✎ 2026-10-24 (p43): вилікувано графом імпортів — `UserAccessEditor.tsx` реекспортує `Select`
     * (`SelectChunkAnchor`, коментар там), набори входів ядра Combobox і `Select` збіглися, окремого
     * `OptionsDropdown-*.js` більше немає. Замір: −0.5 КБ gzip на 25 маршрутах із `Select` (напр. `JobsPage`
     * 238.5 → 238.0, `PermitListsPage` 236.4 → 235.8), жоден маршрут не важчий.
     */
  },
  server: {
    port: vitePort,
    // ⚠ Довідка користувача (`features/help/guideContent.ts`) читається з
    // `docs/user/guide` ПОЗА коренем клієнта. Збірці це не заважає, а dev-сервер
    // без явного дозволу віддає на ці файли 403.
    fs: { allow: [searchForWorkspaceRoot(process.cwd()), path.resolve(__dirname, '../../docs/user/guide')] },
    proxy: {
      // Проксі на API, щоб cookie працювала без CORS у розробці
      '/api': { target: apiUrl, changeOrigin: true, secure: false },

      // ⛔ `/health/*` живе ПОЗА `/api/v1` навмисно (`HealthResponse.cs`):
      // інсталятор і зовнішній моніторинг читають його за стабільною,
      // не версійованою адресою. Без цього запису Vite віддає SPA-фолбек
      // (`index.html`) замість JSON — сторінка `Health` показує загальну
      // «запит не вдався» БЕЗ жодного коду, хоча бекенд відповідає 200
      // (виявлено реальним переглядом сторінки під час аудиту).
      '/health': { target: apiUrl, changeOrigin: true, secure: false },
    },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    // ✎ AN-162: `settleDynamicImports` — той самий клас гонки `EnvironmentTeardownError`, що й у a11y.
    setupFiles: ['./src/test/setup.ts', './src/test/settleDynamicImports.ts'],

    // ⚠ Межа тесту вища за межу очікувань `asyncUtilTimeout` (5 с, `src/test/setup.ts`):
    // інакше тест із одним повільним `findBy` упирався б у власну межу раніше.
    testTimeout: 15_000,

    /*
     * ⛔ `vmThreads` замість дефолтного `forks` — зміна ЗАМІРЯНА, не за
     * порадою з документації. Машина: Windows, Node 24.19.0, 156 файлів /
     * 793 тести. Три прогони підряд на кожному варіанті, час — стінний,
     * від запуску `vitest run` до виходу:
     *
     *   forks (було)  : 157 с, 136 с, 130 с — зелено
     *   vmThreads     :  28 с,  27 с,  32 с — зелено
     *
     * Тобто ~4.8×. Джерело виграшу видно у власному звіті vitest: на
     * `forks` «environment 27–31 %», і рядок `jsdom was created 156 times ·
     * 398–456 с сумарно». `vmThreads` не піднімає воркер на файл — він дає
     * файлу власний контекст `node:vm` у вже прогрітому потоці, тож і
     * створення jsdom, і розбір модулів коштують у рази менше
     * (`environment` падає до 11 %).
     *
     * ⛔ Ізоляція НЕ вимкнена, і це навмисно. `isolate: false` міряли
     * окремо, обидва варіанти:
     *   • `isolate: false` на чинному пулі — 825 с і 826 с (у 6 разів
     *     ПОВІЛЬНІШЕ), 50 і 54 впалих файли з 156, плюс 6 і 9
     *     неперехоплених помилок, і набір файлів щоразу інший. Тут уже є
     *     задокументована історія спільного стану (`src/test/setup.ts`),
     *     і вимкнення ізоляції її просто випускає назовні.
     *   • `vmThreads` + `isolate: false` — 25 с, зелено; але це в межах
     *     розкиду `vmThreads` із ізоляцією (27–32 с). Нуль виграшу за
     *     повністю спільний глобальний стан між 156 файлами — не той
     *     обмін, тому НЕ беремо.
     *
     * ⚠ Чого ця зміна НЕ обіцяє:
     *   • ⛔ Це НЕ прискорення CI на 4.8×. Замір зроблено на Windows/Node
     *     24; гейт `client` — ubuntu/Node 22, і там не перевірено нічого.
     *   • ⛔ Це НЕ стосується гейтів `a11y`: у них власний конфіг
     *     (`vitest.a11y.config.ts`), який ця зміна не торкає, а їхня ціна —
     *     `axe`, а не підняття середовища.
     *   • ⚠ `vmThreads` тримає контексти `node:vm`, і vitest прямо
     *     попереджає про витік пам'яті на великих наборах. На 156 файлах
     *     тут витоку не спостерігалося; якщо набір виросте і прогін почне
     *     падати з `heap limit`, лікується `poolOptions.vmThreads.memoryLimit`
     *     або поверненням на `forks` — не «додаванням пам'яті».
     *
     * ⚠ Чим перевірено, що зелене — справді зелене, а не тихо ослаблене:
     *   1. Мутаційна проба на `src/shared/i18n/localized.ts` (зламано так,
     *      щоб функція завжди повертала порожній рядок): `forks` — 7
     *      файлів / 9 тестів впало, `vmThreads` — РІВНО ті самі 7 / 9.
     *      Тобто новий пул ловить злам так само, а не пропускає його.
     *   2. Друга мутація, точкова: `useRouteTransitionFocus.ts` перестав
     *      питати `matchMedia` — під `vmThreads` файл почервонів (4 з 9).
     *   3. `--sequence.shuffle` під `vmThreads` виявив 2 залежності від
     *      порядку — ОБИДВІ відтворюються і на `forks` (`ExpressionEditor.
     *      staleSeedValue`, `ChangePasswordPage.pageHeader`), тобто вони
     *      давні й до пулу не мають стосунку. Новий пул не додав жодної.
     */
    pool: 'vmThreads',

    /*
     * ⛔ Стеля купи воркера `vmThreads`. 2026-10-05, гейт `client`: двічі з
     * чотирьох прогонів `dev/integration` (8c147100, 61118f91) воркер
     * мовчав ~12 хв на `DocumentPage.staleValidation.test.tsx` і падав
     * `Worker exited unexpectedly with exit code 1`, без жодного впалого
     * тесту; файл не винен (1 тест, 0.5 с у всіх зелених прогонах).
     * Контексти `node:vm` не звільняються між файлами, і купа воркера росте
     * лінійно з кількістю файлів на нього. Замір (`--logHeapUsage`, 716
     * файлів): 12 воркерів — пік 1.4 ГБ; `--maxWorkers=3` (як на 4-ядерному
     * ubuntu-latest) — пік 2.8 ГБ при стелі купи ~4 ГБ. Біля стелі V8 не
     * падає одразу, а хвилинами тоне в зборі сміття, тоді вмирає.
     * Воркер, що перевищив межу, перезапускається між файлами.
     */
    vmMemoryLimit: '1GB',

    /*
     * ⛔ 2026-10-12, CI (`CI=true`): гейт `client` двічі на одному SHA RC #506 упав
     * по-різному на тому самому перевантаженому ранері — плаваючий `renderFeedback`
     * (`{ tree: 2, route: 2 }`) і `Worker exited unexpectedly` без жодного впалого
     * тесту. Обидва — про тиск на ранер, а не про код.
     *
     *   • `maxWorkers: 3` — стеля воркерів `vmThreads` на ранері. За замовчуванням їх
     *     `ядра − 1` (3 на 4 vCPU ubuntu-latest), але на ширшому ранері їх стало б
     *     більше, а пам'ять воркера росте з кількістю файлів на нього (див. вище
     *     `vmMemoryLimit`). Явне число робить прогін однаковим на будь-якому ранері.
     *     Локально (без `CI`) — дефолт Vitest, тут нічого не змінено.
     *   • `retry: 2` — лише на CI й лише для ТЕСТУ: повторює впалий тест до двох разів.
     *     ⚠ Воркер, що помер, ним НЕ лікується (це не падіння тесту) — для нього
     *     `maxWorkers` і `vmMemoryLimit`. ⚠ Це не «зелене за будь-яку ціну»: Vitest
     *     позначає тест, що пройшов лише з повтору, як `flaky` у підсумку — такий рядок
     *     у CI-журналі є ЗВІТОМ про плаваючий тест, який лагодиться, а не нормою. Тести
     *     на таймінг/конкурентність і далі проганяються локально 20 разів до пушу
     *     (`CLAUDE.md`). Локально повтору немає: там флейк має бути видно одразу.
     */
    ...(process.env.CI ? { maxWorkers: 3, retry: 2 } : {}),

    /*
     * ⛔ `process.hrtime` НІКОЛИ не підміняється фальшивим таймером.
     *
     * Vitest відміряє власний дедлайн тесту/хука (`TaskDeadline`) через
     * `performance.now()` з `node:perf_hooks`. У Node 18 цей
     * `performance.now()` реалізований поверх `process.hrtime()`
     * (`node:internal/perf/utils`), а `@sinonjs/fake-timers` підміняє
     * `process.hrtime` у складі набору за замовчуванням (з нього виключені
     * лише `nextTick` і `queueMicrotask`). Отже `vi.useFakeTimers()`
     * перехоплював годинник, яким сам раннер міряє, скільки триває тест.
     *
     * Наслідки були рівно два, і обидва читалися як «тест підвисає»:
     *   • `vi.advanceTimersByTime(5000)` просував і фальшивий годинник
     *     раннера — той бачив, що тест «витратив» 5000 мс, і валив його з
     *     `Test timed out in 5000ms`, хоча тест виконався за мілісекунди;
     *   • `vi.useRealTimers()` в `afterEach` повертав `hrtime` до справжнього
     *     часу роботи процесу, і дедлайн хука, заведений ще за фальшивого
     *     (майже нульового) відліку, миттєво вважався простроченим —
     *     `Hook timed out in 10000ms` за 1 секунду роботи файлу.
     *
     * ⚠ Другий наслідок, окрім власного падіння, з'їдав ще й прибирання:
     * коли `afterEach` падає, авто-`cleanup` від Testing Library не
     * відпрацьовує, DOM попереднього тесту лишається змонтованим, і
     * НАСТУПНИЙ тест бачить чужу розмітку. Саме звідси брався
     * `expected <a …>…</a> to be null` у `AppLayout.prefetch.test.tsx` —
     * не помилка прав доступу, а залишок попереднього тесту.
     *
     * ⚠ Що ПЕРЕВІРЕНО заміром, а що виведено. Перевірено на цій машині
     * (Node 18.17.1): `performance.now()` справді йде через
     * `process.hrtime` — стек показує
     * `Performance.now (node:internal/perf/utils:14:22)` прямо над
     * підміненим `hrtime`; і підміна саме `hrtime` — ЄДИНЕ, що ламало ці
     * файли (виключення `Date`, `performance`, `setImmediate`,
     * `requestAnimationFrame`, `requestIdleCallback` по одному не давало
     * нічого, виключення `hrtime` робило зеленим).
     *
     * ⛔ НЕ перевірено заміром: що саме робить Node 22 — його на цій машині
     * не встановлено. Факт лише той, що в CI (Node 22) ці файли зелені;
     * «бо там `performance.now()` уже не спирається на `hrtime`» —
     * найімовірніше пояснення, а не вимірювання. Для виправлення це
     * несуттєво: підміняти `hrtime` не потрібно на ЖОДНІЙ версії.
     *
     * ⚠ Головне: це НЕ «повільна машина». Тест валився від того, скільки
     * фальшивого часу він сам просував, а не від завантаження заліза —
     * підняття таймаутів не допомогло б тут ніколи.
     *
     * ⛔ Правильне місце — саме конфіг, а не окремі файли: жоден рядок коду
     * застосунку не читає `process.hrtime`, тож підміна цього таймера не
     * може дати тестам нічого, крім перехопленого годинника раннера. Вимога
     * «не піднімати таймаути» виконана буквально: жодне число таймауту тут
     * не змінене — прибрано причину, через яку раннер хибно міряв час.
     *
     * ⚠ `queueMicrotask` і `nextTick` перелічені тут НЕ про запас. Vitest
     * виключає їх сам — але РІВНО доти, доки `toFake`/`toNotFake` не задані
     * взагалі; щойно з'являється власний список, дефолт зникає цілком, і
     * `@sinonjs/fake-timers` починає підміняти ще й їх. Підмінений
     * `queueMicrotask` ламає React 19 (його планувальник ставить туди
     * продовження роботи, і `advanceTimersByTimeAsync` крутить їх без
     * кінця): `AppLayout.prefetch.test.tsx` у такому стані не падав, а з'їдав
     * пам'ять до `heap limit Allocation failed` за ~110 с. Тобто список має
     * бути РОЗШИРЕННЯМ дефолту vitest, а не заміною.
     */
    fakeTimers: { toNotFake: ['hrtime', 'queueMicrotask', 'nextTick'] },

    /*
     * ⛔ Перевірка доступності виключена зі звичайного прогону і має власний
     * конфіг (`vitest.a11y.config.ts`). Вона не необов'язкова — вона блокує
     * CI, — але `axe` у jsdom обробляє одну сторінку близько 35 секунд, і
     * додавати сім хвилин до кожного `npm test` під час роботи означало б, що
     * тести перестануть запускати.
     */
    /*
     * ⛔ `e2e/**` теж виключено. Vitest збирає файли за шаблоном
     * `*.spec.ts` і підхоплював специфікації Playwright — той падав із
     * «Playwright Test did not expect test() to be called here», і весь
     * набір ставав червоним.
     *
     * ⚠ Знайдено аудитом, а не прогоном: `npm test` я запускав ДО того, як
     * з'явився каталог `e2e/`, і зелений результат був правдою рівно доти.
     */
    exclude: [
      '**/node_modules/**',
      '**/dist/**',
      'e2e/**',
      'src/**/*.a11y.test.{ts,tsx}',
    ],
  },
});
