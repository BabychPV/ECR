// Renders mockups.html to PNG files beside it with a browser that is already installed; downloads nothing.
// node render.cjs <node_modules of src/Ecr.Web> <path of chrome or chrome-headless-shell>
const fs = require('fs');
const path = require('path');
const { pathToFileURL } = require('url');
const [modules, executablePath] = process.argv.slice(2);
const { chromium } = require(path.resolve(modules, 'playwright-core'));

// The font of the application, from its own package.
const fontCss = (weight) => {
  const file = path.resolve(modules, `@fontsource/ibm-plex-sans/${weight}.css`);
  return fs.readFileSync(file, 'utf8').replace(/url\((\.[^)]+)\)/g, (_, url) => `url("${pathToFileURL(path.resolve(path.dirname(file), url))}")`);
};

(async () => {
  const browser = await chromium.launch({ executablePath });
  const page = await browser.newPage();
  page.on('pageerror', (error) => { throw error; });
  for (const [width, height] of [[1366, 768], [1600, 900]]) {
    await page.setViewportSize({ width, height });
    for (const screen of ['editor', 'month', 'year', 'compare']) {
      for (const theme of ['light', 'dark']) {
        await page.goto(`${pathToFileURL(path.join(__dirname, 'mockups.html'))}?s=${screen}&theme=${theme}`);
        for (const weight of [400, 500, 600, 700]) {
          await page.addStyleTag({ content: fontCss(weight) });
        }
        await page.evaluate(async () => { document.body.getBoundingClientRect(); await document.fonts.ready; dispatchEvent(new Event('resize')); });
        if (!(await page.evaluate(() => [...document.fonts].some((font) => font.status === 'loaded')))) throw new Error('the font was not loaded');
        const cut = await page.evaluate(() => {
          const main = document.querySelector('main');
          return [main.scrollHeight - main.clientHeight, document.documentElement.scrollWidth - innerWidth];
        });
        console.log(screen, theme, width, 'cut off below / right:', cut.join(' / '));
        await page.screenshot({ path: path.join(__dirname, `${screen}-${theme}-${width}.png`) });
      }
    }
  }
  await browser.close();
})();
