import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import { setBookOverviewOption } from 'Store/Actions/bookIndexActions';
import BookIndexOverviewOptionsModalContent from './BookIndexOverviewOptionsModalContent';

function createMapStateToProps() {
  return createSelector(
    (state) => state.bookIndex,
    (bookIndex) => {
      return bookIndex.overviewOptions;
    }
  );
}

function createMapDispatchToProps(dispatch, props) {
  return {
    onChangeOverviewOption(payload) {
      dispatch(setBookOverviewOption(payload));
    }
  };
}

export default connect(createMapStateToProps, createMapDispatchToProps)(BookIndexOverviewOptionsModalContent);
