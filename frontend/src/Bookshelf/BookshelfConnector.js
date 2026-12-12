import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import { setSelectedMediaType } from 'Store/Actions/appActions';
import { clearBookshelf, fetchBookshelfAuthors, refreshBookshelf, saveBookshelf, setBookshelfFilter, setBookshelfSort } from 'Store/Actions/bookshelfActions';
import createAuthorClientSideCollectionItemsSelector from 'Store/Selectors/createAuthorClientSideCollectionItemsSelector';
import createDimensionsSelector from 'Store/Selectors/createDimensionsSelector';
import { bookLibraryRefreshReasons, registerPagePopulator, unregisterPagePopulator } from 'Utilities/pagePopulator';
import Bookshelf from './Bookshelf';

function createMapStateToProps() {
  return createSelector(
    (state) => state.bookshelf,
    (state) => state.app.selectedMediaType || 'audiobook',
    createAuthorClientSideCollectionItemsSelector('bookshelf'),
    createDimensionsSelector(),
    (bookshelf, selectedMediaType, author, dimensionsState) => {
      const { authorBookCounts } = bookshelf;
      const isPopulated = bookshelf.isPopulated && bookshelf.authorBookCountsMediaType === selectedMediaType && author.isPopulated;
      const isFetching = author.isFetching || bookshelf.isFetching;
      const items = author.items.filter((item) => authorBookCounts.hasOwnProperty(item.id));

      let bookCount = 0;
      items.forEach((item) => {
        bookCount += authorBookCounts[item.id];
      });

      return {
        ...author,
        items,
        totalItems: Object.keys(authorBookCounts).length,
        isPopulated,
        isFetching,
        error: author.error || bookshelf.error,
        canRetryCounts: !!bookshelf.error,
        changeVersion: bookshelf.changeVersion,
        bookCount,
        selectedMediaType,
        isSmallScreen: dimensionsState.isSmallScreen
      };
    }
  );
}

const mapDispatchToProps = {
  setBookshelfSort,
  setBookshelfFilter,
  setSelectedMediaType,
  clearBookshelf,
  fetchBookshelfAuthors,
  refreshBookshelf,
  saveBookshelf
};

class BookshelfConnector extends Component {

  //
  // Lifecycle

  componentDidMount() {
    registerPagePopulator(this.onLibraryChanged, bookLibraryRefreshReasons);
    this.props.clearBookshelf();
    this.fetchAuthorBookCounts();
  }

  componentDidUpdate(prevProps) {
    if (prevProps.selectedMediaType !== this.props.selectedMediaType) {
      this.props.clearBookshelf();
      this.fetchAuthorBookCounts();
    } else if (prevProps.changeVersion !== this.props.changeVersion) {
      this.props.refreshBookshelf({ mediaType: this.props.selectedMediaType });
    }
  }

  componentWillUnmount() {
    unregisterPagePopulator(this.onLibraryChanged);
    this.props.clearBookshelf();
  }

  onLibraryChanged = (authorId) => {
    this.props.refreshBookshelf({ mediaType: this.props.selectedMediaType, authorId, refreshAll: !authorId });
  };

  fetchAuthorBookCounts = () => {
    this.props.fetchBookshelfAuthors({
      mediaType: this.props.selectedMediaType
    });
  };

  //
  // Listeners

  onSortPress = (sortKey) => {
    this.props.setBookshelfSort({ sortKey });
  };

  onFilterSelect = (selectedFilterKey) => {
    this.props.setBookshelfFilter({ selectedFilterKey });
  };

  onMediaTypeChange = (mediaType) => {
    this.props.setSelectedMediaType({ mediaType });
  };

  onUpdateSelectedPress = (payload) => {
    this.props.saveBookshelf(payload);
  };

  //
  // Render

  render() {
    return (
      <Bookshelf
        {...this.props}
        onRetryCounts={this.props.canRetryCounts ? this.fetchAuthorBookCounts : undefined}
        onSortPress={this.onSortPress}
        onFilterSelect={this.onFilterSelect}
        onMediaTypeChange={this.onMediaTypeChange}
        onUpdateSelectedPress={this.onUpdateSelectedPress}
      />
    );
  }
}

BookshelfConnector.propTypes = {
  canRetryCounts: PropTypes.bool.isRequired,
  changeVersion: PropTypes.number.isRequired,
  selectedMediaType: PropTypes.oneOf(['audiobook', 'ebook']).isRequired,
  setBookshelfSort: PropTypes.func.isRequired,
  setBookshelfFilter: PropTypes.func.isRequired,
  setSelectedMediaType: PropTypes.func.isRequired,
  clearBookshelf: PropTypes.func.isRequired,
  fetchBookshelfAuthors: PropTypes.func.isRequired,
  refreshBookshelf: PropTypes.func.isRequired,
  saveBookshelf: PropTypes.func.isRequired
};

export default connect(createMapStateToProps, mapDispatchToProps)(BookshelfConnector);
