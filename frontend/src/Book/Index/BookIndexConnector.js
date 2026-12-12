import _ from 'lodash';
/* eslint max-params: 0 */
import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import * as commandNames from 'Commands/commandNames';
import withScrollPosition from 'Components/withScrollPosition';
import { setSelectedMediaType } from 'Store/Actions/appActions';
import { clearBooks, fetchBooks } from 'Store/Actions/bookActions';
import { saveBookEditor, setBookFilter, setBookSort, setBookTableOption, setBookView } from 'Store/Actions/bookIndexActions';
import * as bookInfiniteScrollActions from 'Store/Actions/bookInfiniteScrollActions';
import { executeCommand } from 'Store/Actions/commandActions';
import scrollPositions from 'Store/scrollPositions';
import createBookClientSideCollectionItemsSelector from 'Store/Selectors/createBookClientSideCollectionItemsSelector';
import createCommandExecutingSelector from 'Store/Selectors/createCommandExecutingSelector';
import createCustomFiltersSelector from 'Store/Selectors/createCustomFiltersSelector';
import createDimensionsSelector from 'Store/Selectors/createDimensionsSelector';
import getBookColumnsForMediaType from 'Utilities/Book/getBookColumnsForMediaType';
import { bookLibraryRefreshReasons, registerPagePopulator, unregisterPagePopulator } from 'Utilities/pagePopulator';
import BookIndex from './BookIndex';
import getBookIndexQuery, { isServerSideBookIndexFilter } from './getBookIndexQuery';

function createMapStateToProps() {
  const selectClientItems = createBookClientSideCollectionItemsSelector('bookIndex');
  const selectIndexSettings = createSelector(
    (state) => state.books,
    (state) => state.bookIndex,
    createCustomFiltersSelector('books', 'bookIndex'),
    (books, index, customFilters) => ({ ...books, ...index, customFilters, totalItems: 0 })
  );

  // Only custom filters need the full collection and its client-side sort.
  return createSelector(
    (state) => (isServerSideBookIndexFilter(state.bookIndex.selectedFilterKey) ? selectIndexSettings(state) : selectClientItems(state)),
    createCommandExecutingSelector(commandNames.BULK_REFRESH_AUTHOR),
    createCommandExecutingSelector(commandNames.BULK_REFRESH_BOOK),
    createCommandExecutingSelector(commandNames.RSS_SYNC),
    createCommandExecutingSelector(commandNames.CUTOFF_UNMET_BOOK_SEARCH),
    createCommandExecutingSelector(commandNames.MISSING_BOOK_SEARCH),
    createDimensionsSelector(),
    (state) => state.app.selectedMediaType,
    (state) => state.bookInfiniteScroll,
    (
      book,
      isRefreshingAuthorCommand,
      isRefreshingBookCommand,
      isRssSyncExecuting,
      isCutoffBooksSearch,
      isMissingBooksSearch,
      dimensionsState,
      selectedMediaType,
      bookInfiniteScroll
    ) => {
      const isRefreshingBook = isRefreshingBookCommand || isRefreshingAuthorCommand;
      const mediaType = selectedMediaType || 'audiobook';
      const {
        queryKey: bookQueryKey,
        queryParams: bookQueryParams,
        useClientSideBooks
      } = getBookIndexQuery(book, mediaType);
      const bookBuckets = bookInfiniteScroll?.queries?.[bookQueryKey]?.buckets;
      const bookTotalCount = bookInfiniteScroll?.queries?.[bookQueryKey]?.totalCount;
      const pages = bookInfiniteScroll?.queries?.[bookQueryKey]?.pages;
      const items = useClientSideBooks ? book.items : [];
      if (!useClientSideBooks && pages) {
        const seen = new Set();
        Object.entries(pages).forEach(([pageIndex, page]) => {
          page.ids.forEach((id, offset) => {
            if (!seen.has(id)) {
              items.push({ id, index: Number(pageIndex) * bookInfiniteScroll.pageSize + offset });
              seen.add(id);
            }
          });
        });
      }

      return {
        ...book,
        columns: getBookColumnsForMediaType(book.columns, mediaType),
        sortKey: bookQueryParams.sortKey,
        items,
        isRefreshingBook,
        isRssSyncExecuting,
        isSearching: isCutoffBooksSearch || isMissingBooksSearch,
        isSmallScreen: dimensionsState.isSmallScreen,
        selectedMediaType: mediaType,
        bookQueryKey,
        bookQueryParams,
        bookBuckets,
        bookTotalCount,
        bookMembershipRevision: bookInfiniteScroll?.queries?.[bookQueryKey]?.membershipRevision,
        useClientSideBooks
      };
    }
  );
}

function createMapDispatchToProps(dispatch, props) {
  return {
    onTableOptionChange(payload) {
      dispatch(setBookTableOption(payload));
    },

    onSortSelect(sortKey) {
      dispatch(setBookSort({ sortKey }));
    },

    onFilterSelect(selectedFilterKey) {
      dispatch(setBookFilter({ selectedFilterKey }));
    },

    dispatchSetBookView(view) {
      dispatch(setBookView({ view }));
    },

    dispatchSaveBookEditor(payload) {
      dispatch(saveBookEditor(payload));
    },

    onRefreshBookPress(items) {
      dispatch(executeCommand({
        name: commandNames.BULK_REFRESH_BOOK,
        bookIds: items
      }));
    },

    onRssSyncPress() {
      dispatch(executeCommand({
        name: commandNames.RSS_SYNC
      }));
    },

    onSearchPress(items, monitoredOnly) {
      dispatch(executeCommand({
        name: commandNames.BOOK_SEARCH,
        bookIds: items,
        monitoredOnly
      }));
    },

    dispatchFetchBooks(params = {}) {
      return dispatch(fetchBooks(params));
    },

    onFetchBookIds(queryKey, queryParams, extraParams) {
      return dispatch(bookInfiniteScrollActions.fetchBookIds({ queryKey, queryParams, extraParams }));
    },

    onMediaTypeChange(mediaType) {
      // Update global selected media type
      dispatch(setSelectedMediaType({ mediaType }));

      // Clear existing books to prevent transient mixing
      dispatch(clearBooks());
    }
  };
}

class BookIndexConnector extends Component {

  //
  // Lifecycle

  componentDidMount() {
    this.updateClientPopulator();
    this.fetchClientBooks();
  }

  componentDidUpdate(prevProps) {
    if (prevProps.selectedMediaType !== this.props.selectedMediaType || prevProps.useClientSideBooks !== this.props.useClientSideBooks) {
      this.abortClientBooks?.();
      this.updateClientPopulator();
      this.fetchClientBooks();
    }
  }

  componentWillUnmount() {
    unregisterPagePopulator(this.refreshClientBooks);
    this.refreshClientBooks.cancel();
    this.abortClientBooks?.();
  }

  refreshClientBooks = _.debounce(() => this.fetchClientBooks(), 500);

  updateClientPopulator() {
    unregisterPagePopulator(this.refreshClientBooks);
    this.refreshClientBooks.cancel();
    if (this.props.useClientSideBooks) {
      registerPagePopulator(this.refreshClientBooks, bookLibraryRefreshReasons);
    }
  }

  fetchClientBooks() {
    this.abortClientBooks = this.props.useClientSideBooks ?
      this.props.dispatchFetchBooks({ mediaType: this.props.selectedMediaType, preserveLiveChanges: true }) : null;
  }

  //
  // Listeners

  onViewSelect = (view) => {
    this.props.dispatchSetBookView(view);
  };

  onSaveSelected = (payload) => {
    this.props.dispatchSaveBookEditor(payload);
  };

  onScroll = ({ scrollTop }) => {
    scrollPositions.bookIndex = scrollTop;
  };

  //
  // Render

  render() {
    return (
      <BookIndex
        {...this.props}
        onViewSelect={this.onViewSelect}
        onScroll={this.onScroll}
        onSaveSelected={this.onSaveSelected}
      />
    );
  }
}

BookIndexConnector.propTypes = {
  isSmallScreen: PropTypes.bool.isRequired,
  view: PropTypes.string.isRequired,
  isPopulated: PropTypes.bool.isRequired,
  selectedMediaType: PropTypes.oneOf(['audiobook', 'ebook']).isRequired,
  useClientSideBooks: PropTypes.bool.isRequired,
  bookTotalCount: PropTypes.number,
  dispatchSetBookView: PropTypes.func.isRequired,
  dispatchSaveBookEditor: PropTypes.func.isRequired,
  dispatchFetchBooks: PropTypes.func.isRequired,
  onFetchBookIds: PropTypes.func.isRequired,
  onMediaTypeChange: PropTypes.func.isRequired
};

export default withScrollPosition(
  connect(createMapStateToProps, createMapDispatchToProps)(BookIndexConnector),
  'bookIndex'
);
