import _ from 'lodash';
import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import Alert from 'Components/Alert';
import Button from 'Components/Link/Button';
import { kinds } from 'Helpers/Props';
import * as bookInfiniteScrollActions from 'Store/Actions/bookInfiniteScrollActions';
import { bookLibraryRefreshReasons, registerPagePopulator, unregisterPagePopulator } from 'Utilities/pagePopulator';
import translate from 'Utilities/String/translate';
import getBookIndexQuery from './getBookIndexQuery';

// Wait for a burst of book changes (a bulk edit, an author refresh) to settle before re-fetching.
const REFRESH_DELAY_MS = 500;

// Gives a book index view (Posters, Table, Overview) server-paged books, so a large library is
// loaded a page at a time instead of all at once. The wrapped view reports which item indexes it
// rendered and gets back the row count, a lookup for loaded books, and a jump target.
function createMapStateToProps() {
  return createSelector(
    (state) => state.bookIndex,
    (state) => state.bookInfiniteScroll,
    (state) => state.app.selectedMediaType,
    (bookIndex, bookInfiniteScroll, selectedMediaType) => {
      const { queryKey, queryParams } = getBookIndexQuery(bookIndex, selectedMediaType);
      const query = bookInfiniteScroll.queries[queryKey] || {};

      return {
        queryKey,
        queryParams,
        totalCount: query.totalCount,
        pages: query.pages || {},
        buckets: query.buckets,
        entities: bookInfiniteScroll.entities || {},
        pageSize: bookInfiniteScroll.pageSize,
        queryVersion: query.version,
        changeVersion: bookInfiniteScroll.changeVersion
      };
    }
  );
}

const mapDispatchToProps = {
  dispatchSetActiveQuery: bookInfiniteScrollActions.setActiveQuery,
  dispatchClearQueries: bookInfiniteScrollActions.clearQueries,
  dispatchFetchBuckets: bookInfiniteScrollActions.fetchBookBuckets,
  dispatchFetchBooksForIndexRange: bookInfiniteScrollActions.fetchBooksForIndexRange,
  dispatchRefreshBooksQuery: bookInfiniteScrollActions.refreshBooksQuery,
  dispatchFetchBooksPage: bookInfiniteScrollActions.fetchBooksPage,
  dispatchAbortAllRequests: bookInfiniteScrollActions.abortAllRequests
};

function withInfiniteBooks(WrappedComponent) {
  class InfiniteBooks extends Component {

    //
    // Lifecycle

    constructor(props, context) {
      super(props, context);

      this.state = {
        scrollToIndex: null
      };

      this._renderedRange = null;
      this._refreshAfterChanges = _.debounce(this.refreshRenderedRange, REFRESH_DELAY_MS, { maxWait: 2000 });
    }

    componentDidMount() {
      registerPagePopulator(this.scheduleRefresh, [...bookLibraryRefreshReasons, 'bookFileUpdated', 'bookFileDeleted', 'bookFileSync']);
      this.startQuery();
    }

    componentDidUpdate(prevProps) {
      const {
        queryKey,
        buckets,
        jumpToCharacter,
        queryVersion,
        changeVersion
      } = this.props;

      if (prevProps.queryKey !== queryKey) {
        this._refreshAfterChanges.cancel();
        this._renderedRange = null;
        this._pendingJump = null;
        this.props.dispatchAbortAllRequests({ queryKey: prevProps.queryKey });
        this.props.dispatchClearQueries({ clearEntities: true });
        this.startQuery();
        return;
      }

      if (changeVersion !== prevProps.changeVersion || (prevProps.queryVersion != null && queryVersion !== prevProps.queryVersion)) {
        this.scheduleRefresh();
      }

      if (jumpToCharacter != null && jumpToCharacter !== prevProps.jumpToCharacter) {
        this._pendingJump = { letter: jumpToCharacter, staleRequestId: this._staleRequestId };
      }

      if (buckets?.status === 'failed') {
        this._pendingJump = null;
      } else if (this._pendingJump && buckets?.status === 'succeeded' && buckets.requestId !== this._pendingJump.staleRequestId) {
        const { letter } = this._pendingJump;
        this._pendingJump = null;
        this.jumpToCharacter(letter);
      }
    }

    componentWillUnmount() {
      unregisterPagePopulator(this.scheduleRefresh);
      this._refreshAfterChanges.cancel();
      this.props.dispatchAbortAllRequests();
      this.props.dispatchClearQueries({ clearEntities: true });
    }

    //
    // Control

    startQuery() {
      const {
        queryKey,
        queryParams,
        pageSize
      } = this.props;

      this.props.dispatchSetActiveQuery({ queryKey, queryParams });
      this.props.dispatchFetchBuckets({ queryKey });
      this.props.dispatchFetchBooksForIndexRange({
        queryKey,
        startIndex: 0,
        stopIndex: pageSize - 1
      });
    }

    scheduleRefresh = () => {
      // Positions are stale as soon as a change arrives, even before the debounced request starts.
      this._staleRequestId = this.props.buckets?.requestId;
      this._refreshAfterChanges();
    };

    refreshRenderedRange = () => {
      const {
        queryKey,
        pageSize
      } = this.props;

      const range = this._renderedRange || { startIndex: 0, stopIndex: pageSize - 1 };

      this.props.dispatchRefreshBooksQuery({
        queryKey,
        startIndex: range.startIndex,
        stopIndex: range.stopIndex
      });
    };

    jumpToCharacter(letter) {
      const target = this.props.buckets?.cumulativeIndexes[letter];
      if (target != null) {
        this.setState({ scrollToIndex: null }, () => this.setState({ scrollToIndex: target }));
      }
    }

    getBookAtIndex = (index) => {
      const {
        pages,
        entities,
        pageSize
      } = this.props;

      const page = pages[Math.floor(index / pageSize)];
      const id = page?.ids?.[index % pageSize];

      return id ? entities[id] : undefined;
    };

    //
    // Listeners

    onRowsRendered = ({ startIndex, stopIndex }) => {
      const { queryKey } = this.props;

      this._renderedRange = { startIndex, stopIndex };
      this.props.dispatchFetchBooksForIndexRange({ queryKey, startIndex, stopIndex });
    };

    onRetry = () => {
      const { queryKey, buckets, pages } = this.props;
      if (buckets?.status === 'failed') {
        this.props.dispatchFetchBuckets({ queryKey });
      }
      Object.entries(pages).forEach(([index, page]) => {
        if (page.status === 'failed') {
          this.props.dispatchFetchBooksPage({ queryKey, pageIndex: Number(index), retry: true });
        }
      });
    };

    //
    // Render

    render() {
      const {
        totalCount,
        jumpToCharacter,
        queryKey,
        queryParams,
        pages,
        buckets,
        entities,
        pageSize,
        changeVersion,
        queryVersion,
        dispatchSetActiveQuery,
        dispatchClearQueries,
        dispatchFetchBuckets,
        dispatchFetchBooksForIndexRange,
        dispatchRefreshBooksQuery,
        dispatchFetchBooksPage,
        dispatchAbortAllRequests,
        ...otherProps
      } = this.props;

      const hasError = buckets?.status === 'failed' || Object.values(pages).some((page) => page.status === 'failed');
      return (
        <>
          {hasError &&
            <Alert kind={kinds.DANGER} role="alert">
              {translate('NarratorDetailsUnableToLoadBooks')} <Button onPress={this.onRetry}>{translate('Retry')}</Button>
            </Alert>
          }
          <WrappedComponent
            {...otherProps}
            rowCount={totalCount ?? 0}
            getBookAtIndex={this.getBookAtIndex}
            dataVersion={entities}
            scrollToIndex={this.state.scrollToIndex}
            onRowsRendered={this.onRowsRendered}
          />
        </>
      );
    }
  }

  InfiniteBooks.propTypes = {
    jumpToCharacter: PropTypes.string,
    queryKey: PropTypes.string.isRequired,
    queryParams: PropTypes.object.isRequired,
    totalCount: PropTypes.number,
    pages: PropTypes.object.isRequired,
    buckets: PropTypes.object,
    entities: PropTypes.object.isRequired,
    pageSize: PropTypes.number.isRequired,
    changeVersion: PropTypes.number.isRequired,
    queryVersion: PropTypes.number,
    dispatchSetActiveQuery: PropTypes.func.isRequired,
    dispatchClearQueries: PropTypes.func.isRequired,
    dispatchFetchBuckets: PropTypes.func.isRequired,
    dispatchFetchBooksForIndexRange: PropTypes.func.isRequired,
    dispatchRefreshBooksQuery: PropTypes.func.isRequired,
    dispatchFetchBooksPage: PropTypes.func.isRequired,
    dispatchAbortAllRequests: PropTypes.func.isRequired
  };

  return connect(createMapStateToProps, mapDispatchToProps)(InfiniteBooks);
}

export default withInfiniteBooks;
