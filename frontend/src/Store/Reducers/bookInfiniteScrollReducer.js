import { handleActions } from 'redux-actions';
import { REMOVE_ITEM, UPDATE_ITEM } from 'Store/Actions/baseActions';

//
// Action Types
//

export const FETCH_BOOK_BUCKETS_REQUEST = 'books/fetchBucketsRequest';
export const FETCH_BOOK_BUCKETS_SUCCESS = 'books/fetchBucketsSuccess';
export const FETCH_BOOK_BUCKETS_FAILURE = 'books/fetchBucketsFailure';

export const FETCH_BOOKS_PAGE_REQUEST = 'books/fetchPageRequest';
export const FETCH_BOOKS_PAGE_SUCCESS = 'books/fetchPageSuccess';
export const FETCH_BOOKS_PAGE_FAILURE = 'books/fetchPageFailure';

export const SET_BOOKS_ACTIVE_QUERY = 'books/setActiveQuery';
export const INVALIDATE_BOOKS_QUERY = 'books/invalidateQuery';
export const CLEAR_BOOKS_QUERIES = 'books/clearQueries';
export const ABORT_ALL_BOOK_REQUESTS = 'books/abortAllRequests';
export const RETAIN_BOOK_PAGES = 'books/retainPages';

//
// Initial State
//

export const initialState = {
  entities: {},
  queries: {},
  activeQueryKey: null,
  pageSize: 200,

  // Bumped whenever a book is edited or deleted elsewhere, so paged views know to refresh.
  changeVersion: 0
};

//
// Helpers
//

function createEmptyQuery(pageSize, queryParams = {}) {
  return {
    version: 0,
    membershipRevision: 0,
    totalCount: null,
    footerStatistics: null,
    pageSize,
    sortKey: queryParams.sortKey || 'cleanTitle',
    sortDirection: queryParams.sortDirection || 'ascending',
    filters: queryParams.filters || {},
    buckets: {
      counts: {},
      cumulativeIndexes: {},
      order: [],
      status: 'idle',
      requestId: null,
      updatedAt: null
    },
    pages: {},
    latestRequests: {}
  };
}

function createEmptyPage() {
  return {
    status: 'idle',
    ids: [],
    error: null,
    requestId: null,
    requestedAt: null,
    receivedAt: null
  };
}

function shouldProcessResponse(state, queryKey, requestId, pageIndex = null) {
  const query = state.queries[queryKey];
  if (!query) {
    return false;
  }
  
  // For page requests, check page-specific request ID
  if (pageIndex !== null) {
    return query.latestRequests[pageIndex] === requestId;
  }
  
  // For bucket requests
  return query.buckets.requestId === requestId;
}

function entitiesForPages(pages, entities) {
  const retained = {};
  Object.values(pages).forEach(({ ids }) => ids.forEach((id) => {
    if (entities[id]) {
      retained[id] = entities[id];
    }
  }));
  return retained;
}

//
// Action Handlers
//

const actionHandlers = {
  
  // Bucket Actions
  [FETCH_BOOK_BUCKETS_REQUEST]: (state, { payload }) => {
    const { queryKey, requestId } = payload;
    
    const query = state.queries[queryKey] || createEmptyQuery(state.pageSize, {});
    
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          buckets: {
            ...query.buckets,
            status: 'loading',
            requestId,
            error: null
          }
        }
      }
    };
  },
  
  [FETCH_BOOK_BUCKETS_SUCCESS]: (state, { payload }) => {
    const { queryKey, requestId, buckets, totalCount, cumulativeIndexes, footerStatistics } = payload;
    
    if (!shouldProcessResponse(state, queryKey, requestId)) {
      return state;
    }
    
    const query = state.queries[queryKey];
    const bucketOrder = Object.keys(buckets).sort((a, b) => cumulativeIndexes[a] - cumulativeIndexes[b]);

    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          totalCount: totalCount === undefined ? query.totalCount : totalCount,
          footerStatistics: footerStatistics === undefined ? query.footerStatistics : footerStatistics,
          buckets: {
            counts: buckets,
            cumulativeIndexes: cumulativeIndexes || {},
            order: bucketOrder,
            status: 'succeeded',
            requestId,
            updatedAt: Date.now(),
            error: null
          }
        }
      }
    };
  },
  
  [FETCH_BOOK_BUCKETS_FAILURE]: (state, { payload }) => {
    const { queryKey, requestId, error } = payload;
    
    if (!shouldProcessResponse(state, queryKey, requestId)) {
      return state;
    }
    
    const query = state.queries[queryKey];
    
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          buckets: {
            ...query.buckets,
            status: 'failed',
            error: { message: error },
            updatedAt: Date.now()
          }
        }
      }
    };
  },
  
  // Page Actions
  [FETCH_BOOKS_PAGE_REQUEST]: (state, { payload }) => {
    const { queryKey, pageIndex, requestId } = payload;
    
    let query = state.queries[queryKey];
    if (!query) {
      query = createEmptyQuery(state.pageSize, {});
    }
    
    const page = query.pages[pageIndex] || createEmptyPage();
    
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          pages: {
            ...query.pages,
            [pageIndex]: {
              ...page,
              status: 'loading',
              requestId,
              requestedAt: Date.now(),
              error: null
            }
          },
          latestRequests: {
            ...query.latestRequests,
            [pageIndex]: requestId
          }
        }
      }
    };
  },
  
  [FETCH_BOOKS_PAGE_SUCCESS]: (state, { payload }) => {
    const { queryKey, pageIndex, requestId, ids, entities, totalCount } = payload;
    
    if (!shouldProcessResponse(state, queryKey, requestId, pageIndex)) {
      return state;
    }
    
    const query = state.queries[queryKey];
    
    // Merge entities (last-write-wins)
    const newEntities = {
      ...state.entities
    };
    
    Object.keys(entities).forEach(id => {
      const existing = newEntities[id];
      const incoming = entities[id];
      
      // If we have updatedAt, use it for conflict resolution
      if (!existing || !existing.updatedAt || !incoming.updatedAt || 
          incoming.updatedAt >= existing.updatedAt) {
        newEntities[id] = incoming;
      }
    });
    
    // Remove duplicates within the page
    const uniqueIds = [...new Set(ids)];
    
    const pages = {
      ...query.pages,
      [pageIndex]: {
        status: 'succeeded',
        ids: uniqueIds,
        error: null,
        requestId
      }
    };
    
    return {
      ...state,
      entities: query.pages[pageIndex]?.ids.length ? entitiesForPages(pages, newEntities) : newEntities,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          totalCount: totalCount === undefined ? query.totalCount : totalCount,
          pages
        }
      }
    };
  },
  
  [FETCH_BOOKS_PAGE_FAILURE]: (state, { payload }) => {
    const { queryKey, pageIndex, requestId, error } = payload;
    
    if (!shouldProcessResponse(state, queryKey, requestId, pageIndex)) {
      return state;
    }
    
    const query = state.queries[queryKey];
    const page = query.pages[pageIndex];
    
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          pages: {
            ...query.pages,
            [pageIndex]: {
              ...page,
              status: 'failed',
              error: { message: error },
              receivedAt: Date.now()
            }
          }
        }
      }
    };
  },
  
  // Query Management Actions
  [SET_BOOKS_ACTIVE_QUERY]: (state, { payload }) => {
    const { queryKey, queryParams } = typeof payload === 'string' ? { queryKey: payload, queryParams: {} } : payload;
    
    // Create query if it doesn't exist
    if (!state.queries[queryKey]) {
      return {
        ...state,
        queries: {
          ...state.queries,
          [queryKey]: createEmptyQuery(state.pageSize, queryParams)
        },
        activeQueryKey: queryKey
      };
    }
    
    // Update existing query with new parameters
    const existingQuery = state.queries[queryKey];
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...existingQuery,
          sortKey: queryParams?.sortKey || existingQuery.sortKey,
          sortDirection: queryParams?.sortDirection || existingQuery.sortDirection,
          filters: queryParams?.filters || existingQuery.filters
        }
      },
      activeQueryKey: queryKey
    };
  },
  
  [INVALIDATE_BOOKS_QUERY]: (state, { payload }) => {
    const queryKey = payload;
    const query = state.queries[queryKey];
    
    if (!query) {
      return state;
    }
    
    return {
      ...state,
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          version: query.version + 1,
          pages: {},
          latestRequests: {},
          buckets: {
            ...query.buckets,
            status: 'idle',
            requestId: null
          }
        }
      }
    };
  },
  
  [CLEAR_BOOKS_QUERIES]: (state, { payload }) => {
    const { clearEntities = false } = payload || {};
    
    return {
      ...state,
      entities: clearEntities ? {} : state.entities,
      queries: {},
      activeQueryKey: null
    };
  },

  // Book edits and deletes (editor saves, monitor toggles, SignalR) only update the `books`
  // section. Mirror edits into loaded entities so rows update now, and record the change so
  // paged views re-fetch for filter, sort and delete changes.
  [UPDATE_ITEM]: (state, { payload }) => {
    if (!state.activeQueryKey || payload.section !== 'books') {
      return state;
    }

    const {
      section,
      updateOnly,
      ...changes
    } = payload;

    const existing = state.entities[payload.id];
    const entities = existing ?
      { ...state.entities, [payload.id]: { ...existing, ...changes } } :
      state.entities;

    return {
      ...state,
      entities,
      changeVersion: state.changeVersion + 1
    };
  },

  [REMOVE_ITEM]: (state, { payload }) => {
    if (!state.activeQueryKey || payload.section !== 'books') {
      return state;
    }

    return {
      ...state,
      changeVersion: state.changeVersion + 1
    };
  },

  [RETAIN_BOOK_PAGES]: (state, { payload }) => {
    const { queryKey, firstPage, lastPage, refresh } = payload;
    const query = state.queries[queryKey];
    if (!query) {
      return state;
    }

    const pages = {};
    const latestRequests = {};
    Object.entries(query.pages).forEach(([index, page]) => {
      if (index >= firstPage && index <= lastPage) {
        pages[index] = refresh ? { ...page, status: 'stale' } : page;
        latestRequests[index] = query.latestRequests[index];
      }
    });

    return {
      ...state,
      entities: entitiesForPages(pages, state.entities),
      queries: {
        ...state.queries,
        [queryKey]: {
          ...query,
          pages,
          latestRequests,
          membershipRevision: (query.membershipRevision || 0) + (refresh ? 1 : 0),
          buckets: refresh ? { ...query.buckets, status: 'idle' } : query.buckets
        }
      }
    };
  },

  [ABORT_ALL_BOOK_REQUESTS]: (state, { payload }) => {
    const { affectedRequests = [] } = payload;
    
    // If no affected requests, nothing to reset
    if (affectedRequests.length === 0) {
      return state;
    }
    
    const newQueries = { ...state.queries };
    
    // Reset loading states for each affected request
    affectedRequests.forEach(({ type, queryKey, pageIndex, requestId }) => {
      const query = newQueries[queryKey];
      if (!query) return;
      
      if (type === 'buckets') {
        // Reset bucket loading state if it matches the request ID
        if (query.buckets?.requestId === requestId && query.buckets?.status === 'loading') {
          newQueries[queryKey] = {
            ...query,
            buckets: {
              ...query.buckets,
              status: 'idle',
              requestId: null,
              error: null
            }
          };
        }
      } else if (type === 'page' && pageIndex !== null) {
        // Reset page loading state if it matches the request ID
        const page = query.pages?.[pageIndex];
        if (page?.requestId === requestId && page?.status === 'loading') {
          newQueries[queryKey] = {
            ...newQueries[queryKey], // Use updated query in case buckets were modified above
            pages: {
              ...newQueries[queryKey].pages,
              [pageIndex]: {
                ...page,
                status: 'idle',
                requestId: null,
                error: null
              }
            },
            latestRequests: {
              ...newQueries[queryKey].latestRequests,
              [pageIndex]: null
            }
          };
        }
      }
    });
    
    return {
      ...state,
      queries: newQueries
    };
  }
};

//
// Reducer
//

export default handleActions(actionHandlers, initialState);
