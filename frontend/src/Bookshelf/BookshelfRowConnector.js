import _ from 'lodash';
import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { connect, shallowEqual } from 'react-redux';
import { createSelector } from 'reselect';
import { toggleBooksMonitored } from 'Store/Actions/bookActions';
import { fetchBookshelfBooks, getBookshelfBookKey, registerBookshelfRow, withoutDeletedBooks } from 'Store/Actions/bookshelfActions';
import createAuthorSelector from 'Store/Selectors/createAuthorSelector';
import BookshelfRow from './BookshelfRow';

const emptyBooks = [];

function rowKey(props) {
  return getBookshelfBookKey(props.selectedMediaType, props.authorId);
}

function createMapStateToProps() {
  const sortedBooks = createSelector(
    (state, props) => state.bookshelf.booksByKey[rowKey(props)] || emptyBooks,
    (books) => _.orderBy(books, 'releaseDate', 'desc')
  );

  const visibleBooks = createSelector(
    sortedBooks,
    (state) => state.bookshelf.deletedBookIds,
    withoutDeletedBooks,
    // Deletions in other rows must not trigger another height measurement.
    { memoizeOptions: { resultEqualityCheck: shallowEqual } }
  );

  return createSelector(
    createAuthorSelector(),
    visibleBooks,
    (state) => state.bookshelf.bookLoadGeneration,
    (state, props) => state.bookshelf.loadedBookKeys[rowKey(props)] === true,
    (state, props) => state.bookshelf.errorsByBookKey[rowKey(props)],
    (state, props) => state.bookshelf.savingBookIdsByKey[rowKey(props)],
    (author, books, bookLoadGeneration, isBooksLoaded, loadError, savingBookIds) => {
      return {
        ...author,
        authorId: author.id,
        authorName: author.authorName,
        status: author.status,
        books,
        savingBookIds,
        bookLoadGeneration,
        isBooksLoaded,
        loadError
      };
    }
  );
}

const mapDispatchToProps = {
  toggleBooksMonitored,
  fetchBookshelfBooks
};

class BookshelfRowConnector extends Component {

  //
  // Lifecycle

  componentDidMount() {
    this.unregisterRow = registerBookshelfRow(rowKey(this.props));
    this.fetchBooksIfNeeded();
    if (this.props.isBooksLoaded) {
      this.props.onMeasure();
    }
  }

  componentDidUpdate(prevProps) {
    const { books, isBooksLoaded, loadError, onMeasure } = this.props;
    if (prevProps.isBooksLoaded !== isBooksLoaded || prevProps.loadError !== loadError ||
        prevProps.books !== books) {
      onMeasure();
    }
    this.fetchBooksIfNeeded();
  }

  componentWillUnmount() {
    this.unregisterRow();
  }

  fetchBooksIfNeeded() {
    if (!this.props.isBooksLoaded && !this.props.loadError) {
      this.onFetchBooks();
    }
  }

  onFetchBooks = () => {
    this.props.fetchBookshelfBooks({
      authorId: this.props.authorId,
      mediaType: this.props.selectedMediaType
    });
  };

  //
  // Listeners

  onBookMonitoredPress = (bookId, monitored) => {
    const bookIds = [bookId];
    this.props.toggleBooksMonitored({
      bookIds,
      monitored,
      bookEntity: `bookshelf.${rowKey(this.props)}`
    });
  };

  //
  // Render

  render() {
    return (
      <BookshelfRow
        {...this.props}
        onBookMonitoredPress={this.onBookMonitoredPress}
        onRetry={this.onFetchBooks}
      />
    );
  }
}

BookshelfRowConnector.propTypes = {
  authorId: PropTypes.number.isRequired,
  selectedMediaType: PropTypes.oneOf(['audiobook', 'ebook']).isRequired,
  isBooksLoaded: PropTypes.bool.isRequired,
  loadError: PropTypes.object,
  books: PropTypes.arrayOf(PropTypes.object).isRequired,
  bookLoadGeneration: PropTypes.number.isRequired,
  onMeasure: PropTypes.func.isRequired,
  toggleBooksMonitored: PropTypes.func.isRequired,
  fetchBookshelfBooks: PropTypes.func.isRequired
};

export default connect(createMapStateToProps, mapDispatchToProps)(BookshelfRowConnector);
