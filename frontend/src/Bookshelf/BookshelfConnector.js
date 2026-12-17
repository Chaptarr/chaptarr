import PropTypes from 'prop-types';
import React, { Component } from 'react';
import { connect } from 'react-redux';
import { createSelector, createStructuredSelector } from 'reselect';
import { setSelectedMediaType } from 'Store/Actions/appActions';
import { clearBookshelf, fetchBookshelfAuthors, refreshBookshelf, saveBookshelf, setBookshelfFilter, setBookshelfSort } from 'Store/Actions/bookshelfActions';
import createAuthorClientSideCollectionItemsSelector from 'Store/Selectors/createAuthorClientSideCollectionItemsSelector';
import createDimensionsSelector from 'Store/Selectors/createDimensionsSelector';
import { bookLibraryRefreshReasons, registerPagePopulator, unregisterPagePopulator } from 'Utilities/pagePopulator';
import Bookshelf from './Bookshelf';

function createMapStateToProps() {
  // Loading a row or deleting a book does not change the author sort or filters.
  const selectOptions = createStructuredSelector({
    selectedMediaType: (state) => state.bookshelf.selectedMediaType,
    selectedFilterKey: (state) => state.bookshelf.selectedFilterKey,
    filters: (state) => state.bookshelf.filters,
    filterPredicates: (state) => state.bookshelf.filterPredicates,
    sortKey: (state) => state.bookshelf.sortKey,
    sortDirection: (state) => state.bookshelf.sortDirection,
    secondarySortKey: (state) => state.bookshelf.secondarySortKey,
    secondarySortDirection: (state) => state.bookshelf.secondarySortDirection
  });
  const selectAuthors = createAuthorClientSideCollectionItemsSelector('bookshelf');
  const selectRows = createSelector(
    (state) => selectAuthors({ ...state, bookshelf: selectOptions(state) }),
    (state) => state.bookshelf.authorBookCounts,
    (author, counts) => {
      const items = author.items.filter((item) => counts.hasOwnProperty(item.id));
      const bookCount = items.reduce((sum, item) => sum + counts[item.id], 0);

      return { ...author, items, bookCount, totalItems: Object.keys(counts).length };
    }
  );

  return createSelector(
    (state) => state.bookshelf,
    (state) => state.app.selectedMediaType || 'audiobook',
    selectRows,
    createDimensionsSelector(),
    (bookshelf, selectedMediaType, rows, dimensionsState) => {
      return {
        ...rows,
        isPopulated: bookshelf.isPopulated && bookshelf.authorBookCountsMediaType === selectedMediaType,
        isFetching: bookshelf.isFetching,
        isSaving: bookshelf.isSaving,
        saveError: bookshelf.saveError,
        error: bookshelf.error,
        canRetryCounts: !!bookshelf.error,
        changeVersion: bookshelf.changeVersion,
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
