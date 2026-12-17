const assert = require('node:assert/strict');
const { EventEmitter, once } = require('node:events');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { chromium } = require('playwright');
const webpack = require('webpack');
const createWebpackConfig = require('./webpack.config');
const darkTheme = require('../src/Styles/Themes/dark');

async function main() {
  const output = fs.mkdtempSync(path.join(os.tmpdir(), 'chaptarr-bookshelf-live-'));
  let browser = null;
  try {
    const config = createWebpackConfig({ production: true });
    config.entry = { fixture: path.join(__dirname, 'bookshelf-live-fixture.js') };
    config.output = { ...config.output, path: output, filename: 'fixture.js' };
    config.optimization = { minimize: false };
    config.plugins = config.plugins.filter((plugin) => ['DefinePlugin', 'MiniCssExtractPlugin'].includes(plugin.constructor.name));
    for (const rule of config.module.rules) {
      if (Array.isArray(rule.use)) {
        rule.use = rule.use.filter((loader) => !String(typeof loader === 'string' ? loader : loader.loader).includes('css-modules-typescript-loader'));
      }
    }
    const compiler = webpack(config);
    await new Promise((resolve, reject) => compiler.run((error, stats) => {
      compiler.close(() => {});
      if (error || stats.hasErrors()) {
        reject(error || new Error(stats.toString({ all: false, errors: true })));
      } else {
        resolve();
      }
    }));
    const css = fs.readdirSync(path.join(output, 'Content')).find((name) => name.endsWith('.css'));
    const strings = JSON.parse(fs.readFileSync(path.resolve(__dirname, '../../src/NzbDrone.Core/Localization/Core/en.json')));
    const variables = Object.entries(darkTheme).map(([key, value]) => `--${key}:${value}`).join(';');
    browser = await chromium.launch();
    const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
    const errors = [];
    page.on('pageerror', (error) => errors.push(error.message));
    const book = (id, authorId, title, mediaType = 'audiobook') => ({ id, authorId, title, mediaType, monitored: true });
    const first = book(101, 1, 'Shelf original');
    const second = book(202, 2, 'Shelf addition');
    const ebook = book(303, 1, 'Shelf ebook', 'ebook');
    let books = [first, ebook];
    let countRequests = 0;
    let countDelay = 0;
    let holdNextBatch = false;
    let holdMixedBatch = false;
    let failNextBatch = false;
    let failMonitorResponseId = null;
    let heldBatch = null;
    const bookRowRequests = [];
    const monitorRequests = [];
    const heldRequests = new EventEmitter();
    await page.route('**/*', (route) => {
      const url = new URL(route.request().url());
      const format = url.searchParams.get('mediaType');
      const scoped = books.filter((item) => item.mediaType === format);
      switch (url.pathname) {
        case '/':
          return route.fulfill({ contentType: 'text/html', body: `<!doctype html><link rel="stylesheet" href="/style.css"><style>:root{${variables}}html,body,#root{height:100%;margin:0}#root{display:flex;flex-direction:column}</style><div id="root"></div><div id="portal-root"></div><script>window.Chaptarr={urlBase:"",apiRoot:"/api/v1",apiKey:"fixture",isProduction:true,instanceName:"Fixture"}</script><script src="/fixture.js"></script>` });
        case '/fixture.js':
          return route.fulfill({ path: path.join(output, 'fixture.js'), contentType: 'text/javascript' });
        case '/style.css':
          return route.fulfill({ path: path.join(output, 'Content', css), contentType: 'text/css' });
        case '/api/v1/localization':
          return route.fulfill({ json: { Strings: strings } });
        case '/api/v1/book/shelf/authors': {
          countRequests++;
          const counts = new Map();
          scoped.forEach(({ authorId }) => counts.set(authorId, (counts.get(authorId) || 0) + 1));
          const body = { json: [...counts].map(([authorId, bookCount]) => ({ authorId, bookCount })) };
          if (countDelay) {
            return new Promise((resolve) => setTimeout(resolve, countDelay))
              .then(() => route.fulfill(body).catch(() => {}));
          }
          return route.fulfill(body);
        }
        case '/api/v1/book/shelf': {
          const authorIds = url.searchParams.getAll('authorIds').map(Number);
          bookRowRequests.push(authorIds);
          if (failNextBatch) {
            failNextBatch = false;
            return route.fulfill({ status: 503 });
          }
          const rows = scoped.filter((item) => authorIds.includes(item.authorId));
          if (holdNextBatch && (!holdMixedBatch || (authorIds.includes(1) && authorIds.includes(2)))) {
            holdNextBatch = false;
            holdMixedBatch = false;
            heldBatch = { route, rows };
            heldRequests.emit('batch');
            return;
          }
          return route.fulfill({ json: rows });
        }
        case '/api/v1/book/monitor': {
          assert.equal(route.request().method(), 'PUT');
          const request = route.request().postDataJSON();
          monitorRequests.push(request);
          books = books.map((item) => (request.bookIds.includes(item.id) ? { ...item, monitored: request.monitored } : item));
          if (request.bookIds.includes(failMonitorResponseId)) {
            return route.fulfill({ status: 503 });
          }
          return route.fulfill({ status: 202, json: books.filter((item) => request.bookIds.includes(item.id)) });
        }
        default:
          return route.fulfill({ status: 404 });
      }
    });
    const receive = (body) => page.evaluate((message) => window.shelfFixture.receive(message), body);
    const authorUpdated = (id, refreshBookLists) => page.evaluate(
      (message) => window.shelfFixture.receiveAuthor(message),
      { action: 'updated', resource: { id }, refreshBookLists }
    );
    const title = (value) => page.getByText(value, { exact: true });
    const selection = (count) => title(strings.CountAuthorsSelected.replace('{selectedCount}', String(count)));
    const waitForCount = (id, expected) => page.waitForFunction(
      ({ authorId, count }) => (window.shelfFixture.state().authorBookCounts[authorId] || 0) === count,
      { authorId: id, count: expected });
    const waitForBatch = async() => {
      if (!heldBatch) {
        await once(heldRequests, 'batch', { signal: AbortSignal.timeout(5000) });
      }
      assert.ok(heldBatch, 'the original HTTP response must be held');
    };

    await page.goto('http://shelf-live.test/');
    await page.evaluate(() => window.shelfFixture.start([1, 2].map((id) => ({
      id, authorName: `Shelf author ${id}`, sortName: `shelf author ${id}`, titleSlug: `shelf-author-${id}`, status: 'continuing'
    }))));
    await title(first.title).waitFor();
    const renamed = { ...first, title: 'Shelf ordinary edit' };
    const sortCalls = () => page.evaluate(() => window.shelfFixture.sortCalls());
    const initialSortCalls = await sortCalls();
    assert.ok(initialSortCalls > 0, 'the initial author list was sorted');
    await receive({ action: 'updated', resource: renamed });
    await title(renamed.title).waitFor();
    assert.equal(await sortCalls(), initialSortCalls, 'editing a book must not re-sort authors');
    await page.evaluate(() => window.shelfFixture.receiveAuthor({
      action: 'updated', resource: { id: 1, sortName: 'updated author' }, refreshBookLists: false
    }));
    assert.ok(await sortCalls() > initialSortCalls, 'changing the author sort name still triggers sorting');
    await page.waitForTimeout(300);
    assert.equal(countRequests, 1, 'editing a loaded book does not fetch counts');

    const selected = page.locator('input[name="1"]');
    await selected.locator('..').click();
    await selection(1).waitFor();
    books = [ebook];
    await receive({ action: 'deleted', resource: first });
    await title('Shelf author 1').waitFor({ state: 'detached' });
    await selection(0).waitFor();

    books = [second, ebook];
    await authorUpdated(2);
    await title(second.title).waitFor();
    await waitForCount(2, 1);

    holdNextBatch = true;
    await page.evaluate(() => {
      window.shelfFixture.unmount();
      window.shelfFixture.mount();
    });
    await waitForBatch();
    const editedSecond = { ...second, title: 'Shelf edit during request' };
    books = [editedSecond, ebook];
    await receive({ action: 'updated', resource: editedSecond });
    await heldBatch.route.fulfill({ json: heldBatch.rows });
    heldBatch = null;
    await title(editedSecond.title).waitFor();

    holdNextBatch = true;
    await receive({ action: 'sync' });
    await waitForBatch();
    books = [ebook];
    await page.evaluate((id) => window.shelfFixture.removeBook(id), second.id);
    await waitForCount(2, 0);
    await heldBatch.route.fulfill({ json: heldBatch.rows }).catch(() => {});
    heldBatch = null;
    await title('Shelf author 2').waitFor({ state: 'detached' });
    await page.evaluate(() => window.shelfFixture.switchFormat('ebook'));
    await title(ebook.title).waitFor();

    const moved = { ...ebook, authorId: 2 };
    books = [moved];
    failNextBatch = true;
    await receive({ action: 'updated', resource: moved });
    await receive({ action: 'sync' });
    await title('Shelf author 1').waitFor({ state: 'detached' });
    await waitForCount(2, 1);
    await page.getByRole('button', { name: strings.Retry, exact: true }).click();
    await title(moved.title).waitFor();

    books = [first, second];
    countDelay = 900;
    await page.evaluate(() => window.shelfFixture.switchFormat('audiobook'));
    const updateStream = page.evaluate(async() => {
      for (let i = 0; i < 12; i++) {
        await new Promise((resolve) => setTimeout(resolve, 300));
        window.shelfFixture.receiveAuthor({ action: 'updated', resource: { id: 2 } });
      }
    });
    await Promise.all([title(first.title).waitFor({ timeout: 2600 }), updateStream]);
    countDelay = 0;

    holdNextBatch = true;
    holdMixedBatch = true;
    await page.evaluate(() => {
      window.shelfFixture.unmount();
      window.shelfFixture.mount();
    });
    await waitForBatch();
    assert.deepEqual(heldBatch.rows.map(({ id }) => id).sort(), [first.id, second.id]);
    const refreshedFirst = { ...first, title: 'Shelf updated author with a mixed batch outstanding' };
    books = [refreshedFirst, second];
    await authorUpdated(1);
    await title(refreshedFirst.title).waitFor();
    await heldBatch.route.fulfill({ json: heldBatch.rows });
    heldBatch = null;
    await title(second.title).waitFor();
    await title(refreshedFirst.title).waitFor();
    assert.equal(await title(first.title).count(), 0);

    const replacement = book(404, 1, 'Shelf replacement with unchanged count');
    books = [replacement, second];
    const replacementReads = bookRowRequests.length;
    await receive({ action: 'deleted', resource: { id: first.id } });
    await title(replacement.title).waitFor();
    await title(refreshedFirst.title).waitFor({ state: 'detached' });
    await title(second.title).waitFor();
    assert.deepEqual(bookRowRequests.slice(replacementReads), [[1]], 'same-count replacement reloads only its group');

    const additional = book(405, 1, 'Shelf additional title to delete');
    books = [replacement, additional, second];
    await authorUpdated(1);
    await title(additional.title).waitFor();
    await waitForCount(1, 2);

    const deleteReads = bookRowRequests.length;
    books = [replacement, second];
    await receive({ action: 'deleted', resource: additional });
    await title(additional.title).waitFor({ state: 'detached' });
    await waitForCount(1, 1);
    await title(replacement.title).waitFor();
    await title(second.title).waitFor();
    assert.deepEqual(bookRowRequests.slice(deleteReads), [], 'a straightforward delete keeps both already-correct groups');

    const monitorOn = page.getByTitle('Monitored - Click to stop monitoring', { exact: true });
    const monitorOff = page.getByTitle('Not monitored - Click to monitor', { exact: true });
    const monitorCounts = countRequests;
    const monitorReads = bookRowRequests.length;
    assert.equal(await monitorOn.count(), 2);
    await monitorOn.evaluateAll((buttons) => buttons.forEach((button) => button.click()));
    await monitorOff.nth(1).waitFor();
    assert.deepEqual(monitorRequests.map(({ bookIds }) => bookIds[0]).sort(), [second.id, replacement.id]);
    assert.ok(monitorRequests.every(({ bookIds, monitored }) => bookIds.length === 1 && monitored === false));
    for (const item of books) {
      await receive({ action: 'updated', resource: item });
    }
    await authorUpdated(1, false);
    await authorUpdated(2, false);
    await page.waitForTimeout(450);
    assert.equal(await monitorOff.count(), 2, 'both PUT responses keep their monitoring state');
    assert.equal(countRequests, monitorCounts, 'monitoring does not change Shelf counts');
    assert.deepEqual(bookRowRequests.slice(monitorReads), [], 'two quick monitor updates reload no Shelf rows');

    failMonitorResponseId = second.id;
    const failedResponse = page.waitForResponse((response) => response.url().endsWith('/book/monitor') && response.status() === 503);
    await monitorOff.evaluateAll((buttons) => buttons.forEach((button) => button.click()));
    await failedResponse;
    for (const item of books) {
      await receive({ action: 'updated', resource: item });
    }
    await monitorOn.nth(1).waitFor();
    assert.equal(countRequests, monitorCounts, 'a missed PUT response still gets its saved state from the row update');
    assert.deepEqual(bookRowRequests.slice(monitorReads), []);

    const scopedReads = bookRowRequests.length;
    books = books.map((item) => (item.id === second.id ? { ...item, monitored: false } : item));
    await authorUpdated(2);
    await monitorOff.waitFor();
    assert.deepEqual(bookRowRequests.slice(scopedReads), [[2]], 'a normal author update still refreshes its monitoring state');

    const genericSync = { ...replacement, title: 'Shelf same-count collection sync' };
    books = [genericSync, books.find((item) => item.id === second.id)];
    await receive({ action: 'sync' });
    await title(genericSync.title).waitFor();
    await title(replacement.title).waitFor({ state: 'detached' });
    assert.deepEqual(errors, []);
    console.log('Shelf live checks passed: scoped activity during first paint, mixed batch ownership, edits, first add, last delete and selection, scoped deletes, format isolation, identity move, batch retry, two monitor clicks without row reads, and same-count refreshes.');
  } finally {
    await browser?.close();
    fs.rmSync(output, { recursive: true, force: true });
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
