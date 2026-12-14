import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import createClientSideCollectionSelector from 'Store/Selectors/createClientSideCollectionSelector';
import createDeepEqualSelector from 'Store/Selectors/createDeepEqualSelector';
import { getAuthorMediaTypeMonitoringStatus, isAuthorMonitoredForSelection } from 'Utilities/Author/getAuthorMediaTypeMonitoringStatus';
import { filterAuthorsByMediaType } from 'Utilities/Author/getAuthorMediaTypeRootFolderStatus';
import { getAuthorStatisticsForMediaType } from 'Utilities/Author/getAuthorStatisticsForMediaType';
import AuthorIndexFooter from './AuthorIndexFooter';

function createUnoptimizedSelector() {
  return createSelector(
    createClientSideCollectionSelector('authors', 'authorIndex'),
    (state, ownProps) => ownProps && ownProps.selectedMediaType,
    (authors, selectedMediaTypeProp) => {
      const selectedMediaType = selectedMediaTypeProp || 'all';

      return {
        items: filterAuthorsByMediaType(authors.items, selectedMediaType)
          .map((author) => {
            return {
              id: author.id,
              monitored: isAuthorMonitoredForSelection(author, selectedMediaType),
              audiobookMonitoring: getAuthorMediaTypeMonitoringStatus(author, 'audiobook'),
              ebookMonitoring: getAuthorMediaTypeMonitoringStatus(author, 'ebook'),
              status: author.status,
              statistics: getAuthorStatisticsForMediaType(author, selectedMediaType)
            };
          }),
        mediaType: selectedMediaType
      };
    }
  );
}

function createAuthorSelector() {
  return createDeepEqualSelector(
    createUnoptimizedSelector(),
    (data) => data
  );
}

function createMapStateToProps() {
  return createSelector(
    createAuthorSelector(),
    (data) => {
      return {
        author: data.items,
        mediaType: data.mediaType || 'all'
      };
    }
  );
}

export default connect(createMapStateToProps)(AuthorIndexFooter);
