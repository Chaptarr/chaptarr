import _ from 'lodash';
import { sortDirections } from 'Helpers/Props';

function getSortClause(sortKey, sortDirection, sortPredicates, selectedMediaType) {
  if (sortPredicates && sortPredicates.hasOwnProperty(sortKey)) {
    return function(item) {
      return sortPredicates[sortKey](item, sortDirection, selectedMediaType);
    };
  }

  return function(item) {
    return item[sortKey];
  };
}

function sortCollection(items, state, tieBreakById = false) {
  const {
    sortKey,
    sortDirection,
    sortPredicates,
    secondarySortKey,
    secondarySortDirection
  } = state;

  const clauses = [];
  const orders = [];

  clauses.push(getSortClause(sortKey, sortDirection, sortPredicates, state.selectedMediaType));
  orders.push(sortDirection === sortDirections.ASCENDING ? 'asc' : 'desc');

  if (secondarySortKey &&
        secondarySortDirection &&
        (sortKey !== secondarySortKey ||
         sortDirection !== secondarySortDirection)) {
    clauses.push(getSortClause(secondarySortKey, secondarySortDirection, sortPredicates, state.selectedMediaType));
    orders.push(secondarySortDirection === sortDirections.ASCENDING ? 'asc' : 'desc');
  }

  if (tieBreakById && sortKey !== 'id' && secondarySortKey !== 'id') {
    clauses.push('id');
    orders.push('asc');
  }

  return _.orderBy(items, clauses, orders);
}

export default sortCollection;
