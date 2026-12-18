const assert = require('node:assert/strict');
const { EventEmitter, once } = require('node:events');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { chromium } = require('playwright');
const webpack = require('webpack');
const createRouteCapture = require('./capture-browser-route.cjs');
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
    const monitorFor = (item) => title(item.title).locator('..').getByRole('button');
    const saves = createRouteCapture('Bookshelf monitor PUT');
    const holdTwoSaves = () => page.route('**/api/v1/book/monitor', saves.capture, { times: 2 });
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
    await monitorOn.and(page.locator(':enabled')).nth(1).waitFor();
    assert.equal(countRequests, monitorCounts, 'a missed PUT response still gets its saved state from the row update');
    assert.deepEqual(bookRowRequests.slice(monitorReads), []);

    const scopedReads = bookRowRequests.length;
    books = books.map((item) => (item.id === second.id ? { ...item, monitored: false } : item));
    await authorUpdated(2);
    await monitorOff.waitFor();
    assert.deepEqual(bookRowRequests.slice(scopedReads), [[2]], 'a normal author update still refreshes its monitoring state');

    // Hold the save before the server changes the book. The new title proves the row GET finished first.
    await holdTwoSaves();
    await monitorOn.click();
    const stopMonitoring = await saves.next();
    assert.equal(stopMonitoring.request().method(), 'PUT');
    assert.ok(await monitorOn.isDisabled());
    const genericSync = { ...replacement, title: 'Shelf same-count collection sync' };
    books = [genericSync, books.find((item) => item.id === second.id)];
    await receive({ action: 'sync' });
    await title(genericSync.title).waitFor();
    await title(replacement.title).waitFor({ state: 'detached' });
    assert.ok(await monitorOn.isDisabled(), 'a row reload must not release an outstanding monitor save');
    assert.ok(await monitorOn.locator('svg[data-icon="spinner"]').isVisible());
    assert.ok(await monitorOff.isEnabled(), 'other books remain usable');
    await stopMonitoring.fallback();
    await monitorOff.nth(1).waitFor();

    const reloadedMonitor = monitorFor(genericSync);
    await reloadedMonitor.click();
    const startMonitoring = await saves.next();
    failNextBatch = true;
    await authorUpdated(1);
    await page.getByRole('button', { name: strings.Retry, exact: true }).click();
    await title(genericSync.title).waitFor();
    assert.ok(await reloadedMonitor.isDisabled(), 'Retry must not release an outstanding monitor save');
    await startMonitoring.fallback();
    await monitorOn.waitFor();
    assert.ok(await monitorOn.isEnabled());
    assert.equal(await monitorOn.locator('svg[data-icon="spinner"]').count(), 0);

    holdNextBatch = true;
    await authorUpdated(1);
    await waitForBatch();
    assert.equal(await title(genericSync.title).count(), 1, 'keep the previous row while refreshing');
    await monitorOn.click();
    await monitorOff.nth(1).waitFor();
    await heldBatch.route.fulfill({ json: heldBatch.rows });
    heldBatch = null;
    await page.waitForFunction(() => window.shelfFixture.state().loadedBookKeys['audiobook-1']);
    assert.equal(await monitorOff.count(), 2, 'a click during refresh wins over the older response');

    holdNextBatch = true;
    await authorUpdated(1);
    await waitForBatch();
    await reloadedMonitor.and(monitorOff).click();
    await monitorOn.click();
    await monitorOff.nth(1).waitFor();
    assert.deepEqual(monitorRequests.slice(-2).map((request) => request.monitored), [true, false]);
    await heldBatch.route.fulfill({ status: 503 });
    heldBatch = null;
    const retry = page.getByRole('button', { name: strings.Retry, exact: true });
    await retry.waitFor();
    assert.equal(await title(genericSync.title).count(), 0);
    assert.equal(await monitorOff.count(), 1, 'only the failed row loses its controls');
    holdNextBatch = true;
    await retry.click();
    await waitForBatch();
    assert.equal(await title(genericSync.title).count(), 0, 'retry cannot restore the failed snapshot');
    await heldBatch.route.fulfill({ json: heldBatch.rows });
    heldBatch = null;
    await title(genericSync.title).waitFor();

    // A moved book can still be visible in its old row while the replacement batch is pending.
    for (const resource of [{ id: additional.id }, { id: additional.id, authorId: 2 }]) {
      books.push(additional);
      await authorUpdated(1);
      await title(additional.title).waitFor();
      books = [genericSync, second, { ...additional, authorId: 2, title: 'Moved book' }];
      holdNextBatch = true;
      holdMixedBatch = true;
      await receive({ action: 'sync' });
      await waitForBatch();
      await authorUpdated(2);
      await title('Moved book').waitFor();
      await receive({ action: 'updated', resource: { id: additional.id, title: 'Edited after move' } });
      assert.equal(await title(additional.title).count(), 1, 'an ID-only update skips the author still refreshing');
      assert.equal(await title('Edited after move').count(), 1);
      books = [genericSync, second];
      await receive({ action: 'deleted', resource });
      assert.equal(await title(additional.title).count() + await title('Edited after move').count(), 0, 'a deletion removes all visible copies');
      await heldBatch.route.fulfill({ json: heldBatch.rows }).catch(() => {});
      heldBatch = null;
      await waitForCount(2, 1);
    }

    // Only the destination author refreshes after this move. Both rows still look current.
    books = [genericSync, additional, second];
    await page.evaluate(() => {
      window.shelfFixture.unmount();
      window.shelfFixture.mount();
    });
    await title(additional.title).waitFor();
    const sourceReplacement = book(407, 1, 'Replacement under the original author');
    books = [genericSync, sourceReplacement, second, { ...additional, authorId: 2, title: 'Moved again' }];
    await authorUpdated(2);
    await title('Moved again').waitFor();
    assert.equal(await title(additional.title).count(), 1);
    const beforeBurst = countRequests;
    const beforeReads = bookRowRequests.length;
    const newBook = book(406, 2, 'Same-count replacement');
    books = [genericSync, sourceReplacement, second, newBook];
    await receive({ action: 'deleted', resource: { id: additional.id, authorId: 2 } });
    assert.equal(await title(additional.title).count() + await title('Moved again').count(), 0);
    await title(sourceReplacement.title).waitFor();
    await title(newBook.title).waitFor();
    assert.equal(countRequests, beforeBurst + 1);
    assert.deepEqual(bookRowRequests.slice(beforeReads).flat().sort(), [1, 2], 'both authors have same-count replacements');

    // Deletions on both sides of the pending ID limit must take effect.
    const beforeLargeBurst = countRequests;
    books = [genericSync, sourceReplacement];
    await page.evaluate(([firstId, lastId]) => {
      window.shelfFixture.removeBook(firstId);
      for (let id = 1000; id < 1600; id++) {
        window.shelfFixture.removeBook(id);
      }
      window.shelfFixture.removeBook(lastId);
    }, [second.id, newBook.id]);
    assert.equal(await title(second.title).count() + await title(newBook.title).count(), 0);
    await waitForCount(2, 0);
    assert.equal(countRequests, beforeLargeBurst + 1);

    // Saving another book in the same row must not release the first book's control.
    const otherMonitor = monitorFor(sourceReplacement);
    await holdTwoSaves();
    await reloadedMonitor.and(monitorOn).click();
    const firstSave = await saves.next();
    await otherMonitor.and(monitorOn).click();
    const otherSave = await saves.next();
    assert.deepEqual([firstSave, otherSave].map((route) => route.request().postDataJSON().bookIds), [[genericSync.id], [sourceReplacement.id]]);
    assert.ok(await reloadedMonitor.isDisabled());
    assert.ok(await otherMonitor.isDisabled());

    await otherSave.fallback();
    await otherMonitor.and(monitorOff).waitFor();
    assert.ok(await otherMonitor.isEnabled());
    assert.ok(await reloadedMonitor.isDisabled(), 'finishing one save must keep the other book in the same row disabled');
    assert.ok(await reloadedMonitor.locator('svg[data-icon="spinner"]').isVisible());
    await firstSave.fallback();
    await reloadedMonitor.and(monitorOff).waitFor();
    assert.ok(await reloadedMonitor.isEnabled());
    assert.equal(await reloadedMonitor.locator('svg[data-icon="spinner"]').count(), 0);
    assert.deepEqual(errors, []);
    console.log('Bookshelf live checks passed for activity during initial load, mixed batches, adding the first book, deleting the last, selection, scoped deletes, format isolation, moves, retries and same-count refreshes. ' +
      'Editing a book did not re-sort authors. Rows stayed visible during reload and a monitor click survived the older response. Two quick monitor clicks caused no row reads. ' +
      'Deleting a moved book hid both copies. A burst of deletions removed books on both sides of the pending ID limit. Two saves in one row finished independently in reverse order.');
  } finally {
    await browser?.close();
    fs.rmSync(output, { recursive: true, force: true });
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
