/* Uses the repo-pinned Playwright; no backend or library data is used. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const webpack = require('webpack');
const createRouteCapture = require('./capture-browser-route.cjs');
const darkTheme = require('../src/Styles/Themes/dark');
const lightTheme = require('../src/Styles/Themes/light');

const { chromium } = require('playwright');

const root = path.resolve(__dirname, '../..');
const strings = JSON.parse(fs.readFileSync(path.join(root, 'src/NzbDrone.Core/Localization/Core/en.json')));
// Prove More uses localization, rather than an English literal.
strings.More = 'Autres actions';
const pagingOnly = process.argv.includes('--book-paging');
const output = fs.mkdtempSync(path.join(os.tmpdir(), 'chaptarr-toolbar-'));
const config = require('./webpack.config')({ production: true });

config.entry = { fixture: path.join(__dirname, 'mobile-toolbar-fixture.js') };
config.output = { ...config.output, path: output, filename: 'fixture.js' };
config.optimization = { minimize: false };
config.plugins = config.plugins.filter((p) => ['DefinePlugin', 'MiniCssExtractPlugin'].includes(p.constructor.name));
// Fixture builds must not generate source declarations or overwrite application output.
for (const rule of config.module.rules) {
  if (Array.isArray(rule.use)) {
    rule.use = rule.use.filter((loader) => !String(typeof loader === 'string' ? loader : loader.loader).includes('css-modules-typescript-loader'));
  }
}

async function assertCalendarThemeSwitch(page) {
  await page.evaluate(() => window.renderCalendarEventFixture());
  const author = page.getByRole('link', { name: 'Calendar Author' });
  const colors = async(theme) => {
    // Wait for ApplyTheme's effect independently of the calendar variables under test.
    await page.waitForFunction((value) => document.documentElement.style.getPropertyValue('--linkColor') === value, theme.linkColor);
    return author.evaluate((link) => ({
      name: getComputedStyle(link.parentElement).color,
      link: getComputedStyle(link).color
    }));
  };
  assert.equal((await colors(darkTheme)).name, 'rgb(255, 255, 255)');
  await page.evaluate(() => window.setCalendarTheme('light'));
  const light = await colors(lightTheme);
  // The link colors the name. Its container colors the ellipsis when the name is truncated.
  assert.equal(light.name, 'rgb(36, 36, 36)', 'Calendar author container after switching from dark to light');
  const linkColor = await page.evaluate((value) => {
    const probe = document.createElement('span');
    probe.style.color = value;
    return probe.style.color;
  }, lightTheme.linkColor);
  assert.equal(light.link, linkColor, 'The author link keeps the normal light theme link color');
}

async function assertSearchWarnings(page, theme, width) {
  assert.deepEqual(await page.evaluate(() => window.searchConfirmationRules()), {
    threshold: 5, five: false, six: true, unsupportedMedia: false
  });
  for (const surface of ['books', 'missing', 'cutoff', 'calendar']) {
    const selectionModes = surface === 'calendar' ? [false] : [true, false];
    for (const selected of selectionModes) {
      for (const count of [5, 6]) {
        await page.evaluate(([name, size, selection, media]) => window.renderSearchWarningFixture(name, size, selection, media), [surface, count, selected, theme === 'dark' ? 'audiobook' : 'ebook']);
        await page.getByRole('button', { name: 'Run search action', exact: true }).click();
        const expected = Array.from({ length: count }, (_, index) => index + 1);
        const description = `${surface}, ${count} books, selected=${selected}, ${theme}, ${width}px`;
        if (count === 5) {
          assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), [expected], `${description}: five searches run immediately`);
          assert.equal(await page.getByText('This will perform 5 book searches. Continue?', { exact: true }).count(), 0);
        } else {
          await page.getByText('This will perform 6 book searches. Continue?', { exact: true }).waitFor();
          assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), [], `${description}: nothing runs before confirmation`);
          await page.getByRole('button', { name: strings.Cancel, exact: true }).click();
          assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), [], `${description}: cancel runs nothing`);
          await page.getByRole('button', { name: 'Run search action', exact: true }).click();
          await page.getByText('This will perform 6 book searches. Continue?', { exact: true }).waitFor();
          await page.getByRole('button', { name: strings.Search, exact: true }).click();
          assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), [expected], `${description}: confirm runs exactly the shown selection once`);
          if (surface === 'books') {
            assert.equal(await page.evaluate(() => window.searchWarningRequests[0].monitoredOnly), !selected);
          }
        }
      }
    }
  }
  await page.evaluate(() => window.renderSearchWarningFixture('books', 6, false, 'audiobook', true, true));
  await page.getByRole('button', { name: 'Run search action', exact: true }).click();
  await page.getByText('This will perform 6 book searches. Continue?', { exact: true }).waitFor();
  assert.deepEqual(await page.evaluate(() => window.searchIdRequests.map((request) => request.extraParams)), [{ searchEligibleOnly: true }]);
  assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), []);
  await page.getByRole('button', { name: strings.Search, exact: true }).click();
  assert.deepEqual(await page.evaluate(() => window.searchWarningRequests), [{ ids: [1, 2, 3, 4, 5, 6], monitoredOnly: true }]);
  assert.deepEqual(await page.evaluate(() => window.verifyStaleBookSelection()), { selected: [], isSelectingAll: false });
  for (const surface of ['missing', 'cutoff']) {
    let countRequests = 0;
    await page.route(`**/api/v1/wanted/${surface}?*`, (route) => {
      const query = new URL(route.request().url()).searchParams;
      assert.equal(query.get('monitored'), 'true');
      assert.equal(query.get('mediaType'), 'ebook');
      countRequests++;
      return route.fulfill({ json: { totalRecords: 6, records: [] } });
    });
    await page.evaluate((name) => window.renderSearchWarningFixture(name, 6, false, 'ebook', false), surface);
    await page.getByRole('button', { name: 'Run search action', exact: true }).click();
    await page.getByText('This will perform 6 book searches. Continue?', { exact: true }).waitFor();
    assert.equal(countRequests, 1);
    assert.deepEqual(await page.evaluate(() => window.searchWarningCalls), []);
    await page.getByRole('button', { name: strings.Cancel, exact: true }).click();
    await page.unroute(`**/api/v1/wanted/${surface}?*`);
  }
  console.log(`Search warnings passed: ${theme} ${width}px; five/six boundary, selected count, cancel and single execution.`);
}

async function assertBookStoreFetchesFilingKeys(page) {
  const includes = [];
  await page.route('**/api/v1/book?*', (route) => {
    includes.push(new URL(route.request().url()).searchParams.get('include'));
    return route.fulfill({ json: [] });
  });
  // Author and library refetches replace the books store, whose title sorts read the server's filing key.
  for (const query of [{ authorId: 7, mediaType: 'ebook' }, { mediaType: 'audiobook' }]) {
    await Promise.all([
      page.waitForResponse('**/api/v1/book?*'),
      page.evaluate((params) => {
        window.fetchStoreBooks(params);
      }, query)
    ]);
  }
  await page.unroute('**/api/v1/book?*');
  assert.deepEqual(includes, ['index', 'index'], 'Every books-store fetch asks for the filing keys its title sorts use');
}

async function assertBookOverviewOptions(page) {
  await page.evaluate(() => window.renderBookOverviewOptionsFixture());
  const checkbox = page.locator('input[name=showMonitored]');
  await checkbox.waitFor({ state: 'attached' });
  for (const expected of [false, true]) {
    await checkbox.focus();
    await page.keyboard.press('Space');
    assert.deepEqual(await page.evaluate(() => window.getOverviewShowMonitored()), { book: expected, author: true },
      'Book Overview options change the Books overview, not the Author Index');
    assert.equal(await checkbox.isChecked(), expected, 'Book Overview options show the Books overview values');
  }
}

async function assertPagedBookViews(page) {
  assert.deepEqual(await page.evaluate(() => window.getBookIndexTieOrder()), [[[40, 20, 30, 15, 10, 5], [20, 30, 15, 10, 40, 5]], [[20, 30, 40, 15, 5, 10], [20, 30, 40, 15, 5, 10]]],
    'Custom filters use title A-Z then ID for equal selected sort values in either direction');
  assert.deepEqual(await page.evaluate(() => window.verifyPagedShiftSelection()), {
    contiguous: [50, 60], acrossGap: [20, 30, 40, 50, 60], afterMembershipChange: [10, 20, 60], requests: [{ ordered: true }, undefined, { ordered: true }]
  });
  const requests = [];
  let failPage = true;
  let heldPage = null;
  const waiting = new Promise((resolve) => {
    heldPage = resolve;
  });
  await page.route('**/api/v1/book**', (route) => {
    const url = new URL(route.request().url());
    const json = (data) => route.fulfill({ json: data });
    if (url.pathname.endsWith('/overview')) {
      return json({ overview: 'Paging overview' });
    }
    requests.push({ pathname: url.pathname, params: Object.fromEntries(url.searchParams.entries()) });
    if (url.pathname.endsWith('/buckets')) {
      return json({ totalCount: 801, buckets: { A: 200, B: 200, C: 200, D: 200, Z: 1 }, cumulativeIndexes: { A: 0, B: 200, C: 400, D: 600, Z: 800 },
        footerStatistics: { totalBooks: 801, monitoredBooks: 100, fileCount: 0, totalFileSize: 0, authorCount: 1 } });
    }
    if (url.pathname.endsWith('/paged')) {
      if (url.searchParams.get('sortKey') === 'added') {
        heldPage(route);
        return;
      }
      if (failPage) {
        failPage = false;
        return route.fulfill({ status: 503, body: 'fixture' });
      }
      const offset = Number(url.searchParams.get('offset'));
      return json({ totalCount: 801, records: Array.from({ length: Math.min(200, 801 - offset) }, (_, i) => ({
        id: offset + i + 1, authorId: 71, title: `Paging Row ${offset + i + 1}`, titleSlug: `paging-row-${offset + i + 1}`, mediaType: url.searchParams.get('mediaType'),
        audiobookMonitored: true, ebookMonitored: false, anyEditionOk: true, hasFiles: false,
        images: [], tags: [], genres: [], ratings: { value: 0, votes: 0 }, statistics: { bookFileCount: 0, sizeOnDisk: 0 }
      })) });
    }
    return route.fulfill({ status: 400, body: 'Unexpected book endpoint' });
  });
  for (const view of ['table', 'overview', 'posters']) {
    requests.length = 0;
    await page.evaluate((nextView) => window.renderPagedBooks(nextView), view);
    if (view === 'table') {
      await page.getByRole('button', { name: strings.Retry }).click();
    }
    await page.getByText('Paging Row 1', { exact: true }).first().waitFor();
    if (view === 'table') {
      await page.getByText('Paging Author', { exact: true }).first().waitFor();
      await page.getByText('Paging Profile', { exact: true }).first().waitFor();
      const narratorSearch = page.locator('button:has(svg[data-icon="microphone"])').first();
      await narratorSearch.waitFor();
      assert(await narratorSearch.isEnabled());
    }
    await page.getByText('801', { exact: true }).first().waitFor();
    await page.getByRole('button', { name: 'Z', exact: true }).click();
    await page.getByText('Paging Row 801', { exact: true }).first().waitFor();
    const cache = await page.evaluate(() => window.getPagedCache());
    assert(!cache.pages.includes('0') && !cache.ids.includes('1'), `${view} evicted the first page after the jump`);
    assert(requests.some(({ params }) => params.offset === '800'), `${view} loaded the deep page`);
    assert(requests.some(({ pathname }) => pathname.endsWith('/paged')));
    assert(requests.some(({ pathname }) => pathname.endsWith('/buckets')));
    assert(requests.every(({ pathname, params }) => pathname !== '/api/v1/book' && params.library === 'true' && !('include' in params)));
  }
  assert.deepEqual(await page.evaluate(() => window.getDescendingAuthorFilingOrder()), [2, 3, 4, 1]);
  await page.evaluate(() => window.renderPagedBooks('table', 'ebook'));
  await page.getByText('Paging Row 1', { exact: true }).first().waitFor();
  assert.equal(await page.locator('[class*=NarratorCell-searchIcon]').count(), 0);
  assert.equal(await page.getByText(strings.Narrator, { exact: true }).count(), 0);
  // Ebooks have no narrator column, so a saved narrator sort pages them by title.
  for (const [sortKey, expected] of [['releaseDate', 'releaseDate'], ['narrator', 'title']]) {
    const [request] = await Promise.all([
      page.waitForRequest((candidate) => candidate.url().includes('/book/paged?')),
      page.evaluate((key) => window.changePagedSort(key), sortKey)
    ]);
    assert.equal(new URL(request.url()).searchParams.get('sortKey'), expected, `ebook ${sortKey} sort pages by ${expected}`);
  }
  await page.evaluate(() => window.changePagedSort('title'));
  await page.evaluate(() => window.renderPagedBooks('table', 'audiobook'));
  await page.getByText('Paging Row 1', { exact: true }).first().waitFor();

  // Hold a real XHR open during A -> B -> A. The obsolete request must physically abort.
  await page.evaluate(() => {
    const open = XMLHttpRequest.prototype.open;
    XMLHttpRequest.prototype.open = function(method, url, ...rest) {
      if (url.includes('/book/paged?') && new URL(url, location.href).searchParams.get('sortKey') === 'added') {
        this.addEventListener('abort', () => {
          window.pagedSortAborted = true;
        });
      }
      return open.call(this, method, url, ...rest);
    };
    window.changePagedSort('added');
  });
  const held = await waiting;
  await page.evaluate(() => window.changePagedSort('title'));
  await page.waitForFunction(() => window.pagedSortAborted);
  await held.fulfill({ json: { totalCount: 1, records: [{ id: 99001, title: 'Obsolete response' }] } }).catch(() => {});
  await page.waitForFunction(() => window.getPagedCache().ids.length > 0);
  assert(!(await page.evaluate(() => window.getPagedCache())).ids.includes('99001'));
  const readsBeforeAuthorUpdate = requests.length;
  await page.evaluate(() => window.bookIndexLive.updateAuthor(false));
  await page.waitForTimeout(650);
  assert.equal(requests.length, readsBeforeAuthorUpdate, 'A marked author update must not refresh paged Books');
  // Give the grid its normal page height so the middle letters are visible.
  const layout = await page.addStyleTag({ content: '#root{height:100vh;display:flex;flex-direction:column}' });
  const letters = createRouteCapture('Books alphabet');
  const letter = (name) => page.getByRole('button', { name, exact: true });
  const firstRow = page.getByText('Paging Row 1', { exact: true });
  const refreshed = {
    totalCount: 801,
    buckets: { A: 200, B: 400, C: 100, D: 100, Y: 1 },
    cumulativeIndexes: { A: 0, B: 200, C: 600, D: 700, Y: 800 }
  };
  await page.route('**/api/v1/book/buckets?*', (route) => letters.capture(route));
  await firstRow.waitFor();
  await letter('C').waitFor({ timeout: 5000 });
  const width = await page.locator('.ReactVirtualized__Grid').evaluate((grid) => grid.offsetWidth);
  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  await letter('B').click();
  const pending = await letters.next();
  assert.equal(await letter('Z').count(), 1, 'keep the alphabet during refresh');
  assert.equal(await page.locator('.ReactVirtualized__Grid').evaluate((grid) => grid.offsetWidth), width);
  assert.equal(await firstRow.count(), 1, 'the debounce window must not use old positions');
  // Another edit lands before this request finishes. Only the next response can place C.
  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  await letter('C').click();
  await pending.fulfill({ json: {
    ...refreshed,
    buckets: { A: 200, B: 200, C: 300, D: 100, Z: 1 },
    cumulativeIndexes: { A: 0, B: 200, C: 400, D: 700, Z: 800 }
  } });
  const latest = await letters.next();
  assert.equal(await firstRow.count(), 1, 'an older response must not consume the jump');
  await latest.fulfill({ json: refreshed });
  await letter('Y').waitFor();
  assert.equal(await letter('Z').count(), 0);
  await page.getByText('Paging Row 601', { exact: true }).waitFor();

  await letter('A').click();
  await firstRow.waitFor();
  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  const removed = await letters.next();
  await letter('Y').click();
  await removed.fulfill({ json: {
    totalCount: 800,
    buckets: { A: 200, B: 400, C: 100, D: 100 },
    cumulativeIndexes: { A: 0, B: 200, C: 600, D: 700 }
  } });
  await letter('A').waitFor({ state: 'detached' });
  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  await (await letters.next()).fulfill({ json: refreshed });
  await letter('Y').waitFor();
  assert.equal(await firstRow.count(), 1, 'a removed letter must not jump when it returns');

  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  const failed = await letters.next();
  await letter('C').click();
  await failed.fulfill({ status: 503 });
  await letter(strings.Retry).waitFor();
  assert.equal(await letter('Y').count(), 0);
  await letter(strings.Retry).click();
  await (await letters.next()).fulfill({ json: {
    totalCount: 801,
    buckets: { A: 200, B: 400, C: 100, D: 100, Z: 1 },
    cumulativeIndexes: { A: 0, B: 200, C: 600, D: 700, Z: 800 }
  } });
  await letter('Z').waitFor();
  assert.equal(await firstRow.count(), 1, 'retry discards the failed jump');
  await page.evaluate(() => window.bookIndexLive.updateAuthor());
  const obsolete = await letters.next();
  await letter('C').click();
  await page.evaluate(() => window.changePagedSort('releaseDate'));
  await (await letters.next()).fulfill({ json: refreshed });
  await obsolete.fulfill({ json: refreshed }).catch(() => {});
  await firstRow.waitFor();
  await page.evaluate(() => window.changePagedSort('title'));
  await (await letters.next()).fulfill({ json: refreshed });
  await letter('Y').waitFor();
  assert.equal(await firstRow.count(), 1, 'switching sort discards a queued jump');
  await layout.evaluate((element) => element.remove());
  await page.unroute('**/api/v1/book/buckets?*');
  await page.unroute('**/api/v1/book**');
}

async function assertCustomBooksLiveUpdates(page) {
  const makeBook = (id, title) => ({
    id, title, titleSlug: `custom-row-${id}`, filingTitle: `2${title.toLowerCase()}`, authorId: 71,
    mediaType: 'audiobook', audiobookMonitored: true, ebookMonitored: false, images: [], tags: [], genres: [],
    ratings: { value: 0, votes: 0 }, statistics: { bookFileCount: 1, sizeOnDisk: 0 }
  });
  const edited = makeBook(1, 'Custom first row');
  const removed = makeBook(2, 'Custom second row');
  const arrived = makeBook(3, 'Custom new row');
  const refreshed = { ...edited, filingTitle: '2a new filing key' };
  let reads = 0;
  let holdRead = false;
  let olderRead = null;
  await page.route('**/api/v1/book**', (route) => {
    const { pathname } = new URL(route.request().url());
    const method = route.request().method();
    if (pathname === '/api/v1/book' && method === 'GET') {
      reads++;
      if (holdRead) {
        holdRead = false;
        olderRead = route;
        return;
      }
      return route.fulfill({ json: [edited, removed] });
    }
    if (pathname === `/api/v1/book/${edited.id}` && method === 'PUT') {
      assert.equal(route.request().postDataJSON().audiobookMonitored, false);
      return route.fulfill({ json: { id: edited.id, audiobookMonitored: false } });
    }
    if (pathname === `/api/v1/book/${removed.id}` && method === 'DELETE') {
      return route.fulfill({ status: 204 });
    }
    return route.fulfill({ status: 400, body: 'Unexpected book endpoint' });
  });

  await page.evaluate(() => window.renderPagedBooks('table', 'audiobook', 17));
  await page.waitForFunction(() => window.bookIndexLive.books().isPopulated);
  await page.evaluate(() => window.bookIndexLive.updateAuthor(false));
  await page.waitForTimeout(650);
  assert.equal(reads, 1, 'A marked author update must not download the custom-filter list again');

  holdRead = true;
  await Promise.all([
    page.waitForRequest('**/api/v1/book?*'),
    page.evaluate(() => window.bookIndexLive.updateAuthor())
  ]);
  await page.evaluate(() => {
    window.bookIndexLive.unmonitor(1);
    window.bookIndexLive.delete(2);
  });
  await page.waitForFunction(() => {
    const { items, isFetching } = window.bookIndexLive.books();
    return isFetching && items.length === 1 && items[0].audiobookMonitored === false;
  });
  const stillDeleted = await page.evaluate((book) => {
    window.bookIndexLive.updateBook(book);
    return window.bookIndexLive.books().items.every(({ id }) => id !== book.id);
  }, removed);
  assert(stillDeleted, 'A late update must not re-add a deleted book while the list is loading');
  assert(olderRead, 'The ordinary author update must start a full-list read');
  assert.equal(new URL(olderRead.request().url()).searchParams.has('preserveLiveChanges'), false, 'Keep the live-change option out of the API query');
  await olderRead.fulfill({ json: [refreshed, removed, arrived] });
  await page.waitForFunction(() => !window.bookIndexLive.books().isFetching);

  const rows = await page.evaluate(() => window.bookIndexLive.books().items);
  assert.deepEqual(rows.map(({ id }) => id), [edited.id, arrived.id], 'Accept the full-list response and keep the deleted book out');
  assert.equal(rows[0].audiobookMonitored, false, 'An older full-list response must preserve the completed save');
  assert.equal(rows[0].filingTitle, refreshed.filingTitle, 'Apply the patch over the response without dropping its filing metadata');
  assert.equal(reads, 2, 'Applying local changes to the response does not require another download');
  await page.unroute('**/api/v1/book**');
}

async function assertFooterPopulation(page, theme, width, mode) {
  await page.evaluate((footerMode) => window.renderLibraryFooterFixture(footerMode), mode);
  const booksData = page.getByText('Books', { exact: true }).locator('xpath=..');
  const filesData = page.getByText('Files', { exact: true }).locator('xpath=..');
  await booksData.waitFor();
  const expectedBookCount = '2';
  const renderedBookCount = (await booksData.innerText()).trim().split(/\s+/).pop();
  const renderedFileCount = (await filesData.innerText()).trim().split(/\s+/).pop();
  assert.equal(renderedBookCount, expectedBookCount, `${theme} ${width}px: ${mode} footer uses Library book population`);
  assert.equal(renderedFileCount, '1', `${theme} ${width}px: ${mode} footer uses Library file population`);

  const footerLayout = await page.evaluate(() => window.getBookFooterLayout());
  const expectedLegend = [
    strings.BookFilesAvailable,
    strings.MissingBookMonitored,
    strings.UnreleasedOrUnknownBookMonitored,
    strings.BookNoFilesUnmonitored
  ];
  assert.equal(footerLayout.position, 'fixed', `${theme} ${width}px: browse footer remains pinned`);
  assert(footerLayout.isSticky, `${theme} ${width}px: Books footer uses the existing sticky mode`);
  assert.deepEqual(footerLayout.legendItems.map((item) => item.text), expectedLegend, `${theme} ${width}px: sticky Books legend uses localized book states`);
  assert.deepEqual(footerLayout.legendItems.map((item) => item.color), [
    footerLayout.colors.available,
    footerLayout.colors.missing,
    footerLayout.colors.future,
    footerLayout.colors.unmonitored
  ], `${theme} ${width}px: legend swatches match progress bar theme colors`);
  assert(footerLayout.legendItems.every((item) => item.withinLegend), `${theme} ${width}px: legend labels fit their grid cells`);
  assert(footerLayout.legendWithinFooter, `${theme} ${width}px: legend remains inside the pinned footer`);
  assert(footerLayout.statisticsWithinFooter, `${theme} ${width}px: statistics remain inside the pinned footer`);
  assert(footerLayout.legendDoesNotOverlapStatistics, `${theme} ${width}px: legend does not overlap footer statistics`);
  assert(footerLayout.footer.left >= 0 && footerLayout.footer.right <= width, `${theme} ${width}px: footer is not clipped horizontally`);
  assert(footerLayout.footer.top >= 0 && footerLayout.footer.bottom <= footerLayout.viewportHeight, `${theme} ${width}px: footer is not clipped vertically`);
  assert(footerLayout.documentWidth <= footerLayout.viewportWidth, `${theme} ${width}px: footer does not create horizontal page overflow`);
  assert.equal(footerLayout.pinnedHeight, Math.ceil(footerLayout.footer.height), `${theme} ${width}px: pinned spacing tracks footer height`);
  assert(footerLayout.contentPaddingBottom >= footerLayout.pinnedHeight, `${theme} ${width}px: list bottom padding reserves pinned footer space`);

  if (theme === 'dark' && width === 1440 && mode === 'client') {
    const desktopPinnedHeight = footerLayout.pinnedHeight;
    await page.setViewportSize({ width: 390, height: 800 });
    await page.waitForFunction(() => {
      return window.isBookFooterPinnedHeightCurrent();
    });
    const resizedLayout = await page.evaluate(() => window.getBookFooterLayout());
    assert.equal(resizedLayout.position, 'fixed', 'dark 390px resize: footer remains pinned after viewport resize');
    assert(resizedLayout.legendWithinFooter && resizedLayout.statisticsWithinFooter, 'dark 390px resize: legend and statistics remain within the footer');
    assert(resizedLayout.legendDoesNotOverlapStatistics, 'dark 390px resize: legend does not overlap statistics');
    assert(resizedLayout.footer.left >= 0 && resizedLayout.footer.right <= 390, 'dark 390px resize: footer is not clipped horizontally');
    assert(resizedLayout.footer.top >= 0 && resizedLayout.footer.bottom <= resizedLayout.viewportHeight, 'dark 390px resize: footer is not clipped vertically');
    assert(resizedLayout.documentWidth <= resizedLayout.viewportWidth, 'dark 390px resize: footer does not create horizontal page overflow');
    assert.equal(resizedLayout.pinnedHeight, Math.ceil(resizedLayout.footer.height), 'dark 390px resize: pinned spacing tracks the resized footer');
    assert(resizedLayout.contentPaddingBottom >= resizedLayout.pinnedHeight, 'dark 390px resize: list padding reserves resized footer space');
    assert.notEqual(resizedLayout.pinnedHeight, desktopPinnedHeight, 'dark 390px resize: responsive wrapping updates pinned height');
    await page.setViewportSize({ width: 1440, height: 800 });
    await page.waitForFunction(() => {
      return window.isBookFooterPinnedHeightCurrent();
    });
  }

  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
    fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-${mode}-library-footer.png`) });
  }
}

async function assertBookColumnsAndDialogToggles(page, theme, width) {
  await page.evaluate(() => window.renderInitialScanFixture());
  await page.getByText(strings.InitialSetupWaitingForScan.replace('{folder}', '/ebooks/Frank Herbert')).waitFor();
  assert.equal(await page.evaluate(() => window.initialScanCommand), null, 'opening the status never starts a scan');
  await page.getByRole('button', { name: strings.RescanNow }).click();
  assert.deepEqual(await page.evaluate(() => window.initialScanCommand), {
    name: 'RescanFolders', authorIds: [42], folders: ['/ebooks/Frank Herbert'], filter: 'matched'
  });
  await page.evaluate(() => window.renderInitialScanFixture('scanning'));
  assert(await page.getByRole('button').isDisabled());
  await page.evaluate(() => window.renderInitialScanFixture('complete'));
  assert.equal(await page.getByRole('button', { name: strings.RescanNow }).count(), 0);
  await page.evaluate(() => window.renderCastLabelFixture());
  const names = await page.locator('[data-cast-case] [class*=NarratorCell-narratorTextPlain]').allTextContents();
  assert.deepEqual(names, ['Inés del Castillo', 'Varios narradores', 'Full Cast', 'Dietmar Wunder']);
  assert.deepEqual(await page.evaluate(() => window.narratorDiscoveryNames), [
    ['Inés del Castillo'], ['Varios narradores'], ['Full Cast'], ['Dietmar Wunder', 'Martin May'], []
  ]);
  const iconOffsets = await page.locator('[data-cast-case]').evaluateAll((rows) => rows.map((row) => {
    const icon = row.querySelector('[class*=NarratorCell-searchIcon]');
    return Math.abs(row.getBoundingClientRect().right - icon.getBoundingClientRect().right);
  }));
  assert(iconOffsets.every((offset) => offset < 1), 'narrator search remains at the right edge for short, multiple and empty names');
  await page.evaluate(() => window.renderBookColumnFixture());
  const narrator = page.locator('[class*=NarratorCell-narratorTextPlain]').first();
  await narrator.waitFor();
  const text = await narrator.evaluate((node) => ({
    width: node.clientWidth, content: node.scrollWidth,
    overflow: getComputedStyle(node).textOverflow, title: node.title
  }));
  assert(text.width > 0 && text.width < text.content, 'long narrator text is bounded');
  assert.equal(text.overflow, 'ellipsis', 'long narrator uses the existing ellipsis');
  assert.equal(text.title, 'A very long narrator name '.repeat(25), 'full credit is retained in the tooltip');
  for (const name of ['narrator', 'position', 'rating']) {
    const cell = page.locator(`td[class*=BookRow-${name}]`);
    await cell.scrollIntoViewIfNeeded();
    const box = await cell.boundingBox();
    assert(box && box.width > 0 && box.x >= -1 && box.x + box.width <= width + 1,
      `${theme} ${width}px: ${name} stays available through the table scroller`);
  }
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'table must not widen the page');
  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-book-columns.png`) });
  }
  await page.evaluate(() => window.renderDialogToggleFixture());
  const toggle = page.getByRole('group');
  await toggle.waitFor();
  for (const button of await toggle.getByRole('button').all()) {
    const box = await button.boundingBox();
    assert(box && box.x >= 0 && box.x + box.width <= width && box.height >= 35, 'dialog segments fit and retain touch targets');
  }
  await toggle.getByRole('button', { name: 'eBooks' }).click();
  assert.equal(await toggle.getByRole('button', { name: 'eBooks' }).getAttribute('aria-pressed'), 'true');
  const checkbox = page.locator('input[name=fixtureMonitor]');
  await checkbox.focus();
  await page.keyboard.press('Space');
  assert.equal(await checkbox.isChecked(), true, 'dialog checkbox works with the keyboard');
  const visual = await checkbox.locator('..').locator('[class*=CheckInput-input]').boundingBox();
  assert(visual && Math.abs(visual.width - visual.height) < 1 && visual.width >= 20, 'dialog checkbox stays square');
  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-dialog-toggles.png`) });
  }
}

async function assertRealPageToolbars(page, theme, width) {
  for (const pageName of ['books', 'missing']) {
    await page.evaluate((name) => window.renderPageToolbarFixture(name), pageName);
    await page.getByText('Filter', { exact: true }).waitFor();
    // Let ResizeObserver finish measuring both toolbar sections before checking visibility.
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const controls = page.locator('[class*=PageToolbar-actions]').first();
    const clipped = await controls.evaluate((container) => [...container.querySelectorAll('button,a')].flatMap((node) => {
      const r = node.getBoundingClientRect();
      if (!r.width || !r.height) {
        return [];
      }
      for (let parent = node.parentElement; parent; parent = parent.parentElement) {
        const p = parent.getBoundingClientRect();
        if (['hidden', 'auto', 'scroll'].includes(getComputedStyle(parent).overflowX) && (r.left < p.left - 1 || r.right > p.right + 1)) {
          return [{ text: node.textContent.trim(), width: r.width, available: p.width }];
        }
      }
      return r.left < -1 || r.right > innerWidth + 1 ? [{ text: node.textContent.trim(), offscreen: true }] : [];
    }));
    assert.deepEqual(clipped, [], `${theme} ${width}px: ${pageName} toolbar controls must not be clipped`);
    for (const name of pageName === 'books' ? ['View', 'Sort', 'Filter'] : ['Filter']) {
      const button = page.getByText(name, { exact: true });
      await button.click();
      const option = { View: strings.Posters, Sort: strings.Title, Filter: await page.evaluate(() => window.getLibraryFilterLabel()) }[name];
      await page.getByRole('button', { name: option, exact: true }).click();
      assert.equal((await page.evaluate(() => window.toolbarCalls)).at(-1).name, name.toLowerCase());
    }
    await page.getByTitle(strings.Options, { exact: true }).click();
    await page.getByText(strings.TableOptions, { exact: true }).waitFor();
    await page.keyboard.press('Escape');
    if (pageName === 'missing') {
      const right = controls.locator('[class*=PageToolbarSection-sectionContainer]').last();
      assert.equal(await right.getByText(strings.More, { exact: true }).count(), 0, 'two-control section retains its real menu/modal');
    }
  }
}

async function assertToolbarAndPageNeighbors(page, theme, width) {
  await assertRealPageToolbars(page, theme, width);
  const libraryLabel = await page.evaluate(() => window.getLibraryFilterLabel());
  await page.evaluate(() => window.renderToolbarFixture());
  await page.getByText('Filter', { exact: true }).waitFor();
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const actions = page.locator('[class*=PageToolbar-actions]').first();
  const toolbarBounds = await actions.evaluate((element) => ({
    width: element.clientWidth,
    content: element.scrollWidth,
    overflow: getComputedStyle(element).overflowX
  }));
  assert(toolbarBounds.content <= toolbarBounds.width + 1, `${theme} ${width}px: toolbar fits without a swipe row: ${JSON.stringify(toolbarBounds)}`);
  assert.notEqual(toolbarBounds.overflow, 'auto', 'actions use the existing More menu instead of horizontal scrolling');
  if (width <= 390) {
    await page.getByText(strings.More, { exact: true }).click();
    await page.getByText('Author Editor', { exact: true }).waitFor();
    await page.getByText('Author Editor', { exact: true }).click();
  }
  if (theme === 'dark' && width === 320) {
    const data = await page.evaluate(() => window.getLibraryFilterAssertions());
    assert.deepEqual(data.menuKeys, ['all', 'library'], 'Library follows All in the Books filter list');
    assert.deepEqual(data.footerIds, [1, 2, 5], 'client footer population includes each row’s own monitoring flag and own files');
    assert.deepEqual(data.bookIndexIds, [1, 2], 'the client index uses only the active audiobook Library population, even after an ebook update');
    assert.deepEqual(data.libraryIds.unscoped, [1, 2, 5], 'unscoped Books Library ignores monitoring flags from a different row media type');
    assert.deepEqual(data.libraryIds.audiobook, [1, 2], 'audiobook Library uses audiobook monitoring and always includes files');
    assert.deepEqual(data.libraryIds.ebook, [5], 'ebook Library uses its own monitoring flag');
    for (const [mediaType, query] of [['audiobook', data.audiobookQuery], ['ebook', data.ebookQuery]]) {
      assert.equal(query.clientSide, false, `${mediaType} Library posters use the server query path`);
      assert.equal(query.key, `title_ascending_library_${mediaType}`);
      assert.equal(query.params.library, true, `${mediaType} buckets, pages, IDs, and footer request Library`);
      assert.equal(query.params.mediaType, mediaType, 'the selected media enum remains on the request');
    }
  }
  // Focusing must reveal the actual control, not merely keep the document width fixed.
  const filter = page.getByText('Filter', { exact: true }).locator('xpath=ancestor::*[self::button or self::a][1]');
  await filter.focus();
  const visible = await filter.evaluate((element) => {
    const r = element.getBoundingClientRect();
    for (let parent = element.parentElement; parent; parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      const p = parent.getBoundingClientRect();
      if (['hidden', 'auto', 'scroll'].includes(style.overflowX) && (r.left < p.left - 1 || r.right > p.right + 1)) {
        return false;
      }
    }
    return r.left >= 0 && r.right <= innerWidth;
  });
  assert(visible, `${theme} ${width}px: Filter is clipped after focus`);
  if (width === 900) {
    await filter.focus();
    await page.keyboard.press('Enter');
  } else {
    await filter.click();
  }
  const libraryOption = page.getByText(libraryLabel, { exact: true });
  await libraryOption.waitFor();
  assert.equal(await libraryOption.locator('xpath=ancestor::button[1]').getAttribute('title'), 'Monitored books and books with files', `${theme} ${width}px: Library tooltip uses the approved explanation`);
  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS && [390, 900].includes(width)) {
    fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-library-filter.png`) });
  }
  if ([390, 900].includes(width)) {
    await libraryOption.click();
    assert.equal(await page.evaluate(() => window.libraryFilterSelection), 'library', `${theme} ${width}px: selecting Library dispatches the existing filter selection`);
  } else {
    await page.mouse.click(5, 300);
  }
  await page.getByTitle('Options', { exact: true }).click();
  await page.getByText('Columns', { exact: true }).waitFor();
  await page.keyboard.press('Escape');
  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS && [390, 900, 1025].includes(width)) {
    fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}.png`) });
  }
  if (width === 900) {
    await page.locator('button[aria-pressed]').filter({ hasText: 'eBooks' }).click();
    await page.setViewportSize({ width: 1440, height: 800 });
    await page.setViewportSize({ width: 900, height: 800 });
    assert.equal(await page.locator('[aria-pressed=true]').textContent(), '📖eBooks');
    await filter.click();
    await page.getByText(libraryLabel, { exact: true }).waitFor();
  }
  if (theme === 'dark' && width === 390) {
    await page.evaluate(() => window.renderPersistedLibraryMenu(true));
    await page.getByText('Filter', { exact: true }).click();
    await page.getByText(libraryLabel, { exact: true }).click();
    assert.equal(await page.locator('#persisted-filter-key').textContent(), 'library', 'real app store selects the Library filter');
    await page.getByRole('button', { name: 'Switch media type' }).click();
    assert.equal(await page.locator('#persisted-media-type').textContent(), 'ebook', 'real app store switches media type');
    assert.equal(await page.locator('#persisted-filter-key').textContent(), 'library', 'media switch preserves the selected Library filter');
    await page.evaluate(() => window.remountPersistedLibraryMenu());
    assert.equal(await page.locator('#persisted-filter-key').textContent(), 'library', 'same-store menu remount preserves the Library filter');
    assert.equal(await page.locator('#persisted-media-type').textContent(), 'ebook', 'same-store menu remount preserves selected media');
    await page.reload();
    await page.evaluate(() => window.renderPersistedLibraryMenu(false));
    assert.equal(await page.locator('#persisted-filter-key').textContent(), 'library', 'redux-localstorage restores Library after browser reload');
    assert.equal(await page.locator('#persisted-media-type').textContent(), 'ebook', 'media choice survives browser reload');
    const restoredEbookQuery = await page.evaluate(() => window.getPersistedLibraryQuery());
    assert.equal(restoredEbookQuery.key, 'title_ascending_library_ebook', 'restored ebook selection builds the Library query');
    assert.equal(restoredEbookQuery.params.library, true, 'restored ebook query sends library=true');
    assert.equal(restoredEbookQuery.params.mediaType, 'ebook', 'restored Library query keeps the ebook media type');
    await page.getByRole('button', { name: 'Switch media type' }).click();
    assert.equal(await page.locator('#persisted-media-type').textContent(), 'audiobook', 'real app store switches back to audiobook');
    assert.equal(await page.locator('#persisted-filter-key').textContent(), 'library', 'second media switch preserves the Library filter');
    const restoredAudiobookQuery = await page.evaluate(() => window.getPersistedLibraryQuery());
    assert.equal(restoredAudiobookQuery.key, 'title_ascending_library_audiobook', 'audiobook media switch keeps the Library query');
    assert.equal(restoredAudiobookQuery.params.library, true, 'audiobook Library query sends library=true');
  }
  if ([390, 1440].includes(width)) {
    await page.evaluate(() => window.renderBookRowDateFixture());
    const bookRows = await page.evaluate(() => window.getBookRowDateAssertions());
    assert.deepEqual(bookRows.map((item) => item.text), [
      strings.NotAvailable,
      strings.Missing,
      strings.NotAvailable,
      'MP3',
      strings.NotAvailable,
      strings.NotMonitored,
      '',
      ''
    ], 'real Author Details BookRow uses the shared date rule and keeps file status precedence');
    assert.deepEqual(bookRows.slice(0, 3).map((item) => item.title), [
      strings.NotAvailable,
      strings.BookAvailableButMissing,
      strings.NotAvailable
    ], 'real BookRow uses Readarr Not Available wording for undated and future dates and Missing for past dates');
    assert.match(bookRows[3].title, /^MP3 - /, 'real BookRow keeps the file quality label ahead of date status');
    assert.equal(bookRows[4].title, strings.NotAvailable, 'absent date uses the existing Not Available tooltip');
    assert.equal(bookRows[5].title, strings.NotMonitored, 'unmonitored status takes precedence over date fallback');
    assert.equal(bookRows[6].title, strings.BookIsDownloading, 'grabbed status takes precedence over monitoring and date fallback');
    assert.equal(bookRows[7].progress, '50', 'queue progress takes precedence over grabbed, monitoring and date fallback');
    const statusSort = await page.evaluate(() => window.getBookStatusSortAssertions());
    assert.deepEqual(statusSort, {
      unknownMonitored: 2,
      pastMonitored: 3,
      futureMonitored: 2,
      futureFileUnmonitored: 4
    }, 'real bookActions status sort uses the shared date rule and keeps file-bearing rows ahead');
    if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
      fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
      await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-author-bookrow-date-status.png`) });
    }
  }
  if ([390, 1440].includes(width)) {
    await page.evaluate(() => window.renderLibraryFooterFixture('client'));
    const themeColors = await page.evaluate(() => window.getBookFooterLayout().colors);
    await page.evaluate(() => window.renderBookProgressFixture());
    const progress = await page.evaluate(() => window.getBookProgressAssertions());
    const expectedCounts = [
      '1 / 1 (Files: 1)',
      '0 / 1 (Files: 0)',
      '0 / 1 (Files: 0)',
      '0 / 1 (Files: 0)',
      '0 / 1 (Files: 0)'
    ];
    assert.deepEqual(progress.map((item) => item.count), expectedCounts, `${theme} ${width}px: each book uses 1/1 or 0/1 progress text`);
    assert.deepEqual(progress.map((item) => item.color), [
      themeColors.available,
      themeColors.missing,
      themeColors.future,
      themeColors.future,
      themeColors.unmonitored
    ], `${theme} ${width}px: progress bars match the green, red, blue, and yellow legend colors`);
    assert(progress.every((item) => item.ariaValue === '100'), `${theme} ${width}px: status bars retain full-width meter semantics`);
    if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
      fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
      await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-book-progress.png`) });
    }
    await assertFooterPopulation(page, theme, width, 'client');
    await assertFooterPopulation(page, theme, width, 'infinite');
  }
  await page.evaluate(() => window.renderHeaderFixture());
  const bookmark = page.locator('[class*=AuthorDetailsHeader-toggleMonitoredContainer] svg').first();
  await bookmark.waitFor();
  const clippedIcons = await page.evaluate(() => [...document.querySelectorAll('svg')].filter((icon) => {
    const r = icon.getBoundingClientRect();
    if (!r.width || r.left < 0 || r.right > innerWidth) {
      return false;
    }
    for (let parent = icon.parentElement; parent; parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      const p = parent.getBoundingClientRect();
      if (['hidden', 'auto', 'scroll'].includes(style.overflowY) && (r.top < p.top - 0.5 || r.bottom > p.bottom + 0.5)) {
        return true;
      }
    }
    return false;
  }).map((icon) => icon.getAttribute('data-icon')));
  assert.deepEqual(clippedIcons, [], `${theme} ${width}px: header icons clipped vertically`);
  const spellings = page.getByLabel(strings.AlternateSpellings, { exact: true });
  const spellingsHitTarget = await spellings.evaluate((element) => {
    const r = element.getBoundingClientRect();
    const hit = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
    return element.contains(hit);
  });
  assert(spellingsHitTarget, `${theme} ${width}px: author navigation covers the alternate-spellings icon`);
  await spellings.hover();
  await page.getByText('An alternate provider spelling', { exact: true }).waitFor();
  await page.keyboard.press('Escape');
  await page.mouse.move(0, 400);
  await spellings.focus();
  await page.getByText('An alternate provider spelling', { exact: true }).waitFor();
  await page.keyboard.press('Escape');
  await page.getByTitle('Author list', { exact: true }).click();
  assert.equal(await page.evaluate(() => window.authorNavigationPressed), true, `${theme} ${width}px: navigation stays clickable`);
  if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
    await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, `${theme}-${width}-author-header.png`) });
  }

  if ([320, 390].includes(width)) {
    await page.addInitScript(() => Object.defineProperty(navigator, 'userAgent', {
      value: 'Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 Chrome/130.0.0.0 Mobile Safari/537.36'
    }));
    await page.reload();
    await page.evaluate(() => window.renderHeaderFixture());
    // SwipeHeader renders a previous, current and next author on phones.
    const touchSpellings = page.getByRole('button', { name: strings.AlternateSpellings, exact: true }).nth(1);
    await touchSpellings.tap();
    await page.getByText('An alternate provider spelling', { exact: true }).waitFor();
    await page.keyboard.press('Escape');
    await touchSpellings.focus();
    await page.keyboard.press('Enter');
    await page.getByText('An alternate provider spelling', { exact: true }).waitFor();
    await page.keyboard.press('Escape');
    await page.getByTitle('Author list', { exact: true }).tap();
    assert.equal(await page.evaluate(() => window.authorNavigationPressed), true, `${theme} ${width}px: mobile navigation stays tappable`);
  }
}

(async() => {
  const compiler = webpack(config);
  await new Promise((resolve, reject) => compiler.run((error, stats) => {
    compiler.close(() => {});
    if (error || stats.hasErrors()) {
      reject(error || new Error(stats.toString({ all: false, errors: true })));
    } else {
      resolve();
    }
  }));
  const browser = await chromium.launch();
  try {
    const css = fs.readdirSync(path.join(output, 'Content')).find((file) => file.endsWith('.css'));
    let widths = process.env.CHAPTARR_COLUMNS_ONLY ? [320, 390, 1440] : [320, 360, 390, 600, 768, 769, 820, 900, 992, 1000, 1024, 1025, 1180, 1440];
    if (pagingOnly) {
      widths = [1440];
    } else if (process.env.CHAPTARR_TOOLBAR_WIDTHS) {
      widths = process.env.CHAPTARR_TOOLBAR_WIDTHS.split(',').map(Number);
    }
    let cases = 0;
    for (const theme of ['dark', 'light']) {
      for (const width of widths) {
        console.log(`Checking toolbar: ${theme} ${width}px`);
        const context = await browser.newContext({ viewport: { width, height: 800 }, isMobile: width <= 1024, hasTouch: width <= 1024 });
        const page = await context.newPage();
        const errors = [];
        page.on('pageerror', (error) => errors.push(error.message));
        await page.route('**/*', (route) => {
          const pathname = new URL(route.request().url()).pathname;
          if (pathname.endsWith('/localization')) {
            return route.fulfill({ json: { Strings: strings } });
          }
          if (pathname === '/fixture.js') {
            return route.fulfill({ path: path.join(output, 'fixture.js'), contentType: 'text/javascript' });
          }
          if (pathname === '/style.css') {
            return route.fulfill({ path: path.join(output, 'Content', css), contentType: 'text/css' });
          }
          if (pathname !== '/') {
            return route.fulfill({ status: 404, body: '' });
          }
          const variables = Object.entries((theme === 'dark' ? darkTheme : lightTheme)).map(([key, value]) => `--${key}:${value}`).join(';');
          return route.fulfill({ contentType: 'text/html', body: `<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="stylesheet" href="/style.css"><style>:root{${variables}}body{margin:0}#root{margin-left:${width > 768 ? 210 : 0}px}</style><div id="root"></div><div id="portal-root"></div><script>window.Chaptarr={isProduction:true,apiRoot:'/api/v1'};</script><script src="/fixture.js"></script>` });
        });
        await page.goto('http://toolbar.test/');
        if (pagingOnly || (width === 1440 && theme === 'dark')) {
          await assertPagedBookViews(page);
          await assertCustomBooksLiveUpdates(page);
          await assertBookStoreFetchesFilingKeys(page);
          await assertBookOverviewOptions(page);
          // Authors, Bookshelf and the book index all use this component. It must recover
          // from initially empty groups and keep first/last anchors in a short pane.
          await page.evaluate(() => window.renderSharedJumpBar([], 75));
          await page.evaluate(() => window.renderSharedJumpBar(['A', 'B', 'C', 'D', 'Z'], 75));
          await page.getByRole('button', { name: 'Z', exact: true }).waitFor();
          await page.getByRole('button', { name: 'A', exact: true }).waitFor();
          await page.evaluate(() => window.renderSharedJumpBar(['A', 'B', 'C', 'D', 'Z'], 300));
          await page.getByRole('button', { name: 'C', exact: true }).waitFor();
        }
        if (width === 390 || width === 1440) {
          await assertSearchWarnings(page, theme, width);
        }
        if (pagingOnly) {
          await assertFooterPopulation(page, theme, width, 'client');
          await assertFooterPopulation(page, theme, width, 'infinite');
        } else {
          if ([320, 390, 1440].includes(width)) {
            if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
              fs.mkdirSync(process.env.CHAPTARR_LAYOUT_ARTIFACTS, { recursive: true });
            }
            await assertBookColumnsAndDialogToggles(page, theme, width);
          }
          if (!process.env.CHAPTARR_COLUMNS_ONLY) {
            await assertToolbarAndPageNeighbors(page, theme, width);
          }
        }

        if (!pagingOnly && cases === 0) {
          await assertCalendarThemeSwitch(page);
        }
        assert.deepEqual(errors, [], `${theme} ${width}px: browser errors`);
        cases++;
        await context.close();
      }
    }
    const jumpSummary = widths.includes(1440) ?
      ' The A-Z bar stayed visible during refresh. Queued jumps used the latest positions and were discarded on letter removal, failed refresh or sort change.' :
      '';
    if (pagingOnly) {
      console.log(`PASS: ${cases} book paging cases covering Table, Overview, Posters, retry, selection, search and footers.${jumpSummary}`);
      return;
    }
    const coverage = process.env.CHAPTARR_COLUMNS_ONLY ?
      'book columns and dialog toggles' :
      'book columns, dialog toggles, Library filtering and persistence, book status colors, undated rows, sort status, sticky legend layout and header icons';
    const summary = process.env.CHAPTARR_TOOLBAR_WIDTHS ? `widths of ${widths.join(', ')}px` : coverage;
    console.log(`PASS: ${cases} toolbar cases covering ${summary} and the calendar switch from dark to light.${jumpSummary}`);
  } finally {
    if (process.env.CHAPTARR_LAYOUT_ARTIFACTS) {
      for (const context of browser.contexts()) {
        for (const page of context.pages()) {
          await page.screenshot({ path: path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, 'unfinished-case.png') });
          fs.writeFileSync(path.join(process.env.CHAPTARR_LAYOUT_ARTIFACTS, 'unfinished-case.html'), await page.content());
        }
      }
    }
    await browser.close();
  }
})().catch((error) => {
  console.error(error.stack);
  process.exitCode = 1;
}).finally(() => fs.rmSync(output, { recursive: true, force: true }));
