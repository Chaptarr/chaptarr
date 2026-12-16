import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import { selectBookIndexCollection } from 'Store/Selectors/createBooksClientSideCollectionSelector';
import BookIndexFooter from './BookIndexFooter';
import getBookIndexQuery from './getBookIndexQuery';

function buildClientSideFooterStatistics(book) {
  const authorIds = new Set();
  let monitoredBooks = 0;
  let fileCount = 0;
  let totalFileSize = 0;

  book.forEach((item) => {
    if (item.authorId > 0) {
      authorIds.add(item.authorId);
    }

    if (item.monitored) {
      monitoredBooks += 1;
    }

    const statistics = item.statistics || {};
    fileCount += statistics.bookFileCount || 0;
    totalFileSize += statistics.sizeOnDisk || 0;
  });

  return {
    totalBooks: book.length,
    monitoredBooks,
    fileCount,
    totalFileSize,
    authorCount: authorIds.size
  };
}

function createMapStateToProps() {
  const selectClientFooter = createSelector(selectBookIndexCollection, (books) => ({
    statistics: buildClientSideFooterStatistics(books.items),
    isFetchingStatistics: false
  }));

  return (state) => {
    const { queryKey, useClientSideBooks } = getBookIndexQuery(state.bookIndex, state.app.selectedMediaType);
    if (useClientSideBooks) {
      return selectClientFooter(state);
    }

    const query = state.bookInfiniteScroll?.queries?.[queryKey];
    return {
      statistics: query?.footerStatistics,
      isFetchingStatistics: !query?.footerStatistics && query?.buckets?.status !== 'failed'
    };
  };
}

export default connect(createMapStateToProps)(BookIndexFooter);
