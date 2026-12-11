import { createSelector } from 'reselect';
import { isBookSearchEligible } from 'Utilities/Author/getAuthorStatisticsForMediaType';
import createBooksClientSideCollectionSelector, { selectBookIndexCollection } from './createBooksClientSideCollectionSelector';

function createBookClientSideCollectionItemsSelector(uiSection) {
  return createSelector(
    uiSection === 'bookIndex' ? selectBookIndexCollection : createBooksClientSideCollectionSelector(uiSection),
    (books) => {
      const items = books.items.map((s) => {
        const {
          id,
          title,
          authorTitle,
          filingTitle,
          filingAuthorName,
          filingBucket,
          filingAuthorBucket
        } = s;

        return {
          id,
          title,
          authorTitle,
          filingTitle,
          filingAuthorName,
          filingBucket,
          filingAuthorBucket,
          isSearchEligible: isBookSearchEligible(s)
        };
      });

      return {
        ...books,
        items
      };
    }
  );
}

export default createBookClientSideCollectionItemsSelector;
