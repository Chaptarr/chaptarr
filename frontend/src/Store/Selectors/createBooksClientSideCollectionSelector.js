import _ from 'lodash';
import { createSelector } from 'reselect';
import filterCollection from 'Utilities/Array/filterCollection';
import sortCollection from 'Utilities/Array/sortCollection';
import { getBookSortKeyForMediaType } from 'Utilities/Book/getBookColumnsForMediaType';
import getBookFilingKey from 'Utilities/Book/getBookFilingKey';
import createCustomFiltersSelector from './createCustomFiltersSelector';

function createBooksClientSideCollectionSelector(uiSection) {
  return createSelector(
    (state) => _.get(state, 'books'),
    (state) => _.get(state, 'authors'),
    (state) => _.get(state, uiSection),
    (state) => state.settings?.qualityProfiles?.items,
    createCustomFiltersSelector('books', uiSection),
    (state) => state.app.selectedMediaType,
    (bookState, authorState, uiSectionState = {}, qualityProfiles, customFilters, mediaType) => {
      const state = Object.assign({}, bookState, uiSectionState, { customFilters });
      state.sortKey = getBookSortKeyForMediaType(state.sortKey, mediaType);

      const profileNames = new Map((qualityProfiles || []).map((profile) => [profile.id, profile.name]));
      const scopedItems = uiSection === 'bookIndex' && mediaType ? state.items.filter((book) => book.mediaType === mediaType) : state.items;
      const books = scopedItems.map((book) => {
        const author = authorState.items[authorState.itemMap[book.authorId]] || book.author || {};
        const profileId = book.mediaType === 'ebook' ? author.ebookQualityProfileId : author.audiobookQualityProfileId;
        return { ...book, author, qualityProfileName: profileNames.get(profileId) || '' };
      });

      const filtered = filterCollection(books, state);
      const alphabetical = uiSection === 'bookIndex' && ['title', 'cleanTitle', 'authorTitle'].includes(state.sortKey);
      let sorted = filtered;
      if (alphabetical) {
        const keys = [(book) => getBookFilingKey(book, state.sortKey)];
        const directions = [state.sortDirection === 'ascending' ? 'asc' : 'desc'];
        if (state.sortKey === 'authorTitle') {
          keys.push((book) => getBookFilingKey(book, 'title'));
          directions.push('asc');
        }
        sorted = _.orderBy(filtered, [...keys, 'id'], [...directions, 'asc']);
      } else {
        sorted = sortCollection(filtered, state, uiSection === 'bookIndex');
      }

      return {
        ...bookState,
        ...uiSectionState,
        customFilters,
        isFetching: bookState.isFetching || authorState.isFetching,
        isPopulated: bookState.isPopulated && authorState.isPopulated,
        error: bookState.error || authorState.error,
        items: sorted,
        totalItems: scopedItems.length
      };
    }
  );
}

export const selectBookIndexCollection = createBooksClientSideCollectionSelector('bookIndex');

export default createBooksClientSideCollectionSelector;
