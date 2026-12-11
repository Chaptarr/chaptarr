import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import { setBookSort } from 'Store/Actions/bookIndexActions';
import getBookColumnsForMediaType from 'Utilities/Book/getBookColumnsForMediaType';
import BookIndexTable from './BookIndexTable';

function createMapStateToProps() {
  return createSelector(
    (state) => state.app.dimensions,
    (state) => state.bookIndex.tableOptions,
    (state) => state.bookIndex.columns,
    (state, props) => props.selectedMediaType,
    (dimensions, tableOptions, columns, mediaType) => {
      return {
        isSmallScreen: dimensions.isSmallScreen,
        showBanners: tableOptions.showBanners,
        columns: getBookColumnsForMediaType(columns, mediaType)
      };
    }
  );
}

function createMapDispatchToProps(dispatch, props) {
  return {
    onSortPress(sortKey) {
      dispatch(setBookSort({ sortKey }));
    }
  };
}

export default connect(createMapStateToProps, createMapDispatchToProps)(BookIndexTable);
