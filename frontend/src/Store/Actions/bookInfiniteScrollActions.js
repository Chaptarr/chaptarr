import { createAction } from 'redux-actions';
import bookInfiniteScrollReducer, { initialState, RETAIN_BOOK_PAGES } from 'Store/Reducers/bookInfiniteScrollReducer';
import { createThunk, handleThunks } from 'Store/thunks';
import createAjaxRequest from 'Utilities/createAjaxRequest';

//
// Variables
//

export const section = 'bookInfiniteScroll';

// In-flight request tracking to prevent duplicate requests
const inflightRequests = new Map();
let nextRequestId = 0;
const pendingRefreshes = new Map();

//
// Helpers
//

export function buildQueryParams(query, extraParams = {}) {
  const params = { ...extraParams };

  // Map frontend monitored filter to backend includeUnmonitored parameter
  if (query?.filters?.monitored === undefined) {
    // Default: include unmonitored books (show all)
    params.includeUnmonitored = true;
  } else {
    params.monitored = query.filters.monitored;
    params.includeUnmonitored = true;
  }

  // Add sorting parameters
  if (query?.sortKey) {
    params.sortKey = query.sortKey;
  }

  if (query?.sortDirection) {
    params.sortDirection = query.sortDirection === 'ascending' ? 'ASC' : 'DESC';
  }

  // Add other filters as needed
  if (query?.filters?.mediaType) {
    params.mediaType = query.filters.mediaType;
  }

  if (query?.filters?.downloaded !== undefined) {
    params.downloaded = query.filters.downloaded;
  }

  if (query?.filters?.missing !== undefined) {
    params.missing = query.filters.missing;
  }

  if (query?.filters?.wanted !== undefined) {
    params.wanted = query.filters.wanted;
  }

  if (query?.filters?.library !== undefined) {
    params.library = query.filters.library;
  }

  return params;
}

//
// Action Types
//

export const FETCH_BOOK_BUCKETS_REQUEST = 'books/fetchBucketsRequest';
export const FETCH_BOOK_BUCKETS_SUCCESS = 'books/fetchBucketsSuccess';
export const FETCH_BOOK_BUCKETS_FAILURE = 'books/fetchBucketsFailure';

export const FETCH_BOOKS_PAGE_REQUEST = 'books/fetchPageRequest';
export const FETCH_BOOKS_PAGE_SUCCESS = 'books/fetchPageSuccess';
export const FETCH_BOOKS_PAGE_FAILURE = 'books/fetchPageFailure';
export const FETCH_BOOK_IDS_REQUEST = 'books/fetchIdsRequest';

export const SET_BOOKS_ACTIVE_QUERY = 'books/setActiveQuery';
export const INVALIDATE_BOOKS_QUERY = 'books/invalidateQuery';
export const CLEAR_BOOKS_QUERIES = 'books/clearQueries';
export const FETCH_BOOKS_INDEX_RANGE = 'books/fetchIndexRange';
export const ABORT_ALL_BOOK_REQUESTS = 'books/abortAllRequests';
export const REFRESH_BOOKS_QUERY = 'books/refreshQuery';

//
// Action Creators
//

export const setActiveQuery = createAction(SET_BOOKS_ACTIVE_QUERY);
export const invalidateQuery = createAction(INVALIDATE_BOOKS_QUERY);
export const clearQueries = createAction(CLEAR_BOOKS_QUERIES);

export const fetchBookBuckets = createThunk(FETCH_BOOK_BUCKETS_REQUEST);

export const fetchBooksPage = createThunk(FETCH_BOOKS_PAGE_REQUEST);

export const fetchBookIds = createThunk(FETCH_BOOK_IDS_REQUEST);

export const fetchBooksForIndexRange = createThunk(FETCH_BOOKS_INDEX_RANGE);

export const abortAllRequests = createThunk(ABORT_ALL_BOOK_REQUESTS);

export const refreshBooksQuery = createThunk(REFRESH_BOOKS_QUERY);

//
// Action Handlers
//

export const actionHandlers = handleThunks({
  [FETCH_BOOK_BUCKETS_REQUEST]: function(getState, payload, dispatch) {
    const { queryKey } = payload;
    const requestKey = `buckets:${queryKey}`;

    // Check if already in flight
    if (inflightRequests.has(requestKey)) {
      return inflightRequests.get(requestKey).promise;
    }

    const requestId = ++nextRequestId;

    const state = getState().bookInfiniteScroll;
    const query = state.queries[queryKey];
    const params = buildQueryParams(query);

    dispatch({
      type: FETCH_BOOK_BUCKETS_REQUEST,
      payload: {
        queryKey,
        requestId
      }
    });

    const { request: promise, abortRequest } = createAjaxRequest({
      url: '/book/buckets',
      data: params
    });

    promise.done((response) => {
      dispatch({
        type: FETCH_BOOK_BUCKETS_SUCCESS,
        payload: {
          queryKey,
          requestId,
          buckets: response.buckets,
          totalCount: response.totalCount,
          cumulativeIndexes: response.cumulativeIndexes,
          footerStatistics: response.footerStatistics
        }
      });
    });

    promise.fail((xhr) => {
      if (!xhr.aborted && xhr.statusText !== 'abort') {
        dispatch({
          type: FETCH_BOOK_BUCKETS_FAILURE,
          payload: {
            queryKey,
            requestId,
            error: xhr.responseText || 'Failed to fetch buckets'
          }
        });
      }
    });

    inflightRequests.set(requestKey, { promise, abortRequest, type: 'buckets', queryKey, requestId });
    promise.always(() => {
      if (inflightRequests.get(requestKey)?.requestId === requestId) {
        inflightRequests.delete(requestKey);
      }
    });
    return promise;
  },

  [FETCH_BOOKS_PAGE_REQUEST]: function(getState, payload, dispatch) {
    const { queryKey, pageIndex, retry = false } = payload;
    const state = getState().bookInfiniteScroll;
    const query = state.queries[queryKey];
    const pageSize = state.pageSize || 200;

    // Check if page is already loaded or loading
    const page = query?.pages?.[pageIndex];
    if (!query || pageIndex < 0 || (query.totalCount != null && pageIndex * pageSize >= query.totalCount) ||
        page?.status === 'loading' || page?.status === 'succeeded' || (page?.status === 'failed' && !retry)) {
      return Promise.resolve();
    }

    const params = buildQueryParams(query, {
      offset: pageIndex * pageSize,
      pageSize
    });

    const requestKey = `page:${queryKey}:${pageIndex}`;

    // Check if already in flight
    if (inflightRequests.has(requestKey)) {
      return inflightRequests.get(requestKey).promise;
    }

    const requestId = ++nextRequestId;

    dispatch({
      type: FETCH_BOOKS_PAGE_REQUEST,
      payload: {
        queryKey,
        pageIndex,
        requestId
      }
    });

    const { request: promise, abortRequest } = createAjaxRequest({
      url: '/book/paged',
      data: params
    });

    promise.done((response) => {
      // Normalize books into entities
      const entities = {};
      const ids = [];

      response.records.forEach((book) => {
        entities[book.id] = book;
        ids.push(book.id);
      });

      dispatch({
        type: FETCH_BOOKS_PAGE_SUCCESS,
        payload: {
          queryKey,
          pageIndex,
          requestId,
          ids,
          entities,
          totalCount: response.totalCount,
          offset: response.offset
        }
      });
    });

    promise.fail((xhr) => {
      if (!xhr.aborted && xhr.statusText !== 'abort') {
        dispatch({
          type: FETCH_BOOKS_PAGE_FAILURE,
          payload: {
            queryKey,
            pageIndex,
            requestId,
            error: xhr.responseText || 'Failed to fetch page'
          }
        });
      }
    });

    inflightRequests.set(requestKey, { promise, abortRequest, type: 'page', queryKey, requestId, pageIndex });
    promise.always(() => {
      if (inflightRequests.get(requestKey)?.requestId === requestId) {
        inflightRequests.delete(requestKey);
      }
    });
    return promise;
  },

  [FETCH_BOOK_IDS_REQUEST]: function(getState, payload, dispatch) {
    const { queryKey, queryParams, extraParams = {} } = payload;
    const state = getState().bookInfiniteScroll;
    const query = state.queries[queryKey] || queryParams;
    const params = buildQueryParams(query, extraParams);
    const requestId = ++nextRequestId;
    const requestKey = `ids:${queryKey}:${requestId}`;
    const { request: promise, abortRequest } = createAjaxRequest({ url: '/book/ids', data: params });
    inflightRequests.set(requestKey, { promise, abortRequest, type: 'ids', queryKey, requestId });
    promise.always(() => inflightRequests.delete(requestKey));
    return promise;
  },

  [FETCH_BOOKS_INDEX_RANGE]: function(getState, payload, dispatch) {
    const { queryKey, startIndex, stopIndex, retry = false } = payload;
    const state = getState().bookInfiniteScroll;
    const pageSize = state.pageSize || 200;

    const startPage = Math.floor(startIndex / pageSize);
    const endPage = Math.floor(stopIndex / pageSize);

    const query = state.queries[queryKey];
    if (!query || startIndex < 0 || stopIndex < startIndex) {
      return Promise.resolve();
    }
    // Retain the viewport and one previously loaded page on either side for reverse scrolling.
    const firstPage = startPage - 1;
    const lastPage = endPage + 1;
    if (Object.keys(query.pages).some((index) => index < firstPage || index > lastPage)) {
      for (const [key, entry] of inflightRequests) {
        if (entry.type === 'page' && entry.queryKey === queryKey && (entry.pageIndex < firstPage || entry.pageIndex > lastPage)) {
          inflightRequests.delete(key);
          entry.abortRequest();
        }
      }
      dispatch({ type: RETAIN_BOOK_PAGES, payload: { queryKey, firstPage, lastPage } });
    }

    const pendingRefresh = pendingRefreshes.get(queryKey);
    if (pendingRefresh && startIndex >= 0 && stopIndex >= startIndex) {
      Object.assign(pendingRefresh, { startIndex, stopIndex });
    }
    const promises = [];

    for (let pageIndex = startPage; pageIndex <= endPage; pageIndex++) {
      promises.push(dispatch(fetchBooksPage({ queryKey, pageIndex, retry })));
    }

    return Promise.allSettled(promises);
  },

  [REFRESH_BOOKS_QUERY]: function(getState, { queryKey, startIndex, stopIndex }, dispatch) {
    const previous = pendingRefreshes.get(queryKey);
    if (previous) {
      previous.startIndex = startIndex;
      previous.stopIndex = stopIndex;
      return;
    }

    // A burst of imports must let the current viewport finish. A scope change
    // invalidates this refresh even when the user returns to the same query.
    const range = { startIndex, stopIndex };
    pendingRefreshes.set(queryKey, range);
    const underway = Array.from(inflightRequests.values())
      .filter((entry) => entry.queryKey === queryKey && entry.type !== 'ids')
      .map((entry) => entry.promise);

    Promise.allSettled(underway).then(() => {
      if (pendingRefreshes.get(queryKey) !== range) {
        return;
      }
      pendingRefreshes.delete(queryKey);
      const { pageSize } = getState().bookInfiniteScroll;
      dispatch(abortAllRequests({ queryKey, keepIds: true }));
      dispatch({ type: RETAIN_BOOK_PAGES, payload: {
        queryKey,
        firstPage: Math.floor(range.startIndex / pageSize),
        lastPage: Math.floor(range.stopIndex / pageSize),
        refresh: true
      } });
      dispatch(fetchBookBuckets({ queryKey }));
      dispatch(fetchBooksForIndexRange({ queryKey, ...range }));
    });
  },

  [ABORT_ALL_BOOK_REQUESTS]: function(getState, payload, dispatch) {
    if (payload?.queryKey) {
      pendingRefreshes.delete(payload.queryKey);
    } else {
      pendingRefreshes.clear();
    }
    const affectedRequests = [];
    for (const [requestKey, entry] of inflightRequests) {
      const keep = payload?.keepIds && entry.type === 'ids';
      if (!keep && (!payload?.queryKey || entry.queryKey === payload.queryKey)) {
        inflightRequests.delete(requestKey);
        affectedRequests.push(entry);
      }
    }
    dispatch({ type: ABORT_ALL_BOOK_REQUESTS, payload: { affectedRequests } });
    affectedRequests.forEach(({ abortRequest }) => abortRequest());
  }
});

//
// Reducers
//

export const defaultState = initialState;
export const reducers = bookInfiniteScrollReducer;
