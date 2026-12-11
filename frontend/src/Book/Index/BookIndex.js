import PropTypes from 'prop-types';
import React, { Component } from 'react';
import MediaTypeToggle from 'Author/Details/MediaTypeToggle';
import NoAuthor from 'Author/NoAuthor';
import BookEditorFooter from 'Book/Editor/BookEditorFooter';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import ConfirmModal from 'Components/Modal/ConfirmModal';
import PageContent from 'Components/Page/PageContent';
import PageContentBody from 'Components/Page/PageContentBody';
import PageJumpBar from 'Components/Page/PageJumpBar';
import PageToolbar from 'Components/Page/Toolbar/PageToolbar';
import PageToolbarButton from 'Components/Page/Toolbar/PageToolbarButton';
import PageToolbarSection from 'Components/Page/Toolbar/PageToolbarSection';
import PageToolbarSeparator from 'Components/Page/Toolbar/PageToolbarSeparator';
import TableOptionsModalWrapper from 'Components/Table/TableOptions/TableOptionsModalWrapper';
import { align, icons, kinds, sortDirections } from 'Helpers/Props';
import { shouldConfirmSearch } from 'Utilities/Author/getAuthorStatisticsForMediaType';
import { getBookFilingBucket } from 'Utilities/Book/getBookFilingKey';
import getErrorMessage from 'Utilities/Object/getErrorMessage';
import hasDifferentItemsOrOrder from 'Utilities/Object/hasDifferentItemsOrOrder';
import translate from 'Utilities/String/translate';
import getSelectedIds from 'Utilities/Table/getSelectedIds';
import toggleSelected from 'Utilities/Table/toggleSelected';
import BookIndexFooterConnector from './BookIndexFooterConnector';
import BookIndexFilterMenu from './Menus/BookIndexFilterMenu';
import BookIndexSortMenu from './Menus/BookIndexSortMenu';
import BookIndexViewMenu from './Menus/BookIndexViewMenu';
import BookIndexOverviewsConnector from './Overview/BookIndexOverviewsConnector';
import BookIndexOverviewOptionsModal from './Overview/Options/BookIndexOverviewOptionsModal';
import BookIndexPostersConnector from './Posters/BookIndexPostersConnector';
import BookIndexPosterOptionsModal from './Posters/Options/BookIndexPosterOptionsModal';
import BookIndexTableConnector from './Table/BookIndexTableConnector';
import BookIndexTableOptionsConnector from './Table/BookIndexTableOptionsConnector';
import withInfiniteBooks from './withInfiniteBooks';
import styles from './BookIndex.css';

const PagedTable = withInfiniteBooks(BookIndexTableConnector);
const PagedOverviews = withInfiniteBooks(BookIndexOverviewsConnector);
const PagedPosters = withInfiniteBooks(BookIndexPostersConnector);

function getViewComponent(view, useClientSideBooks) {
  if (view === 'posters') {
    return useClientSideBooks ? BookIndexPostersConnector : PagedPosters;
  }

  if (view === 'overview') {
    return useClientSideBooks ? BookIndexOverviewsConnector : PagedOverviews;
  }

  return useClientSideBooks ? BookIndexTableConnector : PagedTable;
}

class BookIndex extends Component {

  //
  // Lifecycle

  constructor(props, context) {
    super(props, context);

    this.searchRequest = 0;
    this.selectionRequest = 0;
    this.pendingSelectionChanges = [];

    this.state = {
      scroller: null,
      jumpBarItems: { order: [] },
      jumpToCharacter: null,
      isPosterOptionsModalOpen: false,
      isOverviewOptionsModalOpen: false,
      isConfirmSearchModalOpen: false,
      pendingSearch: null,
      isFetchingSearchIds: false,
      searchError: null,
      isEditorActive: false,
      isSelectingAll: false,
      allSelected: false,
      allUnselected: false,
      lastToggled: null,
      selectedState: {}
    };
  }

  componentDidMount() {
    this.setJumpBarItems();
    this.setSelectedState();
  }

  componentDidUpdate(prevProps) {
    const {
      items,
      sortKey,
      sortDirection,
      view,
      selectedFilterKey,
      selectedMediaType,
      bookBuckets
    } = this.props;

    const itemsChanged = hasDifferentItemsOrOrder(prevProps.items, items);
    const bucketsChanged = prevProps.bookBuckets !== bookBuckets;

    const sortChanged = sortKey !== prevProps.sortKey || sortDirection !== prevProps.sortDirection;
    const viewChanged = view !== prevProps.view;
    const selectionScopeChanged = viewChanged ||
      selectedFilterKey !== prevProps.selectedFilterKey ||
      selectedMediaType !== prevProps.selectedMediaType;

    // Paged views use the server buckets for the entire filtered collection.
    // Avoid re-building it on every infinite scroll page load (itemsChanged).
    if (sortChanged ||
        viewChanged ||
        (this.props.useClientSideBooks ? itemsChanged : bucketsChanged)) {
      this.setJumpBarItems();
    }

    if (selectionScopeChanged || sortChanged) {
      this.searchRequest++;
      this.selectionRequest++;
      this.pendingSelectionChanges = [];
      this.setState({ pendingSearch: null, isConfirmSearchModalOpen: false, isFetchingSearchIds: false, isSelectingAll: false, searchError: null });
    }

    // Selection state must reflect the loaded items, especially during infinite scroll.
    if (selectionScopeChanged) {
      this.setSelectedState(true);
    } else if (!sortChanged && this.state.isEditorActive && !this.props.useClientSideBooks &&
               this.props.bookMembershipRevision > (prevProps.bookMembershipRevision || 0)) {
      this.revalidateSelection();
    } else if ((this.props.useClientSideBooks && (sortChanged || itemsChanged)) || prevProps.bookTotalCount !== this.props.bookTotalCount) {
      this.setSelectedState();
    }

    if (this.state.jumpToCharacter != null) {
      this.setState({ jumpToCharacter: null });
    }
  }

  componentWillUnmount() {
    this.searchRequest++;
    this.selectionRequest++;
  }

  //
  // Control

  setScrollerRef = (ref) => {
    this.setState({ scroller: ref });
  };

  getSelectedIds = () => {
    if (this.state.allUnselected) {
      return [];
    }
    if (this.selectedMap !== this.state.selectedState) {
      this.selectedMap = this.state.selectedState;
      this.selectedIds = getSelectedIds(this.selectedMap);
    }
    return this.selectedIds;
  };

  setSelectedState(reset = false) {
    const { items, useClientSideBooks, bookTotalCount } = this.props;
    this.setState((state) => {
      const next = reset ? {} : { ...state.selectedState };
      if (useClientSideBooks) {
        const visible = new Set(items.map((book) => book.id));
        Object.keys(next).forEach((id) => {
          if (!visible.has(Number(id))) {
            delete next[id];
          }
        });
      }
      const count = getSelectedIds(next).length;
      const total = useClientSideBooks ? items.length : bookTotalCount;
      return {
        selectedState: next,
        allSelected: count > 0 && count === total,
        allUnselected: !count,
        lastToggled: reset ? null : state.lastToggled
      };
    });
  }

  async revalidateSelection() {
    if (this.validatingSelection === this.selectionRequest) {
      // Imports can deliver another revision while an ID request is in flight. Keep one
      // reconciliation at a time and preserve clicks while refreshing its membership.
      this.selectionNeedsRevalidation = true;
      return;
    }

    const request = ++this.selectionRequest;
    if (!this.getSelectedIds().length && !this.pendingSelectionChanges.length) {
      this.setState({ isSelectingAll: false });
      return;
    }

    const { bookQueryKey, bookQueryParams, onFetchBookIds } = this.props;
    this.validatingSelection = request;
    this.setState({ isSelectingAll: true });
    try {
      let ids = [];
      do {
        this.selectionNeedsRevalidation = false;
        const needsOrder = this.pendingSelectionChanges.some((change) => change.shiftKey);
        ids = await onFetchBookIds(bookQueryKey, bookQueryParams, needsOrder ? { ordered: true } : undefined);
        if (request !== this.selectionRequest) {
          return;
        }

        // Ordinary membership reconciliation does not need a catalog sort. Only an actual
        // queued Shift-click needs the complete ordered ID list.
        if (!needsOrder && !this.selectionNeedsRevalidation && this.pendingSelectionChanges.some((change) => change.shiftKey)) {
          ids = await onFetchBookIds(bookQueryKey, bookQueryParams, { ordered: true });
          if (request !== this.selectionRequest) {
            return;
          }
        }
      } while (this.selectionNeedsRevalidation);

      this.validatingSelection = null;
      const changes = this.pendingSelectionChanges;
      this.pendingSelectionChanges = [];
      const membership = new Set(ids);
      const range = changes.some((change) => change.shiftKey) ? ids.map((id) => ({ id })) : [];
      this.setState((state) => {
        let next = {
          selectedState: Object.fromEntries(ids.filter((id) => state.selectedState[id]).map((id) => [id, true])),
          lastToggled: membership.has(state.lastToggled) ? state.lastToggled : null
        };
        for (const change of changes) {
          if (change.all) {
            const select = getSelectedIds(next.selectedState).length !== ids.length;
            next = { selectedState: select ? Object.fromEntries(ids.map((id) => [id, true])) : {}, lastToggled: null };
          } else if (membership.has(change.id)) {
            // Queued controls still display the old selection. Replay click intent rather
            // than stale checkbox values so two clicks really toggle twice.
            next = toggleSelected(next, range, change.id, !next.selectedState[change.id], change.shiftKey);
          }
        }
        const count = getSelectedIds(next.selectedState).length;
        return { ...next, allSelected: count > 0 && count === ids.length, allUnselected: !count, isSelectingAll: false };
      });
    } catch (error) {
      if (request === this.selectionRequest) {
        this.validatingSelection = null;
        this.pendingSelectionChanges = [];
        this.setState({ selectedState: {}, allSelected: false, allUnselected: true, lastToggled: null, isSelectingAll: false, searchError: error });
      }
    }
  }

  setJumpBarItems() {
    const {
      items,
      sortKey,
      isPopulated,
      bookBuckets,
      useClientSideBooks
    } = this.props;

    const isSortableForJumpBar = sortKey === 'title' || sortKey === 'authorTitle' || sortKey === 'cleanTitle';

    // Reset if not sorting by sortName
    if (!isSortableForJumpBar) {
      this.setState({ jumpBarItems: { order: [] } });
      return;
    }

    // Count all filtered books, including pages outside the current viewport.
    if (!useClientSideBooks) {
      if (!bookBuckets || bookBuckets.status !== 'succeeded' || !bookBuckets.order?.length) {
        this.setState({ jumpBarItems: { order: [] } });
        return;
      }

      const order = bookBuckets.order;

      this.setState({
        jumpBarItems: {
          characters: bookBuckets.counts,
          order
        }
      });
      return;
    }

    if (!isPopulated) {
      this.setState({ jumpBarItems: { order: [] } });
      return;
    }

    const characters = {};
    const order = [];
    for (const item of items) {
      const bucket = getBookFilingBucket(item, sortKey);
      if (!Object.hasOwn(characters, bucket)) {
        order.push(bucket);
        characters[bucket] = 0;
      }
      characters[bucket]++;
    }

    const jumpBarItems = {
      characters,
      order
    };

    this.setState({ jumpBarItems });
  }

  //
  // Listeners

  onPosterOptionsPress = () => {
    this.setState({ isPosterOptionsModalOpen: true });
  };

  onPosterOptionsModalClose = () => {
    this.setState({ isPosterOptionsModalOpen: false });
  };

  onOverviewOptionsPress = () => {
    this.setState({ isOverviewOptionsModalOpen: true });
  };

  onOverviewOptionsModalClose = () => {
    this.setState({ isOverviewOptionsModalOpen: false });
  };

  onEditorTogglePress = () => {
    this.selectionRequest++;
    this.pendingSelectionChanges = [];
    this.searchRequest++;
    const resetRequests = { isSelectingAll: false, isFetchingSearchIds: false, pendingSearch: null, isConfirmSearchModalOpen: false, searchError: null };
    if (this.state.isEditorActive) {
      this.setState({ ...resetRequests, isEditorActive: false });
    } else {
      this.setState({ ...resetRequests, selectedState: {}, allSelected: false, allUnselected: true, lastToggled: null, isEditorActive: true });
    }
  };

  onJumpBarItemPress = (jumpToCharacter) => {
    this.setState({ jumpToCharacter });
  };

  onSelectAllChange = ({ value }) => {
    if (this.validatingSelection === this.selectionRequest) {
      this.pendingSelectionChanges.push({ all: true });
      return;
    }
    this.selectionRequest++;
    if (!value) {
      this.setState({
        allSelected: false,
        allUnselected: true,
        isSelectingAll: false,
        lastToggled: null,
        selectedState: {}
      });
      return;
    }

    if (!this.props.useClientSideBooks) {
      this.pendingSelectionChanges.push({ all: true });
      this.revalidateSelection();
      return;
    }

    const nextSelectedState = {};

    this.props.items.forEach((book) => {
      nextSelectedState[book.id] = true;
    });

    this.setState({
      allSelected: true,
      allUnselected: false,
      lastToggled: null,
      selectedState: nextSelectedState
    });
  };

  onSelectAllPress = () => {
    this.onSelectAllChange({ value: !this.state.allSelected });
  };

  onSelectedChange = ({ id, value, shiftKey = false }) => {
    if (this.validatingSelection === this.selectionRequest) {
      this.pendingSelectionChanges.push({ id, shiftKey });
      return;
    }
    const request = ++this.selectionRequest;
    const { items, useClientSideBooks, bookTotalCount } = this.props;
    const anchor = this.state.lastToggled;
    const updateSelection = (range) => {
      if (request !== this.selectionRequest) {
        return;
      }
      this.setState((state) => {
        const next = toggleSelected(state, range, id, value, shiftKey);
        const total = useClientSideBooks ? items.length : bookTotalCount;
        next.allSelected = total > 0 && getSelectedIds(next.selectedState).length === total;
        return { ...next, isSelectingAll: false };
      });
    };

    if (useClientSideBooks || !shiftKey || !anchor) {
      updateSelection(items);
      return;
    }

    // A local range is valid only when every intervening absolute index is loaded.
    const first = items.findIndex((item) => item.id === anchor);
    const last = items.findIndex((item) => item.id === id);
    if (first >= 0 && last >= 0 && Math.abs(items[first].index - items[last].index) === Math.abs(first - last)) {
      updateSelection(items);
      return;
    }

    this.pendingSelectionChanges.push({ id, shiftKey });
    this.revalidateSelection();
  };

  onSaveSelected = (changes) => {
    this.props.onSaveSelected({
      bookIds: this.getSelectedIds(),
      mediaType: this.props.selectedMediaType,
      ...changes
    });
  };

  beginSearch = (ids, monitoredOnly) => {
    if (!ids.length) {
      return;
    }
    if (shouldConfirmSearch(ids.length)) {
      this.setState({ pendingSearch: { ids, monitoredOnly }, isConfirmSearchModalOpen: true });
    } else {
      this.props.onSearchPress(ids, monitoredOnly);
    }
  };

  onSearchPress = () => {
    const request = ++this.searchRequest;
    const selected = this.getSelectedIds();
    this.setState({ searchError: null });
    if (this.state.isEditorActive && selected.length) {
      this.beginSearch(selected, false);
      return;
    }

    const { useClientSideBooks, items, bookQueryKey, bookQueryParams, onFetchBookIds } = this.props;
    if (useClientSideBooks) {
      this.beginSearch(items.filter((book) => book.isSearchEligible).map((book) => book.id), true);
      return;
    }

    this.setState({ isFetchingSearchIds: true });
    Promise.resolve(onFetchBookIds(bookQueryKey, bookQueryParams, { searchEligibleOnly: true }))
      .then((ids) => {
        if (request === this.searchRequest) {
          this.setState({ isFetchingSearchIds: false });
          this.beginSearch(ids, true);
        }
      })
      .catch((error) => {
        if (request === this.searchRequest) {
          this.setState({ isFetchingSearchIds: false, searchError: error });
        }
      });
  };

  onRefreshBookPress = () => {
    const selectedIds = this.getSelectedIds();
    const refreshIds = this.state.isEditorActive && selectedIds.length > 0 ? selectedIds : [];

    this.props.onRefreshBookPress(refreshIds);
  };

  onSearchConfirmed = () => {
    const { pendingSearch } = this.state;
    if (pendingSearch) {
      this.props.onSearchPress(pendingSearch.ids, pendingSearch.monitoredOnly);
    }
    this.setState({ isConfirmSearchModalOpen: false, pendingSearch: null });
  };

  onConfirmSearchModalClose = () => {
    this.setState({ isConfirmSearchModalOpen: false, pendingSearch: null });
  };

  //
  // Render

  render() {
    const {
      isFetching,
      isPopulated,
      error,
      totalItems,
      items,
      columns,
      selectedFilterKey,
      filters,
      customFilters,
      sortKey,
      sortDirection,
      view,
      isRefreshingBook,
      isRssSyncExecuting,
      isSearching,
      isSaving,
      saveError,
      isDeleting,
      deleteError,
      onScroll,
      onSortSelect,
      onFilterSelect,
      onViewSelect,
      onRssSyncPress,
      selectedMediaType,
      onMediaTypeChange,
      useClientSideBooks,
      bookBuckets,
      bookTotalCount,
      ...otherProps
    } = this.props;

    const {
      scroller,
      jumpBarItems,
      jumpToCharacter,
      isPosterOptionsModalOpen,
      isOverviewOptionsModalOpen,
      isConfirmSearchModalOpen,
      isEditorActive,
      isSelectingAll,
      selectedState,
      allSelected,
      allUnselected
    } = this.state;

    const selectedBookIds = this.getSelectedIds();

    const ViewComponent = getViewComponent(view, useClientSideBooks);
    const isPagedView = !useClientSideBooks;
    const isPagedViewEmpty = isPagedView &&
      bookTotalCount === 0 &&
      bookBuckets?.status !== 'failed';
    const isLoaded = !!(scroller && (isPagedView || (!error && isPopulated && items.length)));
    const hasNoAuthor = useClientSideBooks && !totalItems;
    const showNoBooks = (isPagedView || !error) && (
      isPagedViewEmpty ||
      (isPopulated && !items.length && useClientSideBooks)
    );
    const isFiltered = selectedFilterKey !== 'all';
    const showFilteredEmptyState = isFiltered && (totalItems > 0 || isPagedViewEmpty);
    const noBooksTotalItems = isPagedViewEmpty ? 0 : totalItems;

    const refreshLabel = isEditorActive && selectedBookIds.length > 0 ? translate('UpdateSelected') : translate('UpdateAll');
    const searchIndexLabel = selectedFilterKey === 'all' ? translate('SearchAll') : translate('SearchFiltered');
    const searchEditorLabel = selectedBookIds.length > 0 ? translate('SearchSelected') : translate('SearchAll');
    const searchWarningCount = this.state.pendingSearch?.ids.length ?? 0;
    const listedBookCount = isPagedView ? bookTotalCount : items.length;

    return (
      <PageContent>
        <PageToolbar
          controls={
            <MediaTypeToggle
              selectedMediaType={selectedMediaType}
              onMediaTypeChange={onMediaTypeChange}
            />
          }
        >
          <PageToolbarSection>
            <PageToolbarButton
              label={refreshLabel}
              iconName={icons.REFRESH}
              spinningName={icons.REFRESH}
              isSpinning={isRefreshingBook}
              isDisabled={isSelectingAll}
              onPress={this.onRefreshBookPress}
            />

            <PageToolbarButton
              label={translate('RSSSync')}
              iconName={icons.RSS}
              isSpinning={isRssSyncExecuting}
              isDisabled={hasNoAuthor}
              onPress={onRssSyncPress}
            />

            <PageToolbarSeparator />

            <PageToolbarButton
              label={isEditorActive ? searchEditorLabel : searchIndexLabel}
              iconName={icons.SEARCH}
              isDisabled={isSearching || isSelectingAll || this.state.isFetchingSearchIds || !listedBookCount}
              onPress={this.onSearchPress}
            />

            <PageToolbarSeparator />

            {
              isEditorActive ?
                <PageToolbarButton
                  label={translate('BookIndex')}
                  iconName={icons.AUTHOR_CONTINUING}
                  isDisabled={hasNoAuthor}
                  onPress={this.onEditorTogglePress}
                /> :
                <PageToolbarButton
                  label={translate('BookEditor')}
                  iconName={icons.EDIT}
                  isDisabled={hasNoAuthor}
                  onPress={this.onEditorTogglePress}
                />
            }

            {
              isEditorActive ?
                <PageToolbarButton
                  label={allSelected ? translate('UnselectAll') : translate('SelectAll')}
                  iconName={icons.CHECK_SQUARE}
                  isSpinning={isSelectingAll}
                  isDisabled={hasNoAuthor || isSelectingAll}
                  onPress={this.onSelectAllPress}
                /> :
                null
            }

          </PageToolbarSection>

          <PageToolbarSection
            alignContent={align.RIGHT}
            collapseButtons={false}
          >
            {
              view === 'table' ?
                <TableOptionsModalWrapper
                  {...otherProps}
                  columns={columns}
                  optionsComponent={BookIndexTableOptionsConnector}
                >
                  <PageToolbarButton
                    label={translate('Options')}
                    iconName={icons.TABLE}
                  />
                </TableOptionsModalWrapper> :
                null
            }

            {
              view === 'posters' ?
                <PageToolbarButton
                  label={translate('Options')}
                  iconName={icons.POSTER}
                  isDisabled={hasNoAuthor}
                  onPress={this.onPosterOptionsPress}
                /> :
                null
            }

            {
              view === 'overview' ?
                <PageToolbarButton
                  label={translate('Options')}
                  iconName={icons.OVERVIEW}
                  isDisabled={hasNoAuthor}
                  onPress={this.onOverviewOptionsPress}
                /> :
                null
            }

            <PageToolbarSeparator />

            <BookIndexViewMenu
              view={view}
              isDisabled={hasNoAuthor}
              onViewSelect={onViewSelect}
            />

            <BookIndexSortMenu
              sortKey={sortKey}
              sortDirection={sortDirection}
              isDisabled={hasNoAuthor}
              onSortSelect={onSortSelect}
            />

            <BookIndexFilterMenu
              selectedFilterKey={selectedFilterKey}
              filters={filters}
              customFilters={customFilters}
              isDisabled={hasNoAuthor}
              onFilterSelect={onFilterSelect}
            />
          </PageToolbarSection>
        </PageToolbar>

        <div className={styles.pageContentBodyWrapper}>
          <PageContentBody
            registerScroller={this.setScrollerRef}
            className={styles.contentBody}
            innerClassName={styles[`${view}InnerContentBody`]}
            onScroll={onScroll}
          >
            {
              useClientSideBooks && isFetching && !isPopulated &&
                <LoadingIndicator />
            }

            {
              this.state.searchError &&
                <div className={styles.errorMessage}>
                  {getErrorMessage(this.state.searchError, 'Failed to load books from API')}
                </div>
            }

            {
              useClientSideBooks && !isFetching && !!error &&
                <div className={styles.errorMessage}>
                  {getErrorMessage(error, 'Failed to load books from API')}
                </div>
            }

            {
              isLoaded &&
                <div className={styles.contentBodyContainer}>
                  <ViewComponent
                    scroller={scroller}
                    selectedMediaType={selectedMediaType}
                    items={items}
                    filters={filters}
                    sortKey={sortKey}
                    sortDirection={sortDirection}
                    jumpToCharacter={jumpToCharacter}
                    isEditorActive={isEditorActive}
                    allSelected={allSelected}
                    allUnselected={allUnselected}
                    onSelectedChange={this.onSelectedChange}
                    onSelectAllChange={this.onSelectAllChange}
                    selectedState={selectedState}
                    {...otherProps}
                  />
                </div>
            }

            {
              showNoBooks &&
                <NoAuthor
                  totalItems={noBooksTotalItems}
                  isFiltered={showFilteredEmptyState}
                  itemType={'books'}
                />
            }
          </PageContentBody>

          {
            isLoaded && !!jumpBarItems.order.length &&
              <PageJumpBar
                items={jumpBarItems}
                onItemPress={this.onJumpBarItemPress}
              />
          }
        </div>

        {
          isLoaded &&
            <BookIndexFooterConnector isSticky={!isEditorActive} />
        }

        {
          isLoaded && isEditorActive &&
            <BookEditorFooter
              bookIds={isSelectingAll ? [] : selectedBookIds}
              selectedCount={isSelectingAll ? 0 : selectedBookIds.length}
              isSaving={isSaving}
              saveError={saveError}
              isDeleting={isDeleting}
              deleteError={deleteError}
              onSaveSelected={this.onSaveSelected}
            />
        }

        <BookIndexPosterOptionsModal
          isOpen={isPosterOptionsModalOpen}
          onModalClose={this.onPosterOptionsModalClose}
        />

        <BookIndexOverviewOptionsModal
          isOpen={isOverviewOptionsModalOpen}
          onModalClose={this.onOverviewOptionsModalClose}

        />

        <ConfirmModal
          isOpen={isConfirmSearchModalOpen}
          kind={kinds.DANGER}
          title={translate('MassBookSearch')}
          message={
            <div>
              <div>
                {translate('SearchAuthorBooksConfirm', { count: searchWarningCount })}
              </div>
              <div>
                {translate('ThisCannotBeCancelled')}
              </div>
            </div>
          }
          confirmLabel={translate('Search')}
          onConfirm={this.onSearchConfirmed}
          onCancel={this.onConfirmSearchModalClose}
        />
      </PageContent>
    );
  }
}

BookIndex.propTypes = {
  isFetching: PropTypes.bool.isRequired,
  isPopulated: PropTypes.bool.isRequired,
  error: PropTypes.object,
  totalItems: PropTypes.number.isRequired,
  items: PropTypes.arrayOf(PropTypes.object).isRequired,
  columns: PropTypes.arrayOf(PropTypes.object).isRequired,
  selectedFilterKey: PropTypes.oneOfType([PropTypes.string, PropTypes.number]).isRequired,
  filters: PropTypes.arrayOf(PropTypes.object).isRequired,
  customFilters: PropTypes.arrayOf(PropTypes.object).isRequired,
  sortKey: PropTypes.string,
  sortDirection: PropTypes.oneOf(sortDirections.all),
  view: PropTypes.string.isRequired,
  isRefreshingBook: PropTypes.bool.isRequired,
  isSearching: PropTypes.bool.isRequired,
  isRssSyncExecuting: PropTypes.bool.isRequired,
  isSmallScreen: PropTypes.bool.isRequired,
  isSaving: PropTypes.bool.isRequired,
  saveError: PropTypes.object,
  isDeleting: PropTypes.bool.isRequired,
  deleteError: PropTypes.object,
  onSortSelect: PropTypes.func.isRequired,
  onFilterSelect: PropTypes.func.isRequired,
  onViewSelect: PropTypes.func.isRequired,
  onRefreshBookPress: PropTypes.func.isRequired,
  onRssSyncPress: PropTypes.func.isRequired,
  onSearchPress: PropTypes.func.isRequired,
  onScroll: PropTypes.func.isRequired,
  onSaveSelected: PropTypes.func.isRequired,
  onFetchBookIds: PropTypes.func.isRequired,
  selectedMediaType: PropTypes.oneOf(['audiobook', 'ebook']).isRequired,
  bookMembershipRevision: PropTypes.number,
  bookQueryKey: PropTypes.string.isRequired,
  bookQueryParams: PropTypes.object.isRequired,
  bookBuckets: PropTypes.shape({
    counts: PropTypes.object,
    order: PropTypes.arrayOf(PropTypes.string),
    status: PropTypes.string
  }),
  bookTotalCount: PropTypes.number,
  useClientSideBooks: PropTypes.bool.isRequired,
  onMediaTypeChange: PropTypes.func.isRequired
};

export default BookIndex;
