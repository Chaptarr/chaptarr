import _ from 'lodash';
import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import { bulkDeleteBook } from 'Store/Actions/bookIndexActions';
import getBookFilingKey from 'Utilities/Book/getBookFilingKey';
import DeleteBookModalContent from './DeleteBookModalContent';

function createMapStateToProps() {
  return createSelector(
    (state, { bookIds }) => bookIds,
    (state) => state.books,
    (state) => state.bookInfiniteScroll?.entities,
    (state) => state.bookIndex,
    (bookIds, books, entities, { isDeleting, deleteError }) => {
      const selectedBook = bookIds.map((id) => entities?.[id] ?? books.items[books.itemMap?.[id]]).filter(Boolean);

      const sortedBook = _.orderBy(selectedBook, [(item) => getBookFilingKey(item, 'title'), 'id'], ['asc', 'asc']);

      const book = _.map(sortedBook, (s) => {
        return {
          id: s.id,
          title: s.title,
          path: s.path
        };
      });

      return {
        selectedCount: bookIds.length,
        isDeleting,
        deleteError,
        book,
        bookIds
      };
    }
  );
}

function createMapDispatchToProps(dispatch, props) {
  return {
    onDeleteSelectedPress(deleteFiles, addImportListExclusion) {
      dispatch(bulkDeleteBook({
        bookIds: props.bookIds,
        deleteFiles,
        addImportListExclusion
      })).done(() => props.onModalClose());
    }
  };
}

export default connect(createMapStateToProps, createMapDispatchToProps)(DeleteBookModalContent);
