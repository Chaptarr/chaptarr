import { createAction } from 'redux-actions';
import { filterBuilderTypes, filterBuilderValueTypes, filterTypePredicates, sortDirections } from 'Helpers/Props';
import { createThunk, handleThunks } from 'Store/thunks';
import { isAuthorMonitoredForSelection } from 'Utilities/Author/getAuthorMediaTypeMonitoringStatus';
import createAjaxRequest from 'Utilities/createAjaxRequest';
import translate from 'Utilities/String/translate';
import { detachRequests, trackRequest } from 'Utilities/trackRequests';
import { SET_SELECTED_MEDIA_TYPE } from './appActions';
import { filterPredicates, filters } from './authorActions';
import { REMOVE_ITEM, set, UPDATE_ITEM } from './baseActions';
import createHandleActions from './Creators/createHandleActions';
import createSetClientSideCollectionFilterReducer from './Creators/Reducers/createSetClientSideCollectionFilterReducer';
import createSetClientSideCollectionSortReducer from './Creators/Reducers/createSetClientSideCollectionSortReducer';

//
// Variables

export const section = 'bookshelf';

// Shelf rows load their books in batches as they scroll into view, so a large
// library never has to send every book at once.
const BOOK_BATCH_DELAY_MS = 50;
const MAX_AUTHORS_PER_BOOK_REQUEST = 50;
// Limit pending deletion IDs even if repeated changes invalidate the counts request.
const MAX_PENDING_DELETIONS = 512;

let pendingAuthorIds = { audiobook: new Set(), ebook: new Set() };
const requestedBookKeys = new Map();
const mountedBookKeys = new Set();
let pendingFlushTimeout = null;
let bookRequestGeneration = 0;
const inflightRequests = new Map();
const countsRequestKey = 'counts';
let pendingRefresh = null;
const changedShelfAuthors = new Map();
let refreshAllShelfAuthors = false;

//
// State

export const defaultState = {
  isSaving: false,
  saveError: null,
  isFetching: false,
  isPopulated: false,
  error: null,
  authorBookCounts: {},
  authorBookCountsMediaType: null,
  countsGeneration: 0,
  bookLoadGeneration: 0,
  changeVersion: 0,
  deletedBookIds: new Set(),
  loadedBookKeys: {},
  errorsByBookKey: {},
  booksByKey: {},
  pendingBookUpdates: {},
  savingBookIdsByKey: {},
  sortKey: 'sortName',
  sortDirection: sortDirections.ASCENDING,
  secondarySortKey: 'sortName',
  secondarySortDirection: sortDirections.ASCENDING,
  selectedMediaType: localStorage.getItem('selectedMediaType') || 'audiobook',
  selectedFilterKey: 'all',
  filters,
  filterPredicates: {
    ...filterPredicates,

    monitored: function(item, filterValue, type, state) {
      const predicate = filterTypePredicates[type];
      const monitored = isAuthorMonitoredForSelection(item, state.selectedMediaType);

      return predicate(monitored, filterValue);
    }
  },

  filterBuilderProps: [
    {
      name: 'monitored',
      label: () => translate('Monitored'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.BOOL
    },
    {
      name: 'status',
      label: () => translate('Status'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.AUTHOR_STATUS
    },
    {
      name: 'qualityProfileId',
      label: () => translate('QualityProfile'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.QUALITY_PROFILE
    },
    {
      name: 'metadataProfileId',
      label: () => translate('MetadataProfile'),
      type: filterBuilderTypes.EXACT,
      valueType: filterBuilderValueTypes.METADATA_PROFILE
    },
    {
      name: 'rootFolderPath',
      label: () => translate('RootFolderPath'),
      type: filterBuilderTypes.EXACT
    },
    {
      name: 'tags',
      label: () => translate('Tags'),
      type: filterBuilderTypes.ARRAY,
      valueType: filterBuilderValueTypes.TAG
    }
  ]
};

export const persistState = [
  'bookshelf.sortKey',
  'bookshelf.sortDirection',
  'bookshelf.selectedFilterKey',
  'bookshelf.customFilters'
];

//
// Actions Types

export const SET_BOOKSHELF_SORT = 'bookshelf/setBookshelfSort';
export const SET_BOOKSHELF_FILTER = 'bookshelf/setBookshelfFilter';
export const SAVE_BOOKSHELF = 'bookshelf/saveBookshelf';
export const FETCH_BOOKSHELF_AUTHORS = 'bookshelf/fetchBookshelfAuthors';
export const FETCH_BOOKSHELF_BOOKS = 'bookshelf/fetchBookshelfBooks';
export const CLEAR_BOOKSHELF = 'bookshelf/clearBookshelf';
export const REFRESH_BOOKSHELF = 'bookshelf/refreshBookshelf';

//
// Action Creators

export const setBookshelfSort = createAction(SET_BOOKSHELF_SORT);
export const setBookshelfFilter = createAction(SET_BOOKSHELF_FILTER);
export const saveBookshelf = createThunk(SAVE_BOOKSHELF);
export const fetchBookshelfAuthors = createThunk(FETCH_BOOKSHELF_AUTHORS);
export const fetchBookshelfBooks = createThunk(FETCH_BOOKSHELF_BOOKS);
export const clearBookshelf = createThunk(CLEAR_BOOKSHELF);
export const refreshBookshelf = createThunk(REFRESH_BOOKSHELF);

//
// Helpers

export function getBookshelfBookKey(mediaType, authorId) {
  return `${mediaType}-${authorId}`;
}

export function registerBookshelfRow(key) {
  mountedBookKeys.add(key);
  return () => mountedBookKeys.delete(key);
}

function getBookRowKey(state, { authorId, id }) {
  if (authorId) {
    return getBookshelfBookKey(state.selectedMediaType, authorId);
  }

  const contains = (key) => state.booksByKey[key].some((book) => book.id === id);
  return Object.keys(state.loadedBookKeys).find(contains) ||
    Object.keys(state.booksByKey).find((key) => !state.loadedBookKeys[key] && contains(key));
}

export function withoutDeletedBooks(books, deletedBookIds) {
  if (!deletedBookIds.size || !books?.some((book) => deletedBookIds.has(book.id))) {
    return books;
  }

  return books.filter((book) => !deletedBookIds.has(book.id));
}

function requestBookshelfBooks(getState, dispatch, authorIds, mediaType, generation) {
  const { request: promise, abortRequest } = createAjaxRequest({
    url: '/book/shelf',
    data: {
      authorIds,
      mediaType
    },
    traditional: true
  });

  const entry = { promise, abortRequest };
  const keys = authorIds.map((id) => getBookshelfBookKey(mediaType, id));
  keys.forEach((key) => requestedBookKeys.set(key, entry));
  const currentKeys = () => keys.filter((key) => requestedBookKeys.get(key) === entry);
  dispatch(set({
    section,
    pendingBookUpdates: { ...getState().bookshelf.pendingBookUpdates, ...Object.fromEntries(keys.map((key) => [key, {}])) }
  }));

  promise.done((data) => {
    const ownedKeys = new Set(currentKeys());
    if (generation !== bookRequestGeneration || !ownedKeys.size) {
      return;
    }

    const { bookshelf } = getState();
    const booksByKey = { ...bookshelf.booksByKey };
    const loadedBookKeys = { ...bookshelf.loadedBookKeys };
    const pendingBookUpdates = { ...bookshelf.pendingBookUpdates };
    ownedKeys.forEach((key) => {
      booksByKey[key] = [];
      loadedBookKeys[key] = true;
      delete pendingBookUpdates[key];
      requestedBookKeys.set(key, null);
    });
    data.forEach((book) => {
      const key = getBookshelfBookKey(mediaType, book.authorId);
      if (!ownedKeys.has(key)) {
        return;
      }
      const update = bookshelf.pendingBookUpdates[key]?.[book.id];
      booksByKey[key].push(update ? { ...book, ...update } : book);
    });

    dispatch(set({ section, booksByKey, loadedBookKeys, pendingBookUpdates }));
  });

  promise.fail((xhr) => {
    const ownedKeys = currentKeys();
    if (generation !== bookRequestGeneration || !ownedKeys.length || xhr.aborted) {
      return;
    }

    const { bookshelf } = getState();
    const booksByKey = { ...bookshelf.booksByKey };
    const errorsByBookKey = { ...bookshelf.errorsByBookKey };
    const pendingBookUpdates = { ...bookshelf.pendingBookUpdates };
    ownedKeys.forEach((key) => {
      requestedBookKeys.delete(key);
      delete booksByKey[key];
      errorsByBookKey[key] = xhr;
      delete pendingBookUpdates[key];
    });
    dispatch(set({ section, booksByKey, errorsByBookKey, pendingBookUpdates }));
  });

  trackRequest(inflightRequests, entry, entry);
}

function flushBookshelfBookRequests(getState, dispatch) {
  pendingFlushTimeout = null;

  Object.keys(pendingAuthorIds).forEach((mediaType) => {
    const authorIds = Array.from(pendingAuthorIds[mediaType]);
    pendingAuthorIds[mediaType] = new Set();

    for (let i = 0; i < authorIds.length; i += MAX_AUTHORS_PER_BOOK_REQUEST) {
      const batch = authorIds.slice(i, i + MAX_AUTHORS_PER_BOOK_REQUEST);
      requestBookshelfBooks(getState, dispatch, batch, mediaType, bookRequestGeneration);
    }
  });
}

function invalidateBookshelfBookRequests(includeCounts = false) {
  bookRequestGeneration++;
  clearTimeout(pendingFlushTimeout);
  pendingFlushTimeout = null;
  pendingAuthorIds = { audiobook: new Set(), ebook: new Set() };
  requestedBookKeys.clear();
  detachRequests(inflightRequests, (entry) => includeCounts || entry.type !== countsRequestKey)
    .forEach(({ abortRequest }) => abortRequest());
}

function reconcileShelfRows(previous, authorBookCounts, mediaType, changedAuthors, refreshAll) {
  const booksByKey = {};
  const loadedBookKeys = {};
  const errorsByBookKey = {};
  const pendingBookUpdates = {};
  Object.entries(previous.authorBookCounts).forEach(([authorId, previousCount]) => {
    const key = getBookshelfBookKey(mediaType, authorId);
    const books = withoutDeletedBooks(previous.booksByKey[key], previous.deletedBookIds);
    const loaded = previous.loadedBookKeys[key];
    // The loaded row can already reflect a deletion that the previous counts did not include.
    const cachedCount = loaded ? books.length : previousCount;
    const unchanged = !refreshAll && cachedCount === authorBookCounts[authorId] && !changedAuthors.has(Number(authorId));

    // Only mounted rows will request replacements. Release invalidated offscreen books immediately.
    if (books && authorBookCounts[authorId] && ((unchanged && loaded) || mountedBookKeys.has(key))) {
      booksByKey[key] = books;
    }
    if (unchanged) {
      if (loaded) {
        loadedBookKeys[key] = true;
      }
      if (previous.errorsByBookKey[key]) {
        errorsByBookKey[key] = previous.errorsByBookKey[key];
      }
      if (requestedBookKeys.get(key)) {
        pendingBookUpdates[key] = previous.pendingBookUpdates[key];
      }
    } else {
      requestedBookKeys.delete(key);
      pendingAuthorIds[mediaType].delete(Number(authorId));
    }
  });
  return { booksByKey, loadedBookKeys, errorsByBookKey, pendingBookUpdates, deletedBookIds: new Set() };
}

//
// Action Handlers

export const actionHandlers = handleThunks({
  [FETCH_BOOKSHELF_AUTHORS]: function(getState, payload, dispatch) {
    const { mediaType } = payload;
    const generation = bookRequestGeneration;
    const changedAuthors = new Map(changedShelfAuthors);
    const refreshAll = refreshAllShelfAuthors;

    detachRequests(inflightRequests, (entry) => entry.type === countsRequestKey)
      .forEach(({ abortRequest }) => abortRequest());

    // Counts for the other media type would list the wrong authors while this loads.
    const isSameMediaType = getState().bookshelf.authorBookCountsMediaType === mediaType;

    dispatch(set({
      section,
      isFetching: true,
      isPopulated: isSameMediaType && getState().bookshelf.isPopulated
    }));

    const { request: promise, abortRequest } = createAjaxRequest({
      url: '/book/shelf/authors',
      data: { mediaType }
    });

    const entry = { promise, abortRequest, type: countsRequestKey };

    promise.done((data) => {
      if (inflightRequests.get(countsRequestKey) !== entry || generation !== bookRequestGeneration) {
        return;
      }

      const authorBookCounts = {};
      data.forEach((count) => {
        authorBookCounts[count.authorId] = count.bookCount;
      });

      const previous = getState().bookshelf;
      changedAuthors.forEach((change, authorId) => {
        if (changedShelfAuthors.get(authorId) === change) {
          changedShelfAuthors.delete(authorId);
        }
      });
      refreshAllShelfAuthors = false;
      dispatch(set({
        section,
        isFetching: false,
        isPopulated: true,
        error: null,
        authorBookCounts,
        authorBookCountsMediaType: mediaType,
        countsGeneration: generation,
        bookLoadGeneration: previous.bookLoadGeneration + 1,
        ...reconcileShelfRows(previous, authorBookCounts, mediaType, changedAuthors, refreshAll)
      }));
    });

    promise.fail((xhr) => {
      if (inflightRequests.get(countsRequestKey) !== entry || generation !== bookRequestGeneration) {
        return;
      }

      dispatch(set({
        section,
        isFetching: false,
        isPopulated: false,
        error: xhr.aborted ? null : xhr
      }));
    });

    trackRequest(inflightRequests, countsRequestKey, entry);
  },

  [FETCH_BOOKSHELF_BOOKS]: function(getState, payload, dispatch) {
    const { authorId, mediaType } = payload;
    const key = getBookshelfBookKey(mediaType, authorId);
    const { authorBookCounts, authorBookCountsMediaType, countsGeneration } = getState().bookshelf;

    if (countsGeneration !== bookRequestGeneration || authorBookCountsMediaType !== mediaType ||
        !authorBookCounts[authorId] || requestedBookKeys.has(key)) {
      return;
    }

    requestedBookKeys.set(key, null);
    if (getState().bookshelf.errorsByBookKey[key]) {
      const errorsByBookKey = { ...getState().bookshelf.errorsByBookKey };
      delete errorsByBookKey[key];
      dispatch(set({ section, errorsByBookKey }));
    }

    pendingAuthorIds[mediaType].add(authorId);

    if (!pendingFlushTimeout) {
      pendingFlushTimeout = setTimeout(() => {
        flushBookshelfBookRequests(getState, dispatch);
      }, BOOK_BATCH_DELAY_MS);
    }
  },

  [REFRESH_BOOKSHELF]: function(getState, { mediaType, authorId, refreshAll }, dispatch) {
    if (authorId) {
      changedShelfAuthors.set(authorId, {});
    } else {
      refreshAllShelfAuthors ||= !!refreshAll;
      // A delete or unscoped sync can change any row. A named author update leaves other requests valid.
      invalidateBookshelfBookRequests();
    }
    if (pendingRefresh) {
      return;
    }

    const scheduled = {};
    pendingRefresh = scheduled;
    scheduled.timeout = setTimeout(() => {
      const refreshCounts = () => {
        if (pendingRefresh === scheduled) {
          pendingRefresh = null;
          dispatch(fetchBookshelfAuthors({ mediaType }));
        }
      };
      const counts = inflightRequests.get(countsRequestKey);
      if (counts) {
        counts.promise.always(refreshCounts);
      } else {
        refreshCounts();
      }
    }, 250);
  },

  [CLEAR_BOOKSHELF]: function(getState, payload, dispatch) {
    invalidateBookshelfBookRequests(true);
    clearTimeout(pendingRefresh?.timeout);
    pendingRefresh = null;
    changedShelfAuthors.clear();
    refreshAllShelfAuthors = false;

    dispatch(set({
      section,
      isPopulated: false,
      authorBookCounts: {},
      authorBookCountsMediaType: null,
      booksByKey: {},
      pendingBookUpdates: {},
      countsGeneration: bookRequestGeneration,
      isFetching: false,
      error: null,
      deletedBookIds: new Set(),
      loadedBookKeys: {},
      errorsByBookKey: {}
    }));
  },

  [SAVE_BOOKSHELF]: function(getState, payload, dispatch) {
    const {
      authorIds,
      monitor,
      mediaType
    } = payload;

    const data = {
      authors: authorIds.map((id) => ({ id }))
    };

    if (monitor != null) {
      data.monitoringOptions = { monitor, mediaType };
    }

    dispatch(set({
      section,
      isSaving: true
    }));

    const promise = createAjaxRequest({
      url: '/bookshelf',
      method: 'POST',
      data: JSON.stringify(data),
      dataType: 'json'
    }).request;

    promise.done(() => {
      dispatch(set({
        section,
        isSaving: false,
        saveError: null
      }));
    });

    promise.fail((xhr) => {
      dispatch(set({
        section,
        isSaving: false,
        saveError: xhr
      }));
    });
  }
});

//
// Reducers

export const reducers = createHandleActions({

  [UPDATE_ITEM]: function(state, { payload }) {
    const { section: bookSection, updateOnly, id, isSaving, ...changes } = payload;
    const [baseSection, rowKey] = bookSection.split('.');
    if (baseSection !== section && baseSection !== 'books') {
      return state;
    }

    // Only the shelf PUT owns the spinner. A reload can replace or evict the row before it settles.
    if (baseSection === section && isSaving != null) {
      const savingBookIdsByKey = { ...state.savingBookIdsByKey };
      const ids = new Set(savingBookIdsByKey[rowKey]);
      if (isSaving) {
        ids.add(id);
      } else {
        ids.delete(id);
      }
      if (ids.size) {
        savingBookIdsByKey[rowKey] = ids;
      } else {
        delete savingBookIdsByKey[rowKey];
      }
      state = { ...state, savingBookIdsByKey };
    }

    if (isSaving != null && !Object.keys(changes).length) {
      return state;
    }
    if (baseSection === 'books' && changes.mediaType && changes.mediaType !== state.selectedMediaType) {
      return state;
    }

    const key = baseSection === 'books' ? getBookRowKey(state, payload) : rowKey;
    const pending = state.pendingBookUpdates[key];
    const pendingBookUpdates = pending ? {
      ...state.pendingBookUpdates,
      [key]: { ...pending, [id]: { ...pending[id], ...changes } }
    } : state.pendingBookUpdates;
    const books = state.booksByKey[key];
    const index = books?.findIndex((book) => book.id === id) ?? -1;
    if (index < 0) {
      return pending ? { ...state, pendingBookUpdates } : state;
    }

    const nextBooks = [...books];
    nextBooks[index] = { ...books[index], ...changes };
    return { ...state, pendingBookUpdates, booksByKey: { ...state.booksByKey, [key]: nextBooks } };
  },

  [REMOVE_ITEM]: function(state, { payload }) {
    if (payload.section !== 'books' || (payload.mediaType && payload.mediaType !== state.selectedMediaType)) {
      return state;
    }

    const changeVersion = state.changeVersion + 1;
    if (!state.authorBookCountsMediaType) {
      return { ...state, changeVersion };
    }

    // Hide every copy immediately, including a moved book in its old row.
    // Prune cached rows together when counts arrive or the pending set fills up.
    const deletedBookIds = new Set(state.deletedBookIds).add(payload.id);
    if (deletedBookIds.size < MAX_PENDING_DELETIONS) {
      return { ...state, changeVersion, deletedBookIds };
    }

    const booksByKey = {};
    Object.keys(state.booksByKey).forEach((key) => {
      booksByKey[key] = withoutDeletedBooks(state.booksByKey[key], deletedBookIds);
    });
    return { ...state, booksByKey, changeVersion, deletedBookIds: new Set() };
  },

  [SET_BOOKSHELF_SORT]: createSetClientSideCollectionSortReducer(section),
  [SET_BOOKSHELF_FILTER]: createSetClientSideCollectionFilterReducer(section),

  [SET_SELECTED_MEDIA_TYPE]: function(state, { payload }) {
    return {
      ...state,
      selectedMediaType: payload.mediaType
    };
  }

}, defaultState, section);
