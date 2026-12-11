import _ from 'lodash';
import { preserveNarratorColumn } from 'Utilities/Book/getBookColumnsForMediaType';
import getSectionState from 'Utilities/State/getSectionState';
import updateSectionState from 'Utilities/State/updateSectionState';

const whitelistedProperties = [
  'pageSize',
  'columns',
  'tableOptions'
];

function createSetTableOptionReducer(section) {
  return (state, { payload }) => {
    const previous = getSectionState(state, section);
    const options = _.pick(payload, whitelistedProperties);
    if (options.columns) {
      options.columns = preserveNarratorColumn(previous.columns, options.columns);
    }

    const newState = Object.assign(previous, options);

    return updateSectionState(state, section, newState);
  };
}

export default createSetTableOptionReducer;
